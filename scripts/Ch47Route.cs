using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// CH47 (Chinook) route: one flight route per map plus drop points, like the APC route with its interest nodes. It is a
// PathViz with BlobKind 3, so the normal path tool edits its nodes (drag, Ctrl+click, insert, delete, smooth, resample)
// and the drop points reuse the interest-node machinery (pick, drag over the terrain, InterestOp undo). Nodes keep their
// own height (absolute Y, set from "Flight height above the ground"); a dragged node keeps its height above the ground.
// The route is flown as a closed loop (last node → node 0).
// Saved in the RustBuild data blob (<ch47 …><node/>…<drop/>…</ch47>, Unity coordinates) — the game ignores it, the
// RustBuildHelper plugin flies it: spawn every Respawn minutes, patrol the loop for Patrol minutes, fly to Crates random
// drop points (all of them in random order when there are fewer), drop the game's locked crate at each, circle the last
// drop point (or keep flying the route) for Leave minutes, then fly off the map. A loop shorter than Ch47MinLoop (or
// fewer than 3 nodes) makes the plugin patrol random monuments instead (the game's own CH47 patrol pick).
// Clearance: the oil-rig CH47 collision code (SimOilRigClearance.cs) — the CH47 hull + rotor discs + safety margin tested along
// the loop every 4 m at the height the server flies it (node height, at least 30 m above ground / water, the game's
// hover height) against every placed prefab's real colliders and the terrain; drop points: the CH47 hovering 30 m above
// it and the crate's fall.
public partial class Main
{
    sealed class Ch47Cfg
    {
        public float Respawn = 60f, Patrol = 20f, Leave = 10f, Height = 50f;
        public int Crates = 1;
        public bool AfterRoute, StopEvent = true;
        public Ch47Cfg Clone() => (Ch47Cfg)MemberwiseClone();
        public bool Same(Ch47Cfg o) => o != null && Respawn == o.Respawn && Patrol == o.Patrol && Leave == o.Leave && Height == o.Height && Crates == o.Crates && AfterRoute == o.AfterRoute && StopEvent == o.StopEvent;
    }
    Ch47Cfg _ch47Cfg = new();
    const float Ch47MinLoop = 800f, Ch47Hover = 30f, Ch47Margin = 2f, Ch47RtStep = 4f;
    PathViz Ch47Route => _pathVizes.FirstOrDefault(p => p.BlobKind == 3);

    // ground the CH47 holds its height over: terrain, or the sea surface (y = 0)
    float Ch47Ground(float gx, float gz) => Mathf.Max(HeightAt(gx, gz), 0f);

    void Ch47MapReset() { _ch47Cfg = new Ch47Cfg(); _ch47Res = null; _ch47MarkSig = null; }

