using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Linq;
using GameObject = AssetStudio.GameObject;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Path Tools ▸ Nodes ▸ "Snap to nearest rail node": a selected rail node moves to exactly the position where the game
// joins rails. The server's CollateTrainTracks links two TrainTrackSplines when their ends are < 0.1 m apart and their
// tangents < 10° apart (an end on another spline's interior node splits it into a junction). A rail path becomes a
// TrainTrackSpline at its nodes + 0.41 m (GenerateRailMeshes.AddTrackSpline), so:
//   • another rail path's node: the same position (its tangent: next − previous node);
//   • a TrainTrackSpline end inside a placed prefab (trainyard, train stations, tunnels, rail pieces): spline end − 0.41 m,
//     direction = the spline's end tangent;
//   • a TerrainPathConnect of type Rail (where the generator starts a monument's rail: GenerateRailLayout walks out from
//     it along its forward axis): its position + forward.
// With "Align direction" an end node's neighbour moves onto that tangent (same distance), so the last segment — the
// path's end tangent (PathInterpolator.RecalculateTangents) — matches within the 10°. A node snapped onto a prefab gets
// its Start/End flag (connected end: not snapped to the terrain, GenerateRailLayout sets it at stations). The candidate
// is shown in the world (cyan marker + line) and in the panel before snapping; one undo step.
public partial class Main
{
    const float RailSplineLift = 0.41f, RailSnapRange = 250f;
    sealed class RailEnd { public Vector3 Pos, Dir; public string What; public bool Prefab; public Inst Ins; public PathViz Path; public int Node = -1; }
    readonly Dictionary<string, List<(Transform3D, Vector3, int)>> _railPrefabEnds = new(StringComparer.OrdinalIgnoreCase);   // per prefab path, prefab-root Godot space; kind 0 spline end, 1 TerrainPathConnect
    Button _rsBtn; Label _rsInfo; CheckBox _rsAlign; RailEnd _rsCand; string _rsSig; Node3D _rsViz;

    void BuildPPRailSnap(VBoxContainer v)
    {
        var r = PPRow(v);
        _rsBtn = PPBtn(r, "RailSnap", "Snap to nearest rail node", "Move the selected rail node exactly onto the nearest rail end: another rail's node, or a rail end inside a placed prefab (trainyard, station, tunnel, track piece) — the game joins rails whose ends are at the same position", () => PedMsg(RailSnapSelected(_rsAlign.ButtonPressed)));
        _rsAlign = PP("RailSnapAlign", new CheckBox { Text = "Align direction", ButtonPressed = true, TooltipText = "End node: also turn the last segment onto the joined track's direction (the game needs < 10°)" });
        r.AddChild(_rsAlign);
        _rsInfo = PPLabel("", 11f, new Color(0.55f, 0.9f, 1f));
        v.AddChild(_rsInfo);
        var t = new Godot.Timer { WaitTime = 0.2, Autostart = true };
        t.Timeout += () => RailSnapRefresh(false);
        v.AddChild(t);
        RailSnapRefresh(true);
    }

    bool RailSnapNodeOk(out PathViz pv, out int ni)
    {
        pv = _selPath; ni = _selNode;
        return pv != null && pv.BlobKind == 0 && PathTypeOf(pv) == "Rail" && ni >= 0 && ni < pv.Data.nodes.Length;
    }

    void RailSnapRefresh(bool force)
    {
        if (_rsInfo == null || !IsInstanceValid(_rsInfo)) return;
        bool vis = _rsInfo.GetParent<Control>().IsVisibleInTree();   // the Nodes tab (the label itself is hidden while no rail node is selected)
        bool ok = RailSnapNodeOk(out var pv, out int ni);
        _rsBtn.Visible = _rsAlign.Visible = _rsInfo.Visible = ok;
        if (!ok || !vis) { _rsCand = null; RailSnapVizFree(); _rsSig = null; return; }
        var n = pv.Data.nodes[ni];
        string sig = $"{pv.GetHashCode()}|{ni}|{n.x:F3}|{n.y:F3}|{n.z:F3}|{pv.Data.nodes.Length}|{instances.Count}|{_pathVizes.Count}";
        if (!force && sig == _rsSig) return;
        _rsSig = sig;
        _rsCand = RailSnapFind(pv, ni);
        if (_rsCand == null) { _rsInfo.Text = $"No rail node or prefab rail end within {RailSnapRange:0} m."; _rsBtn.Disabled = true; RailSnapVizFree(); return; }
        var p = NodeU(n); float d = p.DistanceTo(_rsCand.Pos);
        _rsBtn.Disabled = d < 0.001f;
        _rsInfo.Text = d < 0.001f ? $"Joined to {_rsCand.What} (same position)." : $"Nearest: {_rsCand.What}, {d:0.00} m away (cyan marker).";
        RailSnapViz(GU(p), GU(_rsCand.Pos), GU(_rsCand.Dir));
    }

    static Vector3 NodeU(VD n) => new(n.x, n.y, n.z);
    static Vector3 GU(Vector3 g) => new(g.X, g.Y, -g.Z);   // Godot → Unity (and back) for Godot Vector3s

