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

// Path editing for every path kind (roads, rivers, rails, powerlines, cargo-ship ocean path, APC routes),
// modelled on the standard map editor's path tool:
//   • nodes sit at their stored 3D position (BasePathNode = Transform at the node); click a node to select + drag it
//     (XZ follows the terrain like standard terrain-snapped node placement; rails/rivers keep their clearance,
//     the ocean path stays on its plane), Shift+click adds/removes nodes from the selection, Ctrl+A selects all;
//   • gizmo arrows (red X, green Y, blue Z) move the selection along one axis; the ocean path has no Y handle
//     (other editors restrict it to ZX);
//   • Ctrl+click terrain appends a node at the nearer end (PathTool.Update: Ctrl+LMB), Ctrl+click a node inserts one
//     before it (Ctrl+RMB in other editors), Delete removes the selected nodes (a path keeps ≥ 2);
//   • a dragged end node snaps to a node of another path of the same type within 5 m (BasePathNode.GetClosestNodeInRange);
//   • Create at View Centre = PathTool.CreateNewPath: 3 nodes ±25 m along X (APC: 10 m square + interest node at the
//     centre, ocean: square loop 50 m inside the map edge); Resample = BasePath.FillBetweenAnchorNodes (7.5 m linear);
//   • node index labels in world space; APC interest nodes are edited (they were pass-through before);
//   • path picking uses the drawn centre line in screen space instead of the whole path's bounding box.
// Every edit is one undo step (PathNodesOp / PathPropsOp / InterestOp). Live meshes rebuild at most every 70 ms.
public partial class Main
{
    readonly List<int> _pedSel = new();            // selected node indices of _selPath (contains _selNode when ≥ 0)
    PathViz _pedSelPath; int _pedSelN = -1;
    VD[] _pedBefore; int _pedAxis = -1; bool _pedDrag; Vector3 _pedPivot0, _pedHit0; float _pedAxisS0;
    ulong _pedRebuiltMs; bool _pedMeshDirty;
    int _pedInterest = -1; List<VD> _pedInterestBefore;
    Node3D _pedGizmo; readonly MeshInstance3D[] _pedArrows = new MeshInstance3D[3];
    Node3D _pedLabelRoot; PathViz _pedLabelPath; int _pedLabelN = -1, _pedLabelStep = 1; readonly List<Label3D> _pedLabels = new();
    MultiMeshInstance3D _pedSelMM, _pedIntMM; PathViz _pedIntPath; int _pedIntN = -1;
    bool _pedShowNumbers = true, _pedPrecisePick = true;
    VBoxContainer _pedBox; Label _pedInfo, _pedMsg; CheckBox _pedSpline, _pedStart, _pedEnd, _pedSiding; SpinBox _pedRand, _pedMeshOff, _pedHier;
    OptionButton _pedSplatOpt, _pedTopoOpt; bool _pedSync; Button _pedIntAdd, _pedIntDel;
    readonly Dictionary<PathViz, List<VD>> _pedInterestNodes = new();
    static readonly (string name, int bits)[] PedTopoPresets = { ("default", 0), ("Road", 2048), ("Road + Roadside", 2048 | 4096), ("River", 16384), ("River + Riverside", 16384 | 32768), ("Rail", 524288), ("Rail + Railside", 524288 | 1048576) };
    const float PedSnapDist = 5f, PedResample = 7.5f;

    static string PathTypeOf(PathViz pv)
    {
        if (pv == null) return null;
        if (pv.BlobKind == 1) return "Ocean";
        if (pv.BlobKind == 2) return "APC";
        if (pv.BlobKind == 3) return "CH47";
        if (pv.BlobKind == 4) return "Crate CH47";   // CrateEvent.cs
        if (pv.BlobKind == 5) return "NPC";   // NpcPatrols.cs
        string n = pv.Data?.name ?? "";
        foreach (var t in new[] { "Road", "River", "Rail", "Powerline" }) if (n.StartsWith(t, System.StringComparison.OrdinalIgnoreCase)) return t;
        return "Road";
    }

    // Normal paths show their nodes at the stored height (as other editors do). Maps whose nodes were never given heights (all 0)
    // fall back to the terrain.
    bool PathUsesNodeY(PD pd)
    {
        if (pd?.nodes == null) return false;
        foreach (var n in pd.nodes) if (n.y != 0f) return true;
        return false;
    }

    // Cargo ship path is a closed loop (the ship returns to node 0).
    static List<Vector3> OceanLoopPts(PD pd)
    {
        var l = BlobPts(pd);
        if (l.Count >= 3) l.Add(l[0]);
        return l;
    }

    // ---- selection helpers ------------------------------------------------------------------------
    void PedSyncSel()
    {
        int n = _selPath?.Data?.nodes?.Length ?? -1;
        if (_selPath != _pedSelPath) { _pedSel.Clear(); _pedInterest = -1; _pedSelPath = _selPath; }
        if (n != _pedSelN) { _pedSel.RemoveAll(i => i >= n); _pedSelN = n; }
        if (_selNode < 0 || _selNode >= n) { if (_pedSel.Count > 0 && !_pedDrag) _pedSel.Clear(); }
        else if (!_pedSel.Contains(_selNode)) { _pedSel.Clear(); _pedSel.Add(_selNode); }
    }

    // Node set an operation applies to: the multi-selection, else the primary node.
    List<int> PedTargets() { PedSyncSel(); return _pedSel.Count > 0 ? new List<int>(_pedSel) : new List<int>(); }

    public bool PathEdSelectAll()
    {
        if (_selPath?.Data?.nodes == null) return false;
        PedSyncSel();
        _pedSel.Clear(); for (int i = 0; i < _selPath.Data.nodes.Length; i++) _pedSel.Add(i);
        if (_selNode < 0) _selNode = 0;
        PedMsg($"selected all {_pedSel.Count} nodes of '{_selPath.Data.name}'");
        return true;
    }

    void PedMsg(string s) { GD.Print("[pathed] " + s); if (_pedMsg != null && IsInstanceValid(_pedMsg)) _pedMsg.Text = s; }

    Vector3 PedNodeG(PathViz pv, int i) => i < _nodeWorld.Count && pv == _selPath ? _nodeWorld[i] : NodeWorldPos(pv, pv.Data.nodes[i]);

    // Refresh one node's handle after an in-place edit (the handle MultiMesh belongs to SelectPath).
    void PedRefreshHandle(int i)
    {
        if (_selPath == null || i < 0 || i >= _nodeWorld.Count || i >= _selPath.Data.nodes.Length) return;
        var wp = NodeWorldPos(_selPath, _selPath.Data.nodes[i]);
        _nodeWorld[i] = wp;
        if (_handleMM != null && IsInstanceValid(_handleMM) && i < _handleMM.Multimesh.InstanceCount) _handleMM.Multimesh.SetInstanceTransform(i, new GTransform(Basis.Identity, wp));
        if (i < _pedLabels.Count && _pedLabelStep == 1 && IsInstanceValid(_pedLabels[i])) _pedLabels[i].Position = wp + new Vector3(0, _handleSize * 0.9f + 1f, 0);
    }