    // ---------------------------------------------------------------- viz
    PathViz Ch47MakeViz(VD[] nodes, XElement drops)
    {
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, VertexColorIsSrgb = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        var mi = new MeshInstance3D { Name = "Ch47Route", MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _pathsRoot.AddChild(mi);
        var pv = new PathViz { Data = new PD { name = "CH47 route", spline = false, width = 6f, nodes = nodes }, Mesh = mi, Index = -2, BlobKind = 3, InterestNodesRaw = drops ?? new XElement("interestNodes"), ApcIndex = -1 };
        _pathVizes.Add(pv);
        RebuildPathViz(pv);
        return pv;
    }

    static readonly Color Ch47Col = new(0.2f, 0.8f, 1f), Ch47ColLow = new(1f, 0.85f, 0.2f), Ch47ColBad = new(1f, 0.2f, 0.15f);

    // Hook (RebuildPathViz): ribbon at the node heights (flat 5 m + upright 3 m strip), closing leg dimmer, posts down to
    // the ground at every node. Yellow = below 30 m above the ground (the server lifts it there), red = below the ground
    // or where the last clearance check hit something.
    ArrayMesh Ch47RouteMesh(PathViz pv, out Aabb bounds)
    {
        var n = pv.Data.nodes; bounds = new Aabb();
        if (n == null || n.Length < 2) return null;
        var v = new List<Vector3>(); var c = new List<Color>(); var idx = new List<int>();
        void Quad(Vector3 a, Vector3 b, Vector3 cc, Vector3 d, Color ca, Color cb)
        {
            int k = v.Count; v.Add(a); v.Add(b); v.Add(cc); v.Add(d); c.Add(ca); c.Add(ca); c.Add(cb); c.Add(cb);
            idx.Add(k); idx.Add(k + 1); idx.Add(k + 2); idx.Add(k); idx.Add(k + 2); idx.Add(k + 3);
        }
        var hits = _ch47Res != null && _ch47Res.Sig == Ch47Sig() ? _ch47Res.Hits.Select(h => h.At).ToList() : new List<Vector3>();
        int segs = n.Length >= 3 ? n.Length : n.Length - 1;
        for (int s = 0; s < segs; s++)
        {
            var a = Ch47G(n[s]); var b = Ch47G(n[(s + 1) % n.Length]);
            bool closing = s == n.Length - 1;
            float len = a.DistanceTo(b); int k = Mathf.Max(1, Mathf.CeilToInt(len / 10f));
            var dir = new Vector3(b.X - a.X, 0f, b.Z - a.Z); var perp = (dir.LengthSquared() > 1e-6f ? dir.Normalized() : Vector3.Right).Cross(Vector3.Up) * 2.5f;
            Color Col(Vector3 p)
            {
                float g = Ch47Ground(p.X, p.Z);
                var col = p.Y < g ? Ch47ColBad : p.Y < g + Ch47Hover ? Ch47ColLow : Ch47Col;
                foreach (var h in hits) if (new Vector2(h.X - p.X, h.Z - p.Z).Length() < 25f) { col = Ch47ColBad; break; }
                return closing ? col.Darkened(0.35f) : col;
            }
            var p0 = a; var c0 = Col(a);
            for (int i = 1; i <= k; i++)
            {
                var p1 = a.Lerp(b, i / (float)k); var c1 = Col(p1);
                Quad(p0 - perp, p0 + perp, p1 + perp, p1 - perp, c0, c1);
                Quad(p0 + Vector3.Down * 1.5f, p0 + Vector3.Up * 1.5f, p1 + Vector3.Up * 1.5f, p1 + Vector3.Down * 1.5f, c0, c1);
                p0 = p1; c0 = c1;
            }
        }
        var post = new Color(0.55f, 0.75f, 0.85f);
        foreach (var nd in n)
        {
            var p = Ch47G(nd); float g = Mathf.Min(Ch47Ground(p.X, p.Z), p.Y);
            Quad(new Vector3(p.X - 0.4f, g, p.Z), new Vector3(p.X + 0.4f, g, p.Z), new Vector3(p.X + 0.4f, p.Y, p.Z), new Vector3(p.X - 0.4f, p.Y, p.Z), post, post);
            Quad(new Vector3(p.X, g, p.Z - 0.4f), new Vector3(p.X, g, p.Z + 0.4f), new Vector3(p.X, p.Y, p.Z + 0.4f), new Vector3(p.X, p.Y, p.Z - 0.4f), post, post);
        }
        // drop points: an orange post up to where the CH47 hovers to drop (30 m above the ground / sea)
        var dc = new Color(1f, 0.55f, 0.1f);
        foreach (var d in PedInterest(pv))
        {
            float x = d.x, z = -d.z, g = d.y, top = Mathf.Max(HeightAt(x, z), 0f) + Ch47Hover;
            Quad(new Vector3(x - 0.6f, g, z), new Vector3(x + 0.6f, g, z), new Vector3(x + 0.6f, top, z), new Vector3(x - 0.6f, top, z), dc, dc);
            Quad(new Vector3(x, g, z - 0.6f), new Vector3(x, g, z + 0.6f), new Vector3(x, top, z + 0.6f), new Vector3(x, top, z - 0.6f), dc, dc);
            Quad(new Vector3(x - 4f, top, z - 4f), new Vector3(x + 4f, top, z - 4f), new Vector3(x + 4f, top, z + 4f), new Vector3(x - 4f, top, z + 4f), dc, dc);
        }
        var lo = v[0]; var hi = v[0]; foreach (var q in v) { lo = lo.Min(q); hi = hi.Max(q); }
        bounds = new Aabb(lo, hi - lo);
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = v.ToArray(); arr[(int)Mesh.ArrayType.Color] = c.ToArray(); arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return am;
    }

    static Vector3 Ch47G(VD n) => new(n.x, n.y, -n.z);

    // picking line (hook in PedPickLine): the nodes at their heights, closed
    List<Vector3> Ch47PickLine(PathViz pv)
    {
        var l = pv.Data.nodes.Select(Ch47G).ToList();
        if (l.Count >= 3) l.Add(l[0]);
        return l;
    }

    float Ch47LoopLength(PathViz pv)
    {
        var n = pv?.Data?.nodes; if (n == null || n.Length < 2) return 0f;
        float len = 0f; int segs = n.Length >= 3 ? n.Length : n.Length - 1;
        for (int i = 0; i < segs; i++) { var a = n[i]; var b = n[(i + 1) % n.Length]; len += new Vector2(b.x - a.x, b.z - a.z).Length(); }
        return len;
    }

    // ---------------------------------------------------------------- create / delete (undo)
    sealed class Ch47ExistOp : IUndoable
    {
        readonly Main m; readonly PathViz pv; readonly Ch47Cfg cfgB, cfgA;
        public string Label => "new CH47 route";
        public Ch47ExistOp(Main m, PathViz pv, Ch47Cfg b, Ch47Cfg a) { this.m = m; this.pv = pv; cfgB = b.Clone(); cfgA = a.Clone(); }
        public void DoUndo()
        {
            if (m._selPath == pv) m.DeselectPath();
            m._pathVizes.Remove(pv);
            if (pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh);   // kept alive for redo
            m._ch47Cfg = cfgB.Clone(); m.Ch47UiRefresh(true);
        }
        public void DoRedo()
        {
            if (!pv.Mesh.IsInsideTree()) m._pathsRoot.AddChild(pv.Mesh);
            if (!m._pathVizes.Contains(pv)) m._pathVizes.Add(pv);
            pv.Mesh.Visible = true;
            m._ch47Cfg = cfgA.Clone(); m.Ch47UiRefresh(true);
        }
    }

    string Ch47Exists()
    {
        var r = Ch47Route; if (r == null) return null;
        SelectPath(r); PedRefreshInterest(true);
        return PedFail("the map already has a CH47 route (one per map) — selected it");
    }

    // Hook (PathEdCreateAtView): a 300 m circle of 8 nodes round the view centre at the flight height + one drop point there.
    string Ch47CreateAtView(Vector3 c)
    {
        if (Ch47Exists() is string e) return e;
        float half = _heightSize * 0.5f - 60f, r = Mathf.Min(300f, half * 0.8f);
        c.X = Mathf.Clamp(c.X, -half + r, half - r); c.Z = Mathf.Clamp(c.Z, -half + r, half - r);
        var nodes = new VD[8];
        for (int i = 0; i < 8; i++)
        {
            float a = Mathf.Tau * i / 8f, gx = c.X + Mathf.Cos(a) * r, gz = c.Z - Mathf.Sin(a) * r;
            nodes[i] = new VD(gx, Ch47Ground(gx, gz) + _ch47Cfg.Height, -gz);
        }
        var drops = new XElement("interestNodes", VdEl(new VD(c.X, HeightAt(c.X, c.Z), -c.Z)));
        return Ch47Add(nodes, drops, $"created the CH47 route (8 nodes, {r * 2:0} m circle, {_ch47Cfg.Height:0} m above the ground) + 1 drop point");
    }

    // Hook (PathEdFinishDraft): Draw New → nodes at the flight height, a drop point at the middle.
    bool Ch47FromDraft(VD[] draft)
    {
        if (Ch47Exists() != null) return true;
        var nodes = draft.Select(q => new VD(q.x, Ch47Ground(q.x, -q.z) + _ch47Cfg.Height, q.z)).ToArray();
        float cx = nodes.Average(q => q.x), cz = nodes.Average(q => q.z);
        var drops = new XElement("interestNodes", VdEl(new VD(cx, HeightAt(cx, -cz), cz)));
        Ch47Add(nodes, drops, $"created the CH47 route ({nodes.Length} nodes) + 1 drop point in the middle — move it to open ground");
        return true;
    }

    string Ch47Add(VD[] nodes, XElement drops, string msg)
    {
        var pv = Ch47MakeViz(nodes, drops);
        _pedInterestNodes.Remove(pv);
        Push(new Ch47ExistOp(this, pv, _ch47Cfg, _ch47Cfg));
        SelectPath(pv); PedRefreshInterest(true);
        PedMsg(msg);
        if (_ppTabs != null && IsInstanceValid(_ppTabs)) _ppTabs.CurrentTab = Ch47TabIx;
        Ch47UiRefresh(true);
        return "ok";
    }

    // ---------------------------------------------------------------- settings (undo)
    sealed class Ch47CfgOp : IUndoable
    {
        readonly Main m; public Ch47Cfg Before, After; readonly string label;
        public string Label => label;
        public Ch47CfgOp(Main m, Ch47Cfg b, Ch47Cfg a, string label) { this.m = m; Before = b.Clone(); After = a.Clone(); this.label = label; }
        public void DoUndo() { m._ch47Cfg = Before.Clone(); m.Ch47UiRefresh(true); }
        public void DoRedo() { m._ch47Cfg = After.Clone(); m.Ch47UiRefresh(true); }
    }
    Ch47CfgOp _ch47LastOp; ulong _ch47LastMs; string _ch47LastLabel;

    string Ch47CfgEdit(string label, System.Action<Ch47Cfg> change)
    {
        if (_ch47UiSync) return "sync";
        var after = _ch47Cfg.Clone(); change(after);
        if (after.Same(_ch47Cfg)) return "same";
        ulong now = Time.GetTicksMsec();
        if (_ch47LastOp != null && _ch47LastLabel == label && now - _ch47LastMs < 800 && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] == _ch47LastOp)
        { _ch47LastOp.After = after.Clone(); _ch47LastOp.DoRedo(); CoopMarkDirty(); }   // spin ticks on one field = one undo step
        else { var op = new Ch47CfgOp(this, _ch47Cfg, after, label); op.DoRedo(); Push(op); _ch47LastOp = op; }
        _ch47LastMs = now; _ch47LastLabel = label;
        return "ok";
    }