    // Every rail end the game could join this node to (Unity space positions / directions).
    List<RailEnd> RailEnds(PathViz self, int selfNode)
    {
        var l = new List<RailEnd>();
        foreach (var pv in _pathVizes)
        {
            if (pv.BlobKind != 0 || PathTypeOf(pv) != "Rail" || pv.Data?.nodes == null || pv.Data.nodes.Length < 2) continue;
            var nn = pv.Data.nodes; int cnt = nn.Length;
            bool ring = false;   // its own other end counts only when the rail already comes back round to it, else it would fold up
            if (pv == self)
            {
                float len = 0f; for (int i = 1; i < cnt; i++) len += NodeU(nn[i]).DistanceTo(NodeU(nn[i - 1]));
                ring = cnt > 3 && NodeU(nn[0]).DistanceTo(NodeU(nn[cnt - 1])) < len * 0.4f;
            }
            for (int i = 0; i < cnt; i++)
            {
                if (pv == self && !ring) break;
                if (pv == self && !((selfNode == 0 && i == cnt - 1) || (selfNode == cnt - 1 && i == 0))) continue;   // own path: only the opposite end (closing a loop)
                var a = nn[Math.Max(0, i - 1)]; var b = nn[Math.Min(cnt - 1, i + 1)];
                var dir = new Vector3(b.x - a.x, b.y - a.y, b.z - a.z).Normalized();
                string end = i == 0 ? "start" : i == cnt - 1 ? "end" : $"node {i}";
                l.Add(new RailEnd { Pos = new Vector3(nn[i].x, nn[i].y, nn[i].z), Dir = i == 0 ? -dir : dir, What = $"'{pv.Data.name}' {end}", Path = pv, Node = i });
            }
        }
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string path = InstPath(ins);
            var ends = RailPrefabEnds(path);
            if (ends.Count == 0) continue;
            var xf = ins.Node.GlobalTransform;
            string nm = System.IO.Path.GetFileNameWithoutExtension(path);
            foreach (var (lx, dir, kind) in ends)
            {
                var w = xf * lx;
                var wd = (xf.Basis * dir).Normalized();
                var pos = GU(w.Origin);
                if (kind == 0) pos.Y -= RailSplineLift;
                l.Add(new RailEnd { Pos = pos, Dir = GU(wd), What = kind == 0 ? $"{nm} rail end" : $"{nm} rail connection", Prefab = true, Ins = ins });
            }
        }
        return l;
    }

    RailEnd RailSnapFind(PathViz pv, int ni) => RailSnapFind(pv, ni, RailSnapRange);

    // Nearest candidate within `range` metres (the Fix Rail Nodes window sets its own reach; the Nodes tab keeps 250 m).
    RailEnd RailSnapFind(PathViz pv, int ni, float range)
    {
        var pg = NodeU(pv.Data.nodes[ni]);
        RailEnd best = null; float bd = Mathf.Max(0.01f, range);
        foreach (var e in RailEnds(pv, ni)) { float d = e.Pos.DistanceTo(pg); if (d <= bd) { bd = d; best = e; } }
        return best;
    }

    static readonly string[] RailScanSkip = { "/foliage/", "/nature/", "/rocks/", "/resource/", "/collectable/", "/decor/", "/clutter/", "/bushes/", "/trees/", "/cliff", "/ores/", "/deployable/" };

    // TrainTrackSpline ends (points / tangents in the spline's local space) and Rail TerrainPathConnects of a prefab, in
    // prefab-root Godot space. Inactive objects are skipped (the server's FindObjectsByType doesn't see them).
    List<(Transform3D, Vector3, int)> RailPrefabEnds(string path)
    {
        if (string.IsNullOrEmpty(path)) return new();
        if (_railPrefabEnds.TryGetValue(path, out var l)) return l;
        l = new();
        _railPrefabEnds[path] = l;
        string lp = path.ToLowerInvariant();
        if (RailScanSkip.Any(lp.Contains)) return l;
        var root = ResolveDataGo(path);
        if (root == null) return l;
        var stack = new Stack<GameObject>(); stack.Push(root);
        var seen = new HashSet<long>();
        while (stack.Count > 0)
        {
            var g = stack.Pop();
            if (g == null || !seen.Add(g.m_PathID)) continue;
            g.EnsureLinks();
            if (!g.m_IsActive && g != root) continue;
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                if (ms.m_ClassName != "TrainTrackSpline" && ms.m_ClassName != "TerrainPathConnect") continue;
                var f = SimFields(mb);
                if (f == null) continue;
                var gx = SimRootXf(g);
                if (ms.m_ClassName == "TerrainPathConnect")
                {
                    if ((int)IOF(f, "Type", -1) != 6) continue;   // InfrastructureType.Rail
                    l.Add((gx, -gx.Basis.Z.Normalized(), 1));     // Unity forward = Godot −Z
                    continue;
                }
                if (f["points"] is not System.Collections.IList pts || pts.Count < 2) continue;
                var tg = f["tangents"] as System.Collections.IList;
                Vector3 P(int i) { var u = VolVec3(pts[i]); return new Vector3(u.X, u.Y, -u.Z); }
                Vector3 T(int i) { if (tg == null || i >= tg.Count) return Vector3.Zero; var u = VolVec3(tg[i]); return new Vector3(u.X, u.Y, -u.Z); }
                int last = pts.Count - 1;
                var t0 = T(0); if (t0.LengthSquared() < 1e-8f) t0 = P(1) - P(0);
                var t1 = T(last); if (t1.LengthSquared() < 1e-8f) t1 = P(last) - P(last - 1);
                // outward directions: away from the spline at each end (the joining track continues that way)
                l.Add((new Transform3D(gx.Basis, gx * P(0)), (gx.Basis * -t0).Normalized(), 0));
                l.Add((new Transform3D(gx.Basis, gx * P(last)), (gx.Basis * t1).Normalized(), 0));
            }
            foreach (var ch in GoChildren(g)) stack.Push(ch);
        }
        return l;
    }

    // Snap an arbitrary rail node into `arr` without pushing. Fix Rail Nodes uses this for every loose end, then batches the
    // path edits into one undo step. Returns false when nothing is within `range` (the configured distance in the window).
    bool RailSnapInto(PathViz pv, int ni, VD[] arr, float range, bool align, ref bool aS, ref bool aE, out RailEnd c, out float moved, out string turned)
    {
        c = RailSnapFind(pv, ni, range);
        moved = 0f; turned = "";
        if (c == null) return false;
        int cnt = arr.Length;
        moved = NodeU(arr[ni]).DistanceTo(c.Pos);
        arr[ni] = new VD(c.Pos.X, c.Pos.Y, c.Pos.Z);
        bool isEnd = ni == 0 || ni == cnt - 1;
        if (align && isEnd && cnt >= 2 && c.Dir.LengthSquared() > 1e-6f)
        {
            int nb = ni == 0 ? 1 : cnt - 2;
            var o = new Vector3(arr[nb].x, arr[nb].y, arr[nb].z); var p = c.Pos;
            float dist = Mathf.Max(4f, o.DistanceTo(p));
            // the path continues the joined track: it leaves the joint along that track's outward direction; at an interior
            // node of another rail (a junction) either way along the track works — take the one closer to the current shape
            var into = c.Dir.Normalized();
            if (c.Path != null && c.Node > 0 && c.Node < c.Path.Data.nodes.Length - 1 && (o - p).Dot(into) < 0f) into = -into;
            var no = p + into * dist;
            float ang = Mathf.RadToDeg((o - p).Normalized().AngleTo(into));
            arr[nb] = new VD(no.X, no.Y, no.Z);
            turned = $", node {nb} turned {ang:0.#}° onto the track direction";
        }
        if (c.Prefab) { if (ni == 0) aS = true; if (ni == cnt - 1) aE = true; }
        return true;
    }

    public string RailSnapSelected(bool align)
    {
        if (!RailSnapNodeOk(out var pv, out int ni)) return "fail: select a node of a rail";
        var pd = pv.Data; var arr = CloneNodes(pd.nodes); int cnt = arr.Length;
        bool aS = pd.start, aE = pd.end;
        if (!RailSnapInto(pv, ni, arr, RailSnapRange, align, ref aS, ref aE, out var c, out var moved, out var turned))
            return $"fail: no rail node or prefab rail end within {RailSnapRange:0} m";
        PushPathNodes(pv, "snap rail node", arr, aS, aE, ni);
        _rsSig = null; RailSnapRefresh(true);
        return $"snapped node {ni} of '{pd.name}' to {c.What} ({moved:0.00} m){turned}";
    }

    // ---- world marker -------------------------------------------------------------------------------
    void RailSnapVizFree() { if (_rsViz != null && IsInstanceValid(_rsViz)) _rsViz.QueueFree(); _rsViz = null; }

    void RailSnapViz(Vector3 from, Vector3 to, Vector3 dir)
    {
        RailSnapVizFree();
        if (_pathsRoot == null || !IsInstanceValid(_pathsRoot)) return;
        _rsViz = new Node3D { Name = "RailSnapCandidate" };
        _pathsRoot.AddChild(_rsViz);
        var mat = new StandardMaterial3D { AlbedoColor = new Color(0.2f, 0.95f, 1f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true, RenderPriority = 2 };
        float s = Mathf.Max(0.6f, _handleSize * 0.9f);
        _rsViz.AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = s, Height = s * 2f }, MaterialOverride = mat, Position = to + Vector3.Up * 0.41f, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Lines, mat);
        im.SurfaceAddVertex(from + Vector3.Up * 0.41f); im.SurfaceAddVertex(to + Vector3.Up * 0.41f);
        if (dir.LengthSquared() > 1e-6f) { im.SurfaceAddVertex(to + Vector3.Up * 0.41f); im.SurfaceAddVertex(to + Vector3.Up * 0.41f + dir.Normalized() * 8f); }
        im.SurfaceEnd();
        _rsViz.AddChild(new MeshInstance3D { Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
    }
}