    // ---- mouse ---------------------------------------------------------------------------------------
    public bool PathEdMouseDown(Vector2 mouse)
    {
        if (_selPath?.Data?.nodes == null || _cam == null) return false;
        PedSyncSel();
        var pv = _selPath; var pd = pv.Data;
        bool ctrl = Input.IsKeyPressed(Key.Ctrl), shift = Input.IsKeyPressed(Key.Shift);
        // 1) gizmo arrow
        int axis = PedPickAxis(mouse);
        if (axis >= 0 && _pedSel.Count > 0) { PedBeginDrag(mouse, axis); return true; }
        if (pv.BlobKind == 1 && CargoAdvMouseDown(mouse)) return true;   // CargoAdvanced.cs: stop / no-leave area handles
        // 2) APC interest node / CH47 drop point / crate event landing point
        if (pv.BlobKind is 2 or 3 or 4)
        {
            int ii = PedPickInterest(mouse);
            if (ii >= 0)
            {
                _pedInterest = ii; _selNode = -1; _pedSel.Clear();
                _pedInterestBefore = PedInterest(pv).Select(v => new VD(v.x, v.y, v.z)).ToList();
                _pedDrag = true; _pedAxis = -1; _nodeDragging = true; _nodeBefore = null;
                PedMsg($"interest node {ii} — drag to move, Delete removes it");
                return true;
            }
        }
        int ni = PickPathNode(mouse);
        if (ni >= 0)
        {
            _pedInterest = -1;
            if (ctrl) { PedInsertBefore(ni); return true; }
            if (shift)
            {
                if (_pedSel.Contains(ni)) { _pedSel.Remove(ni); _selNode = _pedSel.Count > 0 ? _pedSel[^1] : -1; }
                else { _pedSel.Add(ni); _selNode = ni; }
                PedMsg($"{_pedSel.Count} node(s) selected");
                return true;
            }
            if (!_pedSel.Contains(ni) || _pedSel.Count <= 1) { _pedSel.Clear(); _pedSel.Add(ni); }
            _selNode = ni;
            PedBeginDrag(mouse, -1);
            return true;
        }
        if (ctrl)
        {
            if (!RayTerrain(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), out var hit)) return true;
            PedAppendNear(hit);
            return true;
        }
        return false;
    }

    void PedBeginDrag(Vector2 mouse, int axis)
    {
        var pd = _selPath.Data;
        _pedBefore = CloneNodes(pd.nodes);
        _pedAxis = axis; _pedDrag = true;
        _pedPivot0 = PedPivot();
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (axis >= 0) _pedAxisS0 = PedAxisParam(o, d, _pedPivot0, PedAxisDir(axis));
        else _pedHit0 = PedFreeHit(o, d, _pedPivot0);
        if (_selNode < 0 && _pedSel.Count > 0) _selNode = _pedSel[0];
        var n = pd.nodes[_selNode];
        _nodeBefore = new VD(n.x, n.y, n.z);
        _nodeDragY = _pedPivot0.Y;
        _nodeDragging = true;
    }

    Vector3 PedFreeHit(Vector3 o, Vector3 d, Vector3 pivot)
    {
        if (_selPath.BlobKind != 1 && RayTerrain(o, d, out var hit)) return hit;
        return RayPlane(o, d, pivot.Y, out var p) ? p : pivot;
    }

    static Vector3 PedAxisDir(int axis) => axis == 0 ? Vector3.Right : axis == 1 ? Vector3.Up : Vector3.Forward;   // Rust Z (north) = Godot −Z

    static float PedAxisParam(Vector3 o, Vector3 d, Vector3 p, Vector3 a)
    {
        var w0 = p - o; float b = a.Dot(d), dd = a.Dot(w0), e = d.Dot(w0), den = 1f - b * b;
        return System.Math.Abs(den) < 1e-5f ? 0f : (b * e - dd) / den;
    }

    // Called from MovePathNodeTo while _nodeDragging.
    public bool PathEdMoveNode(Vector2 mouse)
    {
        if (CargoAdvMove(mouse)) return true;   // CargoAdvanced.cs
        if (!_pedDrag || _selPath == null) return false;
        var pv = _selPath; var pd = pv.Data;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (_pedInterest >= 0)
        {
            var list = PedInterest(pv);
            if (_pedInterest < list.Count && RayTerrain(o, d, out var ih)) { list[_pedInterest] = new VD(ih.X, HeightAt(ih.X, ih.Z), -ih.Z); PedRefreshInterest(true); if (pv.BlobKind is 3 or 4) PedRebuildThrottled(); }
            return true;
        }
        if (_pedBefore == null || _pedBefore.Length != pd.nodes.Length) return true;
        var targets = PedTargets();
        if (_pedAxis >= 0)
        {
            var a = PedAxisDir(_pedAxis);
            float s = PedAxisParam(o, d, _pedPivot0, a) - _pedAxisS0;
            var dg = a * s;   // Godot delta
            foreach (int i in targets) { var b = _pedBefore[i]; pd.nodes[i] = new VD(b.x + dg.X, b.y + dg.Y, b.z - dg.Z); }
        }
        else
        {
            var hit = PedFreeHit(o, d, _pedPivot0);
            float dx = hit.X - _pedHit0.X, dz = hit.Z - _pedHit0.Z;
            string type = PathTypeOf(pv);
            bool keepClear = type == "Rail" || type == "River", ch47 = pv.BlobKind is 3 or 4;   // CH47: keeps its height above the ground / sea
            foreach (int i in targets)
            {
                var b = _pedBefore[i];
                float gx = b.x + dx, gz = -b.z + dz, y = b.y;
                if (pv.BlobKind != 1)
                {
                    float h = ch47 ? Ch47Ground(gx, gz) : HeightAt(gx, gz);
                    y = ch47 ? b.y + (h - Ch47Ground(b.x, -b.z)) : keepClear ? b.y + (h - HeightAt(b.x, -b.z)) : h;
                }
                pd.nodes[i] = new VD(gx, y, -gz);
            }
            // standard: a single dragged node snaps onto a node of another path of the same type within 5 m
            if (targets.Count == 1 && pv.BlobKind == 0 && PedSnapTarget(pv, pd.nodes[targets[0]], out var snap)) pd.nodes[targets[0]] = snap;
        }
        foreach (int i in targets) PedRefreshHandle(i);
        if (pv.BlobKind == 1) _oceanDirty = true; else if (pv.BlobKind == 2) _apcDirty = true;
        PedRebuildThrottled();
        return true;
    }

    bool PedSnapTarget(PathViz pv, VD n, out VD snap)
    {
        snap = null; string type = PathTypeOf(pv); float best = PedSnapDist * PedSnapDist;
        foreach (var o in _pathVizes)
        {
            if (o == pv || o.BlobKind != 0 || PathTypeOf(o) != type || o.Data?.nodes == null) continue;
            foreach (var q in o.Data.nodes)
            {
                float dx = q.x - n.x, dy = q.y - n.y, dz = q.z - n.z, d2 = dx * dx + dy * dy + dz * dz;
                if (d2 < best) { best = d2; snap = new VD(q.x, q.y, q.z); }
            }
        }
        return snap != null;
    }

    void PedRebuildThrottled()
    {
        ulong now = Time.GetTicksMsec();
        if (now - _pedRebuiltMs >= 70) { RebuildPathViz(_selPath); _pedRebuiltMs = Time.GetTicksMsec(); _pedMeshDirty = false; }
        else _pedMeshDirty = true;
    }

    // Called from CommitNodeDrag (mouse release). Pushes one undo step for the whole selection and stops the stock
    // single-node PathNodeOp from being pushed as well.
    public void PathEdDragEnd()
    {
        if (CargoAdvDragEnd()) return;   // CargoAdvanced.cs
        if (!_pedDrag) return;
        _pedDrag = false;
        var pv = _selPath;
        if (pv == null) return;
        if (_pedInterest >= 0)
        {
            var after = PedInterest(pv).Select(v => new VD(v.x, v.y, v.z)).ToList();
            if (_pedInterestBefore != null && !PedSameNodes(_pedInterestBefore, after)) { PedWriteInterest(pv); Push(new InterestOp(this, pv, _pedInterestBefore, after)); }   // write: the saved / synced XML follows the drag
            _pedInterestBefore = null; _nodeDragging = false;
            return;
        }
        var pd = pv.Data;
        if (_pedMeshDirty) { RebuildPathViz(pv); _pedMeshDirty = false; }
        if (_pedBefore != null && _pedBefore.Length == pd.nodes.Length && !PedSameNodes(_pedBefore, pd.nodes))
            Push(new PathNodesOp(this, pv, _pedSel.Count > 1 ? $"move {_pedSel.Count} path nodes" : "move path node", _pedBefore, pd.nodes, pd.start, pd.end, pd.start, pd.end, _selNode, _selNode));
        _pedBefore = null;
        if (_selNode >= 0 && _selNode < pd.nodes.Length) { var n = pd.nodes[_selNode]; _nodeBefore = new VD(n.x, n.y, n.z); }   // suppress PathNodeOp
    }

    static bool PedSameNodes(IList<VD> a, IList<VD> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (a[i].x != b[i].x || a[i].y != b[i].y || a[i].z != b[i].z) return false;
        return true;
    }

    // ---- node add / insert / delete ----------------------------------------------------------------
    VD PedNewNode(PathViz pv, float gx, float gz) => new VD(gx, pv.BlobKind == 1 ? 0f : pv.BlobKind == 3 ? Ch47Ground(gx, gz) + _ch47Cfg.Height : pv.BlobKind == 4 ? Ch47Ground(gx, gz) + CevHeight(pv) : HeightAt(gx, gz), -gz);

    void PedAppendNear(Vector3 hit)
    {
        var pv = _selPath; var nodes = pv.Data.nodes; int n = nodes.Length;
        var nn = PedNewNode(pv, hit.X, hit.Z);
        float d0 = new Vector2(nodes[0].x - nn.x, nodes[0].z - nn.z).Length(), d1 = new Vector2(nodes[n - 1].x - nn.x, nodes[n - 1].z - nn.z).Length();
        var list = new List<VD>(CloneNodes(nodes));
        int at = d0 < d1 ? 0 : n;
        list.Insert(at, nn);
        _pedSel.Clear(); _pedSel.Add(at);
        PushPathNodes(pv, "add path node", list.ToArray(), pv.Data.start, pv.Data.end, at);
        PedMsg($"added node {at} to '{pv.Data.name}' (nodes={n + 1})");
    }

    void PedInsertBefore(int i)
    {
        var pv = _selPath; var nodes = pv.Data.nodes; int n = nodes.Length;
        VD a = nodes[i], nn;
        if (i > 0) { var b = nodes[i - 1]; nn = PedNewNode(pv, (a.x + b.x) * 0.5f, -(a.z + b.z) * 0.5f); if (PathTypeOf(pv) is "Rail" or "River" or "CH47" or "Crate CH47") nn.y = (a.y + b.y) * 0.5f; }
        else { var b = nodes[1]; nn = PedNewNode(pv, a.x + (a.x - b.x) * 0.5f, -(a.z + (a.z - b.z) * 0.5f)); }
        var list = new List<VD>(CloneNodes(nodes)); list.Insert(i, nn);
        _pedSel.Clear(); _pedSel.Add(i);
        PushPathNodes(pv, "insert path node", list.ToArray(), pv.Data.start, pv.Data.end, i);
        PedMsg($"inserted node {i} in '{pv.Data.name}' (nodes={n + 1})");
    }

    // Delete key: interest node, else the selected nodes, else the path.
    public void PathEdDelete()
    {
        if (_selPath == null) return;
        if (_selPath.BlobKind == 1 && _caSelKind != 0 && CargoAdvDeleteSel() == "ok") return;   // CargoAdvanced.cs
        PedSyncSel();
        var pv = _selPath;
        if (_pedInterest >= 0 && pv.BlobKind is 2 or 3 or 4) { PedDeleteInterest(); return; }
        var t = PedTargets();
        if (t.Count == 0) { DeleteSelectedPath(); return; }
        if (t.Count == 1) { PathDeleteNode(); return; }
        int n = pv.Data.nodes.Length;
        if (n - t.Count < 2) { PedMsg("a path needs at least 2 nodes — delete the path instead"); return; }
        var del = new HashSet<int>(t);
        var list = new List<VD>(); for (int i = 0; i < n; i++) if (!del.Contains(i)) list.Add(new VD(pv.Data.nodes[i].x, pv.Data.nodes[i].y, pv.Data.nodes[i].z));
        int sel = System.Math.Min(t.Min(), list.Count - 1);
        _pedSel.Clear();
        PushPathNodes(pv, $"delete {t.Count} path nodes", list.ToArray(), pv.Data.start, pv.Data.end, sel);
        PedMsg($"deleted {t.Count} nodes of '{pv.Data.name}' (nodes={list.Count})");
    }

    // ---- node tools ---------------------------------------------------------------------------------
    public string PathEdSnapToTerrain()
    {
        var pv = _selPath; if (pv?.Data?.nodes == null) return PedFail("no path selected");
        if (pv.BlobKind == 1) return PedFail("the ocean path has no terrain height");
        if (pv.BlobKind == 3) return Ch47SetHeight();   // CH47: the flight height above the ground
        if (pv.BlobKind == 4) return CevSetHeight(pv);   // crate event path (CrateEvent.cs)
        var t = PedTargets(); if (t.Count <= 1) t = Enumerable.Range(0, pv.Data.nodes.Length).ToList();
        var arr = CloneNodes(pv.Data.nodes);
        foreach (int i in t) arr[i].y = HeightAt(arr[i].x, -arr[i].z);
        PushPathNodes(pv, "snap path nodes to terrain", arr, pv.Data.start, pv.Data.end, _selNode);
        PedMsg($"snapped {t.Count} node(s) of '{pv.Data.name}' to the terrain");
        return "ok";
    }

    // BasePath.FillBetweenAnchorNodes: every segment split into ceil(len / 7.5) equal steps (linear, keeps the nodes).
    public string PathEdResample()
    {
        var pv = _selPath; if (pv?.Data?.nodes == null) return PedFail("no path selected");
        var src = pv.Data.nodes; var list = new List<VD> { new VD(src[0].x, src[0].y, src[0].z) };
        for (int i = 0; i < src.Length - 1; i++)
        {
            var a = src[i]; var b = src[i + 1];
            float len = new Vector3(b.x - a.x, b.y - a.y, b.z - a.z).Length();
            if (len <= 0f) continue;
            int k = Mathf.CeilToInt(len / PedResample);
            for (int j = 1; j <= System.Math.Max(1, k - 1); j++)
            {
                float t = k <= 1 ? 1f : j / (float)(k - 1);
                if (k > 1 && j == k - 1) t = 1f;
                list.Add(new VD(Mathf.Lerp(a.x, b.x, t), Mathf.Lerp(a.y, b.y, t), Mathf.Lerp(a.z, b.z, t)));
            }
        }
        if (list.Count == src.Length) return PedFail("already spaced ≤ 7.5 m");
        _pedSel.Clear();
        PushPathNodes(pv, "resample path", list.ToArray(), pv.Data.start, pv.Data.end, -1);
        PedMsg($"resampled '{pv.Data.name}': {src.Length} → {list.Count} nodes");
        return "ok";
    }

    // One pass of neighbour averaging on the selected (or all interior) nodes; ends stay put.
    public string PathEdSmooth()
    {
        var pv = _selPath; if (pv?.Data?.nodes == null) return PedFail("no path selected");
        var src = pv.Data.nodes; int n = src.Length; if (n < 3) return PedFail("needs ≥ 3 nodes");
        var t = PedTargets(); if (t.Count <= 1) t = Enumerable.Range(1, n - 2).ToList();
        bool loop = pv.BlobKind is 1 or 3;
        var arr = CloneNodes(src);
        foreach (int i in t)
        {
            int a = i - 1, b = i + 1;
            if (a < 0) { if (!loop) continue; a = n - 1; }
            if (b >= n) { if (!loop) continue; b = 0; }
            arr[i] = new VD(src[i].x * 0.5f + (src[a].x + src[b].x) * 0.25f, src[i].y * 0.5f + (src[a].y + src[b].y) * 0.25f, src[i].z * 0.5f + (src[a].z + src[b].z) * 0.25f);
        }
        PushPathNodes(pv, "smooth path", arr, pv.Data.start, pv.Data.end, _selNode);
        PedMsg($"smoothed {t.Count} node(s) of '{pv.Data.name}'");
        return "ok";
    }

    string PedFail(string s) { PedMsg(s); return "fail: " + s; }

    // ---- create (PathTool.CreateNewPath) ------------------------------------------------------------
    public string PathEdCreateAtView(string type = null)
    {
        if (_world == null || _pathsRoot == null || _cam == null) return PedFail("no map");
        type ??= _newPathType;
        var vs = GetViewport().GetVisibleRect().Size;
        var o = _cam.ProjectRayOrigin(vs * 0.5f); var d = _cam.ProjectRayNormal(vs * 0.5f);
        Vector3 c;
        if (!RayTerrain(o, d, out c)) { if (!RayPlane(o, d, 0f, out c)) return PedFail("look at the terrain"); }
        float H(float gx, float gz) => HeightAt(gx, gz);
        if (type == "CH47") return Ch47CreateAtView(c);   // Ch47Route.cs
        if (type == "NPC") return NpCreateAtView(c);   // NpcPatrols.cs
        if (type == "Ocean")
        {
            if (_oceanViz != null) { SelectPath(_oceanViz); return PedFail("the map already has an ocean path — selected it"); }
            float k = Mathf.Round(_heightSize / 2f) - 50f;
            var opd = new PD { name = "Ocean path", spline = true, width = 6f, nodes = new[] { new VD(-k, 0, k), new VD(k, 0, k), new VD(k, 0, -k), new VD(-k, 0, -k) } };
            var opv = AddBlobPathViz(opd, 1, null, -1);
            _oceanViz = opv; _oceanDirty = true;
            Push(new BlobPathOp(this, opv, 1));
            SelectPath(opv);
            PedMsg("created the ocean path (square loop 50 m inside the map edge)");
            return "ok";
        }
        if (type == "APC")
        {
            var nodes = new[] { (5f, 5f), (-5f, 5f), (-5f, -5f), (5f, -5f) }.Select(q => new VD(c.X + q.Item1, H(c.X + q.Item1, c.Z - q.Item2), -c.Z + q.Item2)).ToArray();
            var apd = new PD { name = $"APC path {_apcVizes.Count}", spline = true, width = 3f, nodes = nodes };
            var interest = new XElement("interestNodes", VdEl(new VD(c.X, H(c.X, c.Z), -c.Z)));
            var apv = AddBlobPathViz(apd, 2, interest, _apcVizes.Count);
            _apcVizes.Add(apv); _apcDirty = true;
            Push(new BlobPathOp(this, apv, 2));
            SelectPath(apv);
            PedMsg($"created '{apd.name}' (4 nodes + 1 interest node)");
            return "ok";
        }
        var pd = PedDefaultPath(type);
        pd.nodes = new[] { new VD(c.X + 25f, H(c.X + 25f, c.Z), -c.Z), new VD(c.X, H(c.X, c.Z), -c.Z), new VD(c.X - 25f, H(c.X - 25f, c.Z), -c.Z) };
        pd.name = PedNextName(type);
        _world.paths.Add(pd);
        var pv = MakePathViz(pd, _world.paths.Count - 1);
        Push(new NewPathOp(this, pv));
        SelectPath(pv);
        PedMsg($"created '{pd.name}' — Ctrl+click the terrain to extend it");
        return "ok";
    }

    string PedNextName(string type)
    {
        if (type == "Trail") type = "Road";   // trails are roads (the game collects every "Road" path)
        var used = new HashSet<string>(_world.paths.Where(p => p.name != null).Select(p => p.name));
        for (int k = 0; ; k++) if (!used.Contains($"{type} {k}")) return $"{type} {k}";
    }

    // Standard new-path defaults (road / river / rail / powerline).
    static PD PedDefaultPath(string type) => type switch
    {
        "River" => new PD { spline = true, start = true, end = true, width = 10f, innerPadding = 1f, outerPadding = 1f, innerFade = 8f, outerFade = 64f, randomScale = 0.75f, meshOffset = -0.5f, terrainOffset = -1.5f, topology = 16384, splat = 64 },
        "Rail" => new PD { spline = true, width = 4f, innerPadding = 1f, outerPadding = 1f, innerFade = 1f, outerFade = 16f, randomScale = 1f, meshOffset = 0f, terrainOffset = -0.125f, topology = 524288, splat = 128 },
        "Powerline" => new PD { spline = false, start = true, end = true, width = 0f },
        "Trail" => new PD { spline = true, start = true, end = true, width = 4f, innerPadding = 0.4f, outerPadding = 1f, innerFade = 1f, outerFade = 8f, randomScale = 0.75f, meshOffset = 0f, terrainOffset = -0.125f, topology = 2048, splat = 1, hierarchy = 2 },   // GenerateRoadLayout trail
        _ => new PD { spline = true, start = true, end = true, width = 10f, innerPadding = 1f, outerPadding = 1f, innerFade = 1f, outerFade = 8f, randomScale = 0.75f, meshOffset = 0f, terrainOffset = -0.125f, topology = 2048, splat = 128 },
    };

    // ---- APC interest nodes ------------------------------------------------------------------------
    List<VD> PedInterest(PathViz pv)
    {
        if (_pedInterestNodes.TryGetValue(pv, out var l)) return l;
        l = pv.InterestNodesRaw != null ? ParseVectorDataListToVD(pv.InterestNodesRaw) : new List<VD>();
        _pedInterestNodes[pv] = l;
        return l;
    }

    void PedWriteInterest(PathViz pv)
    {
        pv.InterestNodesRaw = new XElement("interestNodes", PedInterest(pv).Select(VdEl));
        if (pv.BlobKind is 3 or 4) RebuildPathViz(pv); else _apcDirty = true;   // CH47 drop points / crate landing point: drawn with the route
    }

    sealed class InterestOp : IUndoable
    {
        readonly Main m; readonly PathViz pv; readonly List<VD> before, after;
        public string Label => pv.BlobKind == 3 ? "CH47 drop points" : pv.BlobKind == 4 ? "crate event landing point" : "APC interest nodes";
        public InterestOp(Main m, PathViz pv, List<VD> b, List<VD> a) { this.m = m; this.pv = pv; before = b; after = a; }
        void Apply(List<VD> src) { var l = m.PedInterest(pv); l.Clear(); l.AddRange(src.Select(v => new VD(v.x, v.y, v.z))); m.PedWriteInterest(pv); m._pedInterest = -1; m.PedRefreshInterest(true); }
        public void DoUndo() => Apply(before);
        public void DoRedo() => Apply(after);
    }

    public string PathEdAddInterest()
    {
        var pv = _selPath; if (pv == null || pv.BlobKind is not (2 or 3)) return PedFail("select an APC path first");
        var vs = GetViewport().GetVisibleRect().Size;
        if (!RayTerrain(_cam.ProjectRayOrigin(vs * 0.5f), _cam.ProjectRayNormal(vs * 0.5f), out var c)) return PedFail("look at the terrain");
        var before = PedInterest(pv).Select(v => new VD(v.x, v.y, v.z)).ToList();
        var after = before.Select(v => new VD(v.x, v.y, v.z)).ToList(); after.Add(new VD(c.X, HeightAt(c.X, c.Z), -c.Z));
        var op = new InterestOp(this, pv, before, after); op.DoRedo(); Push(op);
        _pedInterest = after.Count - 1;
        PedMsg(pv.BlobKind == 3 ? $"added drop point {after.Count - 1} at the view centre" : $"added interest node {after.Count - 1} to '{pv.Data.name}' at the view centre");
        return "ok";
    }

    void PedDeleteInterest()
    {
        var pv = _selPath; var l = PedInterest(pv);
        if (_pedInterest < 0 || _pedInterest >= l.Count) return;
        if (pv.BlobKind == 4) { PedMsg("the landing point can't be deleted — drag it, or delete the path to remove the crate event"); return; }
        var before = l.Select(v => new VD(v.x, v.y, v.z)).ToList();
        var after = before.Where((v, i) => i != _pedInterest).ToList();
        var op = new InterestOp(this, pv, before, after); op.DoRedo(); Push(op);
        PedMsg($"deleted an interest node of '{pv.Data.name}' ({after.Count} left)");
    }

    int PedPickInterest(Vector2 mouse)
    {
        if (_selPath == null || _selPath.BlobKind is not (2 or 3 or 4)) return -1;
        var l = PedInterest(_selPath); int best = -1; float bd = 14f;
        for (int i = 0; i < l.Count; i++)
        {
            var g = new Vector3(l[i].x, l[i].y + 1f, -l[i].z);
            if (_cam.IsPositionBehind(g)) continue;
            float dd = _cam.UnprojectPosition(g).DistanceTo(mouse);
            if (dd < bd) { bd = dd; best = i; }
        }
        return best;
    }

    void PedRefreshInterest(bool force)
    {
        var pv = _selPath != null && _selPath.BlobKind is 2 or 3 or 4 ? _selPath : null;
        int n = pv != null ? PedInterest(pv).Count : -1;
        if (!force && pv == _pedIntPath && n == _pedIntN) return;
        _pedIntPath = pv; _pedIntN = n;
        if (pv == null || n <= 0 || _pathsRoot == null || !IsInstanceValid(_pathsRoot)) { if (_pedIntMM != null && IsInstanceValid(_pedIntMM)) _pedIntMM.Visible = false; return; }
        if (_pedIntMM == null || !IsInstanceValid(_pedIntMM) || _pedIntMM.GetParent() != _pathsRoot)
        {
            _pedIntMM = new MultiMeshInstance3D
            {
                Name = "ApcInterest", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { AlbedoColor = Colors.White, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true },
            };
            _pathsRoot.AddChild(_pedIntMM);
        }
        var l = PedInterest(pv);
        var dist = pv.BlobKind == 2 ? ApcInterestDistances(pv) : null;
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, Mesh = new SphereMesh { Radius = 1.6f, Height = 3.2f, RadialSegments = 12, Rings = 6 }, InstanceCount = l.Count };
        for (int i = 0; i < l.Count; i++)
        {
            mm.SetInstanceTransform(i, new GTransform(Basis.Identity, new Vector3(l[i].x, l[i].y + 1f, -l[i].z)));
            mm.SetInstanceColor(i, i == _pedInterest ? new Color(1f, 0.9f, 0.2f) : dist == null ? (pv.BlobKind == 4 ? CevLandColor(pv) : Ch47DropColor(i)) : dist[i] > ApcInterestMaxDist ? new Color(1f, 0.2f, 0.15f) : new Color(0.85f, 0.35f, 1f));   // selected / > 10 m from the route / ok
        }
        _pedIntMM.Multimesh = mm; _pedIntMM.Visible = true;
        if (_pedIntMM.MaterialOverride is StandardMaterial3D sm) sm.VertexColorUseAsAlbedo = true;
    }

    // ---- precise path picking (hook at the top of PickPath) ----------------------------------------
    bool _pedPickOnGround; Vector3 _pedPickAt;   // the last pick: on a road's mesh on the terrain (not on its path line), and where

    // After a click selected a road by its mesh on the ground: the node nearest that spot is selected too, so the path
    // floating above shows which part was clicked.
    void PathSelectNodeAtPick()
    {
        if (!_pedPickOnGround || _selPath?.Data?.nodes == null) return;
        _pedPickOnGround = false;
        int best = -1; float bd = float.MaxValue; var nodes = _selPath.Data.nodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            float dx = nodes[i].x - _pedPickAt.X, dz = -nodes[i].z - _pedPickAt.Z, d = dx * dx + dz * dz;
            if (d < bd) { bd = d; best = i; }
        }
        if (best < 0) return;
        _pedSel.Clear(); _pedSel.Add(best); _selNode = best; _pedInterest = -1;
        PedMsg($"node {best} of {nodes.Length}");
    }

    bool PathEdPick(Vector2 mouse, out PathViz best)
    {
        best = null; _pedPickOnGround = false;
        if (!_pedPrecisePick || _cam == null) return false;
        float bestD = float.MaxValue;
        var vsz = GetViewport().GetVisibleRect().Size;
        foreach (var pv in _pathVizes)
        {
            if (pv.Mesh == null || !IsInstanceValid(pv.Mesh) || !pv.Mesh.IsVisibleInTree() || pv.Data?.nodes == null || pv.Data.nodes.Length < 2) continue;
            float halfW = Mathf.Max(1.5f, pv.Data.width * 0.5f);
            // a road is drawn on the terrain while its path can be above it: both lines are clickable
            bool road = pv.BlobKind == 0 && PathMeshKind(pv.Data) == 1 && PathUsesNodeY(pv.Data) && !IsTrailPath(pv.Data);
            List<Vector3> pf2Line = null;   // built once per path (up to 4000 spline points); pass 1 puts the same list on the ground
            for (int pass = 0; pass < (road ? 2 : 1); pass++)
            {
            var pts = pf2Line ??= PedPickLine(pv);
            if (pass == 1) for (int i = 0; i < pts.Count; i++) pts[i] = new Vector3(pts[i].X, TerrainSurfaceY(pts[i].X, pts[i].Z), pts[i].Z);
            Vector2? prev = null; float prevR = 0f;
            for (int i = 0; i < pts.Count; i++)
            {
                var g = pts[i];
                if (_cam.IsPositionBehind(g)) { prev = null; continue; }
                var s = _cam.UnprojectPosition(g);
                float dist = _cam.GlobalPosition.DistanceTo(g);
                float rpx = halfW / Mathf.Max(0.01f, dist * Mathf.Tan(Mathf.DegToRad(_cam.Fov) * 0.5f)) * vsz.Y * 0.5f;
                float r = Mathf.Max(8f, rpx);
                if (prev.HasValue)
                {
                    var a = prev.Value; var ab = s - a; float l2 = ab.LengthSquared();
                    float t = l2 > 1e-6f ? Mathf.Clamp((mouse - a).Dot(ab) / l2, 0f, 1f) : 0f;
                    float dd = (a + ab * t).DistanceTo(mouse), rr = Mathf.Lerp(prevR, r, t);
                    if (dd <= rr && dd / rr < bestD - (pass == 1 ? 0.05f : 0f)) { bestD = dd / rr; best = pv; _pedPickOnGround = pass == 1; _pedPickAt = pts[i - 1].Lerp(g, t); }
                }
                prev = s; prevR = r;
            }
            }
        }
        return true;
    }

    // Centre line in Godot space for picking (spline-sampled when nodes are sparse).
    List<Vector3> PedPickLine(PathViz pv)
    {
        var pd = pv.Data; var res = new List<Vector3>();
        if (pv.BlobKind == 1) { foreach (var v in OceanLoopPts(pd)) res.Add(new Vector3(v.X, 0.6f, v.Z)); return res; }
        if (pv.BlobKind == 3) return Ch47PickLine(pv);
        if (pv.BlobKind == 4) return CevPickLine(pv);   // CrateEvent.cs
        bool nodeY = pv.BlobKind == 0 && PathUsesNodeY(pd);
        var path = RustPathOf(pd);
        if (path != null && pd.spline && path.Length / pd.nodes.Length > 6f)
        {
            int n = Mathf.Clamp(Mathf.CeilToInt(path.Length / 5f), 2, 4000);
            for (int i = 0; i <= n; i++) { var u = path.At(path.Length * i / n, true); res.Add(new Vector3(u.X, nodeY ? u.Y : TerrainSurfaceY(u.X, -u.Z), -u.Z)); }
            return res;
        }
        foreach (var v in pd.nodes) res.Add(NodeWorldPos(pv, v));
        return res;
    }

    // ---- gizmo ----------------------------------------------------------------------------------------
    Vector3 PedPivot()
    {
        var t = PedTargets(); if (t.Count == 0 || _selPath == null) return Vector3.Zero;
        var s = Vector3.Zero; foreach (int i in t) s += PedNodeG(_selPath, i);
        return s / t.Count;
    }

    float PedGizmoLen(Vector3 pivot)
    {
        float h = GetViewport().GetVisibleRect().Size.Y;
        float d = _cam.GlobalPosition.DistanceTo(pivot);
        return 95f / h * 2f * d * Mathf.Tan(Mathf.DegToRad(_cam.Fov) * 0.5f);
    }

    void PedEnsureGizmo()
    {
        if (_pedGizmo != null && IsInstanceValid(_pedGizmo)) return;
        _pedGizmo = new Node3D { Name = "PathNodeGizmo", Visible = false };
        AddChild(_pedGizmo);
        var shaft = new CylinderMesh { TopRadius = 0.02f, BottomRadius = 0.02f, Height = 0.82f, RadialSegments = 8, Rings = 1 };
        var cone = new CylinderMesh { TopRadius = 0f, BottomRadius = 0.07f, Height = 0.18f, RadialSegments = 12, Rings = 1 };
        var cols = new[] { new Color(0.95f, 0.22f, 0.2f), new Color(0.35f, 0.9f, 0.25f), new Color(0.25f, 0.5f, 1f) };
        var bases = new[] { new Basis(Vector3.Back, -Mathf.Pi / 2f), Basis.Identity, new Basis(Vector3.Right, -Mathf.Pi / 2f) };
        for (int a = 0; a < 3; a++)
        {
            var root = new MeshInstance3D { Mesh = shaft, Transform = new GTransform(bases[a], bases[a] * new Vector3(0, 0.41f, 0)), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = cols[a], NoDepthTest = true, RenderPriority = 100 };
            root.MaterialOverride = mat;
            var tip = new MeshInstance3D { Mesh = cone, Transform = new GTransform(Basis.Identity, new Vector3(0, 0.5f, 0)), MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            root.AddChild(tip);
            _pedGizmo.AddChild(root);
            _pedArrows[a] = root;
        }
    }

    bool PedGizmoShown => _pedGizmo != null && IsInstanceValid(_pedGizmo) && _pedGizmo.Visible;

    int PedPickAxis(Vector2 mouse)
    {
        if (!PedGizmoShown) return -1;
        var p = _pedGizmo.GlobalPosition; float len = PedGizmoLen(p);
        if (_cam.IsPositionBehind(p)) return -1;
        var s0 = _cam.UnprojectPosition(p); int best = -1; float bd = 10f;
        for (int a = 0; a < 3; a++)
        {
            if (!_pedArrows[a].Visible) continue;
            var e = p + PedAxisDir(a) * len;
            if (_cam.IsPositionBehind(e)) continue;
            var s1 = _cam.UnprojectPosition(e); var ab = s1 - s0; float l2 = ab.LengthSquared();
            float t = l2 > 1e-6f ? (mouse - s0).Dot(ab) / l2 : 0f;
            if (t < 0.3f || t > 1.1f) continue;   // the inner part of the arrows belongs to the node handle (free drag)
            float dd = (s0 + ab * Mathf.Min(t, 1f)).DistanceTo(mouse);
            if (dd < bd) { bd = dd; best = a; }
        }
        return best;
    }

    // ---- per-frame tick (hooked from _Process) -------------------------------------------------------
    public void PathEdTick()
    {
        PowerWiresTick();
        PathsMapTick();
        if (_pedMeshDirty && _selPath != null && Time.GetTicksMsec() - _pedRebuiltMs >= 70) { RebuildPathViz(_selPath); _pedRebuiltMs = Time.GetTicksMsec(); _pedMeshDirty = false; }
        if (_selPath != null && !_pathVizes.Contains(_selPath)) DeselectPath();
        PedSyncSel();
        bool live = !_playMode && _selPath != null && _pathsRoot != null && IsInstanceValid(_pathsRoot) && _pathsRoot.IsVisibleInTree();
        // gizmo
        if (live && _pedSel.Count > 0 && _pedInterest < 0)
        {
            PedEnsureGizmo();
            var op = PedPivot();
            var p = GzDisplayPivot(op);
            float len = PedGizmoLen(p);
            _pedGizmo.GlobalTransform = new GTransform(Basis.Identity.Scaled(new Vector3(len, len, len)), p);
            _pedArrows[1].Visible = _selPath.BlobKind != 1;
            _pedGizmo.Visible = true;
        }
        else if (_pedGizmo != null && IsInstanceValid(_pedGizmo)) _pedGizmo.Visible = false;
        PedUpdateSelMarks(live);
        PedUpdateLabels(live);
        PedRefreshInterest(false);
        Ch47Tick();   // Ch47Route.cs
        CargoAdvTick();   // CargoAdvanced.cs
        CevTick();   // CrateEvent.cs
        NpTick();   // NpcPatrols.cs
        if (_pedBox != null && IsInstanceValid(_pedBox) && _pedBox.IsVisibleInTree()) { PedRefreshPanel(false); PathPanel2Refresh(false); }
    }

    PathViz _pedMarkPath; string _pedMarkSig;
    void PedUpdateSelMarks(bool live)
    {
        bool show = live && _pedSel.Count > 1;
        if (!show) { if (_pedSelMM != null && IsInstanceValid(_pedSelMM)) _pedSelMM.Visible = false; _pedMarkSig = null; return; }
        if (_pedSelMM == null || !IsInstanceValid(_pedSelMM) || _pedSelMM.GetParent() != _pathsRoot)
        {
            _pedSelMM = new MultiMeshInstance3D
            {
                Name = "PathNodeMultiSel", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.2f, 0.9f, 1f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true, RenderPriority = 1 },
            };
            _pathsRoot.AddChild(_pedSelMM);
        }
        string sig = $"{_selPath.GetHashCode()}:{_pedSel.Count}:{(_pedDrag ? Time.GetTicksMsec() / 50 : 0)}:{string.Join(",", _pedSel.Take(8))}:{_handleSize}";
        if (sig == _pedMarkSig && _pedMarkPath == _selPath) { _pedSelMM.Visible = true; return; }
        _pedMarkSig = sig; _pedMarkPath = _selPath;
        float s = _handleSize * 1.15f;
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = new BoxMesh { Size = new Vector3(s, s, s) }, InstanceCount = _pedSel.Count };
        for (int k = 0; k < _pedSel.Count; k++) mm.SetInstanceTransform(k, new GTransform(Basis.Identity, PedNodeG(_selPath, _pedSel[k])));
        _pedSelMM.Multimesh = mm; _pedSelMM.Visible = true;
    }

    void PedUpdateLabels(bool live)
    {
        bool show = live && _pedShowNumbers;
        int n = show ? _selPath.Data.nodes.Length : -1;
        if (show && _pedLabelPath == _selPath && _pedLabelN == n && _pedLabelRoot != null && IsInstanceValid(_pedLabelRoot))
        {
            PedMoveLabels();   // BlobPathDrawing.cs: every label follows its node (drag, undo/redo, co-op), also on long paths
            _pedLabelRoot.Visible = true;
            return;
        }
        if (_pedLabelRoot != null && IsInstanceValid(_pedLabelRoot)) _pedLabelRoot.QueueFree();
        _pedLabelRoot = null; _pedLabels.Clear(); _pedLabelIdx.Clear(); _pedLabelPath = show ? _selPath : null; _pedLabelN = n;
        if (!show || _nodeWorld.Count != n) { _pedLabelN = -1; return; }
        _pedLabelRoot = new Node3D { Name = "PathNodeNumbers" };
        _pathsRoot.AddChild(_pedLabelRoot);
        _pedLabelStep = System.Math.Max(1, Mathf.CeilToInt(n / 400f));
        for (int i = 0; i < n; i++)
        {
            if (_pedLabelStep > 1 && i % _pedLabelStep != 0 && i != n - 1) continue;
            // Sized in the world (not the screen), so far numbers get small, and faded out from 120 m to 240 m: on a long
            // path the fixed-size numbers all ran together into a green blob over the whole view.
            var lb = new Label3D { Text = i.ToString(), Position = _nodeWorld[i] + new Vector3(0, _handleSize * 0.9f + 0.6f, 0), FontSize = 32, PixelSize = Mathf.Clamp(_handleSize * 0.022f, 0.025f, 0.05f), FixedSize = false, NoDepthTest = false, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = new Color(0.55f, 1f, 0.55f, 0.9f), OutlineSize = 8, OutlineModulate = new Color(0, 0, 0, 0.8f),
                VisibilityRangeEnd = 120f, VisibilityRangeEndMargin = 120f, VisibilityRangeFadeMode = GeometryInstance3D.VisibilityRangeFadeModeEnum.Self };   // gen58: hidden behind terrain / prefabs (they showed through everything)
            _pedLabelRoot.AddChild(lb);
            _pedLabels.Add(lb); _pedLabelIdx.Add(i);
        }
    }

    // ---- property edits (one undo step each) -------------------------------------------------------
    sealed class PathPropsOp : IUndoable
    {
        readonly Main m; readonly PathViz pv; readonly PD before, after; readonly string label;
        public string Label => label;
        public PathPropsOp(Main m, PathViz pv, PD b, PD a, string label) { this.m = m; this.pv = pv; before = b; after = a; this.label = label; }
        void Apply(PD s) { PedCopyProps(s, pv.Data); m.RebuildPathViz(pv); m.UpdatePathStatus(); m.RefreshPathTools2(); m.PedRefreshPanel(true); }
        public void DoUndo() => Apply(before);
        public void DoRedo() => Apply(after);
    }

    static PD PedProps(PD p) { var c = new PD(); PedCopyProps(p, c); return c; }
    static void PedCopyProps(PD s, PD d)
    {
        d.spline = s.spline; d.start = s.start; d.end = s.end; d.width = s.width; d.innerPadding = s.innerPadding; d.outerPadding = s.outerPadding;
        d.innerFade = s.innerFade; d.outerFade = s.outerFade; d.randomScale = s.randomScale; d.meshOffset = s.meshOffset; d.terrainOffset = s.terrainOffset;
        d.splat = s.splat; d.topology = s.topology; d.hierarchy = s.hierarchy;
    }

    PathPropsOp _pedLastOp; ulong _pedLastOpMs; string _pedLastOpLabel;
    void PedEdit(string label, System.Action<PD> change)
    {
        var pv = _selPath; if (pv == null || pv.BlobKind != 0 || _pedSync) return;
        var before = PedProps(pv.Data); var after = PedProps(pv.Data); change(after);
        var a2 = PedProps(after); var b2 = before;
        ulong now = Time.GetTicksMsec();
        // consecutive spin ticks on the same field within 0.8 s = one undo step
        if (_pedLastOp != null && _pedLastOpLabel == label && now - _pedLastOpMs < 800 && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] == _pedLastOp)
        {
            _undoStack.RemoveAt(_undoTop - 1); _undoTop--;
            b2 = _pedLastBefore;
        }
        var op = new PathPropsOp(this, pv, b2, a2, label);
        op.DoRedo(); Push(op);
        _pedLastOp = op; _pedLastOpMs = now; _pedLastOpLabel = label; _pedLastBefore = b2;
    }
    PD _pedLastBefore;

    PathViz _pedPanelPath; string _pedPanelSig;
    void PedRefreshPanel(bool force)
    {
        if (_pedBox == null || !IsInstanceValid(_pedBox)) return;
        var pv = _selPath; var pd = pv?.Data;
        string sig = pd == null ? "-" : $"{pv.GetHashCode()}|{pd.spline}|{pd.start}|{pd.end}|{pd.randomScale}|{pd.meshOffset}|{pd.hierarchy}|{pd.splat}|{pd.topology}|{pd.nodes?.Length}|{_pedSel.Count}|{_pedInterest}|{(pv.BlobKind == 2 ? PedInterest(pv).Count : 0)}";
        if (!force && sig == _pedPanelSig) return;
        _pedPanelSig = sig; _pedPanelPath = pv;
        bool normal = pd != null && pv.BlobKind == 0;
        string type = PathTypeOf(pv);
        _pedSync = true;
        _pedSpline.ButtonPressed = pd?.spline ?? false; _pedStart.ButtonPressed = pd?.start ?? false; _pedEnd.ButtonPressed = pd?.end ?? false;
        _pedSiding.ButtonPressed = normal && pd.hierarchy == 2;
        foreach (var c in new BaseButton[] { _pedSpline, _pedStart, _pedEnd }) c.Disabled = !normal;
        _pedSiding.Disabled = !(normal && type == "Rail");
        _pedRand.Value = pd?.randomScale ?? 0; _pedMeshOff.Value = pd?.meshOffset ?? 0; _pedHier.Value = pd?.hierarchy ?? 0;
        _pedRand.Editable = _pedMeshOff.Editable = _pedHier.Editable = normal;
        int sp = pd?.splat ?? 0;
        _pedSplatOpt.Selected = sp == 0 ? 0 : System.Math.Clamp(System.Numerics.BitOperations.TrailingZeroCount(sp) + 1, 0, 8);
        int ti = pd == null ? 0 : System.Array.FindIndex(PedTopoPresets, t => t.bits == pd.topology); if (ti < 0) ti = 0;
        _pedTopoOpt.Selected = ti;
        _pedSplatOpt.Disabled = _pedTopoOpt.Disabled = !normal || type == "Powerline";
        _pedIntAdd.Disabled = pv == null || pv.BlobKind != 2;
        _pedIntDel.Disabled = pv == null || pv.BlobKind != 2 || _pedInterest < 0;
        _pedSync = false;
        if (pd == null) _pedInfo.Text = $"no path selected — Path Type '{_newPathType}'";
        else
        {
            string extra = pv.BlobKind == 2 ? $", {PedInterest(pv).Count} interest node(s){(_pedInterest >= 0 ? $" (#{_pedInterest} selected)" : "")}" : pv.BlobKind == 1 ? " (closed loop)" : "";
            _pedInfo.Text = $"{type} '{pd.name}': {pd.nodes.Length} nodes, {_pedSel.Count} selected{extra}";
            if (_pathTypeOpt != null && System.Array.IndexOf(NewPathTypes, pv.BlobKind == 0 && IsTrailPath(pd) ? "Trail" : type) is int ix && ix >= 0 && ix != _newPathTypeIx) SetPathType(ix);
        }
        PathSettingsRefresh();   // PathSettings.cs
    }

}