    // Snap to Terrain on a CH47 route / "Set Height": selected nodes (all when ≤ 1 is selected) to the flight height above the ground.
    public string Ch47SetHeight()
    {
        var pv = Ch47Route; if (pv == null) return PedFail("no CH47 route");
        if (_selPath != pv) SelectPath(pv);
        var t = PedTargets(); if (t.Count <= 1) t = Enumerable.Range(0, pv.Data.nodes.Length).ToList();
        var arr = CloneNodes(pv.Data.nodes);
        foreach (int i in t) arr[i].y = Ch47Ground(arr[i].x, -arr[i].z) + _ch47Cfg.Height;
        PushPathNodes(pv, "CH47 nodes to flight height", arr, pv.Data.start, pv.Data.end, _selNode);
        PedMsg($"set {t.Count} CH47 node(s) to {_ch47Cfg.Height:0} m above the ground / sea");
        return "ok";
    }

    // ---------------------------------------------------------------- map data
    XElement Ch47El(PathViz pv)
    {
        var c = _ch47Cfg;
        var e = new XElement("ch47", new XAttribute("name", pv.Data.name ?? "CH47 route"), new XAttribute("respawn", F(c.Respawn)), new XAttribute("patrol", F(c.Patrol)), new XAttribute("leave", F(c.Leave)),
            new XAttribute("crates", c.Crates), new XAttribute("height", F(c.Height)), new XAttribute("after", c.AfterRoute ? "route" : "circle"), new XAttribute("stopEvent", c.StopEvent ? 1 : 0));
        foreach (var n in pv.Data.nodes) e.Add(new XElement("node", new XAttribute("x", F(n.x)), new XAttribute("y", F(n.y)), new XAttribute("z", F(n.z))));
        foreach (var d in PedInterest(pv)) e.Add(new XElement("drop", new XAttribute("x", F(d.x)), new XAttribute("y", F(d.y)), new XAttribute("z", F(d.z))));
        return e;
    }

    static Ch47Cfg Ch47CfgFrom(XElement e) => new()
    {
        Respawn = PF(e.Attribute("respawn"), 60f), Patrol = PF(e.Attribute("patrol"), 20f), Leave = PF(e.Attribute("leave"), 10f), Height = PF(e.Attribute("height"), 50f),
        Crates = (int)PF(e.Attribute("crates"), 1f), AfterRoute = (string)e.Attribute("after") == "route", StopEvent = PF(e.Attribute("stopEvent"), 1f) != 0f,
    };
    static VD[] Ch47NodesFrom(XElement e, string tag) => e.Elements(tag).Select(q => new VD(PF(q.Attribute("x")), PF(q.Attribute("y")), PF(q.Attribute("z")))).ToArray();

    // Hook (WriteMapExtBlob)
    int Ch47WriteXml(XElement root)
    {
        var pv = Ch47Route;
        if (pv?.Data?.nodes == null || pv.Data.nodes.Length < 2) return 0;
        root.Add(Ch47El(pv));
        GD.Print($"[ch47route] wrote the CH47 route: {pv.Data.nodes.Length} nodes, {PedInterest(pv).Count} drop point(s)");
        return 1;
    }

    // Hook (LoadMapExt)
    void Ch47LoadXml(XElement root)
    {
        var e = root?.Element("ch47");
        if (e == null || _pathsRoot == null) return;
        var nodes = Ch47NodesFrom(e, "node");
        if (nodes.Length < 2) return;
        _ch47Cfg = Ch47CfgFrom(e);
        var pv = Ch47MakeViz(nodes, new XElement("interestNodes", Ch47NodesFrom(e, "drop").Select(VdEl)));
        pv.Data.name = (string)e.Attribute("name") ?? "CH47 route";
        GD.Print($"[ch47route] loaded the CH47 route: {nodes.Length} nodes, {PedInterest(pv).Count} drop point(s), respawn {_ch47Cfg.Respawn} min, patrol {_ch47Cfg.Patrol} min, leave {_ch47Cfg.Leave} min, {_ch47Cfg.Crates} crate(s)");
    }

    // ---------------------------------------------------------------- co-op (item kind "ch47", one item)
    byte[] ChRouteBytes() { var pv = Ch47Route; return pv?.Data?.nodes == null ? null : Utf8(Ch47El(pv).ToString(SaveOptions.DisableFormatting)); }

    void CoopRebuildCh(List<CoopMerge> merged)
    {
        var m = merged.FirstOrDefault(); var pv = Ch47Route;
        if (m == null) { if (pv != null) CoopDetachPath(pv); Ch47UiRefresh(true); return; }
        var e = XElement.Parse(Utf8s(m.D));
        _ch47Cfg = Ch47CfgFrom(e);
        var nodes = Ch47NodesFrom(e, "node");
        var drops = new XElement("interestNodes", Ch47NodesFrom(e, "drop").Select(VdEl));
        if (pv == null && m.O is PathViz old && old.BlobKind == 3) pv = old;   // a route detached here before comes back
        if (pv != null)
        {
            pv.Data.nodes = nodes; pv.InterestNodesRaw = drops; _pedInterestNodes.Remove(pv);
            CoopRefreshPathViz(pv);
            if (_selPath == pv) PedRefreshInterest(true);
        }
        else { pv = Ch47MakeViz(nodes, drops); m.O = pv; }
        Ch47UiRefresh(true);
    }

    // ---------------------------------------------------------------- clearance
    sealed class Ch47Hit { public Vector3 At; public string What; public int Seg; public bool Drop; public string Text; }
    sealed class Ch47Result { public string Sig; public readonly List<Ch47Hit> Hits = new(); public int Samples; public float MinAbove = float.MaxValue; public int LowSegs; public double Ms; public string Summary = ""; }
    Ch47Result _ch47Res; MultiMeshInstance3D _ch47HitMM; string _ch47MarkSig;

    string Ch47Sig()
    {
        var pv = Ch47Route; if (pv == null) return "-";
        var sb = new System.Text.StringBuilder();
        foreach (var n in pv.Data.nodes) sb.Append(n.x).Append(',').Append(n.y).Append(',').Append(n.z).Append(';');
        sb.Append('|'); foreach (var d in PedInterest(pv)) sb.Append(d.x).Append(',').Append(d.y).Append(',').Append(d.z).Append(';');
        return sb.ToString();
    }

    // The loop sampled every 4 m; pose = level, heading along the leg, at max(route height, ground + 30 m) like the
    // server's CalculateOverrideAltitude. Hits: CH47 hull / rotor discs inflated by the margin vs prefab colliders + terrain.
    public string Ch47Check()
    {
        var pv = Ch47Route; if (pv == null) return PedFail("no CH47 route");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = new Ch47Result { Sig = Ch47Sig() };
        var w = Ch47ColWorld(null, new Vector3(1e6f, -1e6f, 1e6f));
        var n = pv.Data.nodes; int segs = n.Length >= 3 ? n.Length : n.Length - 1;
        float reach = _simOilRigClearanceReach + Ch47Margin * 1.7321f + 1f;
        var lastAt = new Dictionary<string, Vector3>();
        for (int s = 0; s < segs; s++)
        {
            var a = Ch47G(n[s]); var b = Ch47G(n[(s + 1) % n.Length]);
            var d = new Vector3(b.X - a.X, 0f, b.Z - a.Z); if (d.LengthSquared() < 1e-4f) continue;
            float yaw = Mathf.Atan2(d.X, -d.Z);   // Unity yaw (x, z_unity = -z_godot)
            var basis = new Basis(Vector3.Up, -yaw);
            bool low = false;
            int k = Mathf.Max(1, Mathf.CeilToInt(a.DistanceTo(b) / Ch47RtStep));
            for (int i = 0; i < k; i++)
            {
                var p = a.Lerp(b, i / (float)k);
                float g = Ch47Ground(p.X, p.Z);
                res.MinAbove = Mathf.Min(res.MinAbove, p.Y - g);
                if (p.Y < g + Ch47Hover) { low = true; p.Y = g + Ch47Hover; }
                res.Samples++;
                var xf = new GTransform(basis, p);
                SimOilRigClearanceCands(w, new Aabb(p - Vector3.One * reach, Vector3.One * 2f * reach), _simOilRigClearanceCand);
                if (!SimOilRigClearanceAnyHit(w, xf, _simOilRigClearanceCand, Ch47Margin, out var what)) continue;
                if (lastAt.TryGetValue(what, out var la) && la.DistanceTo(p) < 40f) { lastAt[what] = p; continue; }   // one entry per obstacle pass
                lastAt[what] = p;
                res.Hits.Add(new Ch47Hit { At = p, What = what, Seg = s, Text = $"leg {s}→{(s + 1) % n.Length}: the CH47 hits {what} at {p.Y - g:0} m above the ground" });
            }
            if (low) res.LowSegs++;
        }
        var drops = PedInterest(pv);
        for (int i = 0; i < drops.Count; i++)
        {
            var gp = new Vector3(drops[i].x, drops[i].y, -drops[i].z);
            float gnd = HeightAt(gp.X, gp.Z);
            var hover = new Vector3(gp.X, Mathf.Max(gnd, 0f) + Ch47Hover, gp.Z);
            SimOilRigClearanceCands(w, new Aabb(hover - Vector3.One * reach, Vector3.One * 2f * reach), _simOilRigClearanceCand);
            if (SimOilRigClearanceAnyHit(w, new GTransform(Basis.Identity, hover), _simOilRigClearanceCand, Ch47Margin, out var what))
                res.Hits.Add(new Ch47Hit { At = hover, What = what, Seg = -1, Drop = true, Text = $"drop point {i}: the CH47 hovering 30 m above it hits {what}" });
            var from = hover + Vector3.Down * 6f;
            if (SimOilRigClearanceSphereCast(w, from, Vector3.Down, 1f, from.Y - gnd + 0.5f, out var hp, out var on) && on != "terrain" && hp.Y > gnd + 0.6f)
                res.Hits.Add(new Ch47Hit { At = hp, What = on, Seg = -1, Drop = true, Text = $"drop point {i}: the crate lands on {on} ({hp.Y - gnd:0.0} m above the ground)" });
            else if (gnd < 0f)
                res.Hits.Add(new Ch47Hit { At = new Vector3(gp.X, 0f, gp.Z), What = "water", Seg = -1, Drop = true, Text = $"drop point {i}: in the water ({-gnd:0.0} m deep)" });
        }
        res.Ms = sw.Elapsed.TotalMilliseconds;
        int legHits = res.Hits.Count(h => !h.Drop), dropHits = res.Hits.Count(h => h.Drop);
        res.Summary = legHits + dropHits == 0 ? $"Clear: no prefab or terrain in the way along {Ch47LoopLength(pv):0} m ({res.Samples} positions), drop points in the open."
            : $"{legHits} obstacle(s) on the route, {dropHits} drop point problem(s).";
        _ch47Res = res; _ch47MarkSig = null;
        RebuildPathViz(pv);
        Ch47UiRefresh(true);
        GD.Print($"[ch47route] clearance: {res.Summary} lowLegs={res.LowSegs} minAbove={res.MinAbove:0.0} {res.Ms:0} ms; {string.Join(" | ", res.Hits.Take(8).Select(h => h.Text))}");
        return $"ok samples={res.Samples} hits={legHits} drops={dropHits} low={res.LowSegs} ms={res.Ms:0}";
    }

    void Ch47MarksTick()
    {
        var pv = Ch47Route;
        bool show = pv != null && _ch47Res != null && _ch47Res.Hits.Count > 0 && _pathsRoot != null && IsInstanceValid(_pathsRoot) && _pathsRoot.IsVisibleInTree();
        string sig = show ? $"{_ch47Res.GetHashCode()}|{_ch47Res.Sig == Ch47Sig()}" : "-";
        if (sig == _ch47MarkSig) return;
        _ch47MarkSig = sig;
        if (!show) { if (_ch47HitMM != null && IsInstanceValid(_ch47HitMM)) _ch47HitMM.Visible = false; return; }
        if (_ch47HitMM == null || !IsInstanceValid(_ch47HitMM) || _ch47HitMM.GetParent() != _pathsRoot)
        {
            _ch47HitMM = new MultiMeshInstance3D { Name = "Ch47Hits", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha } };
            _pathsRoot.AddChild(_ch47HitMM);
        }
        bool stale = _ch47Res.Sig != Ch47Sig();
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, Mesh = new SphereMesh { Radius = 7f, Height = 14f, RadialSegments = 12, Rings = 6 }, InstanceCount = _ch47Res.Hits.Count };
        for (int i = 0; i < _ch47Res.Hits.Count; i++)
        {
            mm.SetInstanceTransform(i, new GTransform(Basis.Identity, _ch47Res.Hits[i].At));
            mm.SetInstanceColor(i, stale ? new Color(1f, 0.5f, 0.45f, 0.35f) : new Color(1f, 0.15f, 0.1f, 0.7f));
        }
        _ch47HitMM.Multimesh = mm; _ch47HitMM.Visible = true;
    }

    Color Ch47DropColor(int i)
    {
        if (_ch47Res != null && _ch47Res.Sig == Ch47Sig())
        {
            var d = PedInterest(Ch47Route)[i];
            foreach (var h in _ch47Res.Hits) if (h.Drop && new Vector2(h.At.X - d.x, h.At.Z + d.z).Length() < 3f) return Ch47ColBad;
        }
        return new Color(1f, 0.55f, 0.1f);
    }

    // ---------------------------------------------------------------- Path Tools ▸ CH47 tab
    const int Ch47TabIx = 6;
    Label _ch47Info, _ch47Check; bool _ch47UiSync; string _ch47UiSig;
    SpinBox _ch47Respawn, _ch47Patrol, _ch47Leave, _ch47Crates, _ch47Height; OptionButton _ch47After; CheckBox _ch47Stop;
    readonly List<Button> _ch47NeedRoute = new(); Button _ch47DropDel, _ch47Fly;

    void BuildPPCh(VBoxContainer v)
    {
        v.AddChild(PPLabel("CH47 (Chinook) route: the RustBuildHelper server plugin spawns a CH47 every Respawn minutes, flies this loop for the Patrol time, drops locked crates at the drop points (orange spheres) and leaves after the Leave time. One route per map. Hover any setting for help.", 11f, new Color(0.75f, 0.8f, 0.88f)));
        _ch47Info = PPLabel("", 12f);
        v.AddChild(_ch47Info);
        var r1 = PPRow(v);
        PPBtn(r1, "Ch47New", "New Route", "Create the CH47 route: 8 nodes on a 600 m circle round the screen centre at the flight height, and one drop point in the middle (selects the route when the map has one)", () => PathEdCreateAtView("CH47"));
        _ch47NeedRoute.Add(PPBtn(r1, "Ch47AddDrop", "Add Drop Point", "Add a drop point at the screen centre (on the ground). Crates fall from the CH47 hovering 30 m above it — choose flat open ground.", () => { if (Ch47Route is PathViz r && _selPath != r) SelectPath(r); PathEdAddInterest(); }));
        _ch47DropDel = PPBtn(r1, "Ch47DelDrop", "Delete Drop", "Delete the selected drop point (or select one and press Delete)", () => PedDeleteInterest());
        var r2 = PPRow(v);
        _ch47NeedRoute.Add(PPBtn(r2, "Ch47SetHeight", "Set Height", "Put the selected nodes (all nodes when none or one is selected) at the flight height above the ground / sea", () => Ch47SetHeight()));
        _ch47NeedRoute.Add(PPBtn(r2, "Ch47Check", "Check Clearance", "Fly the CH47's real hull and rotors (plus a 2 m margin) along the whole loop and test it against every placed prefab and the terrain; also checks the drop points (CH47 hovering above, the crate's fall, water)", () => Ch47Check()));
        _ch47Fly = PPBtn(r2, "Ch47Fly", "Show Problem", "Fly the camera to the next problem found by Check Clearance", () => Ch47FlyNext());
        _ch47Check = PPLabel("", 11f);
        v.AddChild(_ch47Check);
        v.AddChild(new HSeparator());
        var g = new GridContainer { Columns = 2 };
        g.AddThemeConstantOverride("h_separation", 6);
        v.AddChild(g);
        SpinBox Spin(string name, string label, double min, double max, double step, string tip, System.Action<Ch47Cfg, float> set)
        {
            var l = PPSmall(label); l.TooltipText = tip; l.MouseFilter = Control.MouseFilterEnum.Pass; g.AddChild(l);
            var sb = PP(name, new SpinBox { MinValue = min, MaxValue = max, Step = step, CustomMinimumSize = new Vector2(110, 0), TooltipText = tip });
            sb.ValueChanged += val => Ch47CfgEdit("CH47 " + label.ToLowerInvariant(), c => set(c, (float)val));
            g.AddChild(sb); return sb;
        }
        _ch47Respawn = Spin("Ch47Respawn", "Respawn (min)", 1, 1440, 1, "Minutes between CH47 flights (default 60). The next one starts this long after the previous one spawned; it waits while one is still flying.", (c, x) => c.Respawn = x);
        _ch47Patrol = Spin("Ch47Patrol", "Patrol time (min)", 0, 240, 1, "How long the CH47 flies the loop before it goes to drop its crates (default 20). It loops as often as fits.", (c, x) => c.Patrol = x);
        _ch47Crates = Spin("Ch47Crates", "Crates", 1, 10, 1, "How many locked crates it drops (default 1). With more drop points than crates it picks drop points at random; with fewer, it visits every drop point and drops the rest at them again.", (c, x) => c.Crates = (int)x);
        _ch47Leave = Spin("Ch47Leave", "Leave after (min)", 0, 120, 1, "Minutes after the last crate drop before the CH47 flies off the map and despawns (default 10).", (c, x) => c.Leave = x);
        _ch47Height = Spin("Ch47Height", "Flight height (m)", 30, 400, 5, "Height above the ground (or the sea) for new nodes and Set Height (default 50 m). The game's CH47 never flies lower than 30 m above the ground and climbs over obstacles it sees ahead; 40–80 m clears most monuments, tall ones (launch site, excavator, power plant stacks, the large oil rig) need more or a way around.", (c, x) => c.Height = x);
        g.AddChild(PPSmall("After the drop"));
        _ch47After = PP("Ch47After", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "What the CH47 does between the last drop and leaving: circle the drop point (75 m, like the game's CH47 guarding a drop) or keep flying the route" });
        _ch47After.AddItem("Circle the drop point"); _ch47After.AddItem("Keep flying the route");
        _ch47After.ItemSelected += i => Ch47CfgEdit("CH47 after the drop", c => c.AfterRoute = i == 1);
        g.AddChild(_ch47After);
        _ch47Stop = PP("Ch47StopEvent", new CheckBox { Text = "Replace the game's CH47 event", TooltipText = "On: the plugin stops the game's own random CH47 crate event while this route is in use, so only your CH47 drops crates. Oil rig and other landing CH47s are not affected." });
        _ch47Stop.Toggled += on => Ch47CfgEdit("CH47 replace event", c => c.StopEvent = on);
        v.AddChild(_ch47Stop);
        v.AddChild(new HSeparator());
        v.AddChild(PPLabel("Making a good route", 12f));
        v.AddChild(PPLabel("• Height: 40–80 m above the ground. Below 30 m the CH47 is lifted to 30 m anyway (yellow on the route).\n" +
            "• Go round tall monuments (launch site, excavator, power plant, oil rigs, airfield hangars) or raise the nodes there; red = Check Clearance found something in the way.\n" +
            "• Space nodes 50–200 m apart with gentle bends: the CH47 cuts corners and needs about 100 m to turn.\n" +
            "• Make it a loop: the CH47 flies from the last node back to node 0 (the darker leg). Start and end close together give an even loop.\n" +
            "• Drop points: flat, open ground, away from roofs, trees, rocks and water; the crate falls from 30 m above the point.\n" +
            "• Length: a loop shorter than 800 m (or under 3 nodes) is too short to follow — the plugin then patrols random monuments instead, like the game's CH47.", 11f, new Color(0.7f, 0.75f, 0.82f)));
        Ch47UiRefresh(true);
    }

    int _ch47FlyIx;
    void Ch47FlyNext()
    {
        if (_ch47Res == null || _ch47Res.Hits.Count == 0) { PedMsg("no problems to show — run Check Clearance"); return; }
        var h = _ch47Res.Hits[_ch47FlyIx++ % _ch47Res.Hits.Count];
        FocusEntity(h.At, 45f);
        PedMsg(h.Text);
    }

    void Ch47UiRefresh(bool force)
    {
        if (_ch47Info == null || !IsInstanceValid(_ch47Info)) return;
        var pv = Ch47Route;
        int drops = pv != null ? PedInterest(pv).Count : 0;
        float len = Ch47LoopLength(pv);
        string sig = $"{pv?.GetHashCode()}|{pv?.Data?.nodes?.Length}|{len:0}|{drops}|{_pedInterest}|{_selPath == pv}|{_ch47Cfg.Respawn}|{_ch47Cfg.Patrol}|{_ch47Cfg.Leave}|{_ch47Cfg.Crates}|{_ch47Cfg.Height}|{_ch47Cfg.AfterRoute}|{_ch47Cfg.StopEvent}|{_ch47Res?.GetHashCode()}|{(_ch47Res != null && _ch47Res.Sig == Ch47Sig())}";
        if (!force && sig == _ch47UiSig) return;
        _ch47UiSig = sig;
        _ch47UiSync = true;
        _ch47Respawn.Value = _ch47Cfg.Respawn; _ch47Patrol.Value = _ch47Cfg.Patrol; _ch47Leave.Value = _ch47Cfg.Leave; _ch47Crates.Value = _ch47Cfg.Crates; _ch47Height.Value = _ch47Cfg.Height;
        _ch47After.Selected = _ch47Cfg.AfterRoute ? 1 : 0; _ch47Stop.ButtonPressed = _ch47Cfg.StopEvent;
        _ch47UiSync = false;
        foreach (var b in _ch47NeedRoute) b.Disabled = pv == null;
        _ch47DropDel.Disabled = pv == null || _selPath != pv || _pedInterest < 0;
        var warn = new List<string>();
        if (pv == null) _ch47Info.Text = "This map has no CH47 route — New Route, or Type CH47 + Draw New.";
        else
        {
            int n = pv.Data.nodes.Length;
            if (n < 3 || len < Ch47MinLoop) warn.Add($"too short (under {Ch47MinLoop:0} m / 3 nodes): the plugin patrols random monuments instead");
            if (drops == 0) warn.Add("no drop points: the crates fall wherever the CH47 is when the patrol ends");
            else if (drops < _ch47Cfg.Crates) warn.Add($"{drops} drop point(s) for {_ch47Cfg.Crates} crates: some get more than one");
            string sel = _selPath == pv && _pedInterest >= 0 ? $" · drop point {_pedInterest} selected" : "";
            _ch47Info.Text = $"'{pv.Data.name}': {n} nodes, loop {len:0} m (~{len / 40f / 60f:0.0} min per lap), {drops} drop point(s){sel}" + (warn.Count > 0 ? "\n⚠ " + string.Join("\n⚠ ", warn) : " — OK");
        }
        _ch47Info.Modulate = pv != null && warn.Count > 0 ? new Color(1f, 0.6f, 0.45f) : new Color(0.85f, 1f, 0.85f);
        if (_ch47Res == null || pv == null) { _ch47Check.Text = pv == null ? "" : "Clearance not checked yet."; _ch47Check.Modulate = new Color(0.8f, 0.8f, 0.8f); }
        else
        {
            bool stale = _ch47Res.Sig != Ch47Sig();
            _ch47Check.Text = (stale ? "(changed since the check — check again) " : "") + _ch47Res.Summary + string.Concat(_ch47Res.Hits.Take(5).Select(h => "\n• " + h.Text)) + (_ch47Res.Hits.Count > 5 ? $"\n… {_ch47Res.Hits.Count - 5} more" : "") + (_ch47Res.LowSegs > 0 ? $"\n{_ch47Res.LowSegs} leg(s) dip below 30 m above the ground (yellow): the server lifts the CH47 there." : "");
            _ch47Check.Modulate = stale ? new Color(0.8f, 0.8f, 0.8f) : _ch47Res.Hits.Count == 0 ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.55f, 0.45f);
        }
        _ch47Fly.Disabled = _ch47Res == null || _ch47Res.Hits.Count == 0;
    }

    // per tick (PathEdTick)
    int _ch47LastInt = -2; string _ch47LastResSig;
    void Ch47Tick()
    {
        Ch47MarksTick();
        string rs = $"{_ch47Res?.GetHashCode()}";
        if (_selPath != null && _selPath.BlobKind == 3 && (_pedInterest != _ch47LastInt || rs != _ch47LastResSig)) { _ch47LastInt = _pedInterest; _ch47LastResSig = rs; PedRefreshInterest(true); }
        if (_ch47Info != null && IsInstanceValid(_ch47Info) && _ch47Info.IsVisibleInTree()) Ch47UiRefresh(false);
    }
}
