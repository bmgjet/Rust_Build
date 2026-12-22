using Godot;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Path Tools ▸ "Edit Path / Apply to Terrain" for the selected path:
//   • property editors (width, inner/outer padding, inner/outer fade, terrain offset) — one undo step per edit
//     (consecutive spin ticks on the same field within 0.8 s coalesce into that step);
//   • node ops: insert after selected (midpoint to the next; past the last node it extends by half the last
//     segment), delete selected, split at selected (both halves keep the split node), reverse — all undoable;
//   • Apply to Terrain: Rust PathList.AdjustTerrainHeight / AdjustTerrainTexture / AdjustTerrainTopology
//     footprint semantics (decompiled PathList.cs), committed as ONE CompositeOp (sculpt + paint + topology).
// The footprint follows the path's cubic-hermite spline (PathMesh.cs SplinePolyline, 2 m steps) like Rust;
// RandomScale width noise is ignored.
// Defaults when PathData leaves a field 0 (editor-drawn paths): Road/River/Rail splat = Gravel (128, what
// GenerateRoad/River/RailLayout use), topology = Road 2048 / River 16384 / Rail 524288; padding+fade all 0 →
// the generator constants (Road 1/1/1/8, River 1/1/16/64, Rail 1/1/1/32). Powerlines have no footprint.
public partial class Main
{
    static readonly string[] PathPropNames = { "Width", "Inner Pad", "Outer Pad", "Inner Fade", "Outer Fade", "Terrain Off" };
    static readonly double[] PathPropMin = { 0, 0, 0, 0, 0, -50 }, PathPropMax = { 200, 100, 100, 200, 200, 50 }, PathPropStep = { 0.5, 0.25, 0.25, 0.5, 0.5, 0.05 };
    VBoxContainer _pathTerrainEditBox; SpinBox[] _pathTerrainEditProps; SpinBox _pathTerrainEditNodeSpin; Label _pathTerrainEditInfo, _pathTerrainEditMsg;
    CheckBox _pathTerrainEditH, _pathTerrainEditS, _pathTerrainEditT, _pathTerrainEditNodeY;
    readonly List<BaseButton> _pathTerrainEditNeedPath = new(), _pathTerrainEditNeedNormal = new();
    bool _pathTerrainEditSync; PathViz _pathTerrainEditLastPath; int _pathTerrainEditLastSel = -2, _pathTerrainEditLastN = -1;
    PathPropOp _pathTerrainEditLastProp; ulong _pathTerrainEditLastPropMs;
    MeshInstance3D _pathTerrainEditNodeMark;

    static float GetPathProp(PD pd, int f) => f switch { 0 => pd.width, 1 => pd.innerPadding, 2 => pd.outerPadding, 3 => pd.innerFade, 4 => pd.outerFade, _ => pd.terrainOffset };
    static void SetPathPropRaw(PD pd, int f, float v)
    {
        switch (f) { case 0: pd.width = v; break; case 1: pd.innerPadding = v; break; case 2: pd.outerPadding = v; break; case 3: pd.innerFade = v; break; case 4: pd.outerFade = v; break; default: pd.terrainOffset = v; break; }
    }
    static VD[] CloneNodes(VD[] src) { var r = new VD[src.Length]; for (int i = 0; i < src.Length; i++) r[i] = new VD(src[i].x, src[i].y, src[i].z); return r; }
    static PD ClonePathProps(PD p) => new PD
    {
        name = p.name, spline = p.spline, start = p.start, end = p.end, width = p.width, innerPadding = p.innerPadding, outerPadding = p.outerPadding,
        innerFade = p.innerFade, outerFade = p.outerFade, randomScale = p.randomScale, meshOffset = p.meshOffset, terrainOffset = p.terrainOffset, splat = p.splat, topology = p.topology,
    };
    // Unity's Mathf.InverseLerp, but a degenerate span (zero padding/fade) becomes a hard step instead of NaN.
    static float PtInvLerp(float a, float b, float v) => System.Math.Abs(b - a) < 1e-6f ? (v <= b ? 1f : 0f) : Mathf.Clamp((v - a) / (b - a), 0f, 1f);

    void PathTerrainEditPoll()
    {
        if (_pathTerrainEditBox == null || !IsInstanceValid(_pathTerrainEditBox)) return;
        if (_selPath != null && !_pathVizes.Contains(_selPath)) DeselectPath();   // removed by undo/co-op under us
        int n = _selPath?.Data?.nodes?.Length ?? -1;
        bool stale = _selPath != _pathTerrainEditLastPath || _selNode != _pathTerrainEditLastSel || n != _pathTerrainEditLastN;
        if (!stale && _selPath != null && _selPath.BlobKind == 0)
            for (int f = 0; f < _pathTerrainEditProps.Length && !stale; f++) stale = System.Math.Abs(_pathTerrainEditProps[f].Value - GetPathProp(_selPath.Data, f)) > 1e-4;
        if (stale) RefreshPathTools2();
        UpdatePt2NodeMark();
    }

    void RefreshPathTools2()
    {
        if (_pathTerrainEditBox == null) return;
        var pv = _selPath; bool has = pv?.Data?.nodes != null, normal = has && pv.BlobKind == 0;
        int n = has ? pv.Data.nodes.Length : -1;
        _pathTerrainEditSync = true;
        for (int f = 0; f < _pathTerrainEditProps.Length; f++) { _pathTerrainEditProps[f].Editable = normal; _pathTerrainEditProps[f].Value = normal ? GetPathProp(pv.Data, f) : 0; }
        _pathTerrainEditNodeSpin.MaxValue = has ? n - 1 : -1; _pathTerrainEditNodeSpin.Value = has ? _selNode : -1; _pathTerrainEditNodeSpin.Editable = has;
        foreach (var b in _pathTerrainEditNeedPath) b.Disabled = !has;
        foreach (var b in _pathTerrainEditNeedNormal) b.Disabled = !normal;
        _pathTerrainEditSync = false;
        if (!has) _pathTerrainEditInfo.Text = "select a path to edit it";
        else if (!normal) _pathTerrainEditInfo.Text = $"'{pv.Data.name}' (entity-blob path): {n} nodes, node {_selNode} — node ops only";
        else
        {
            var (_, _, _, _, _, _, sp, tp, _) = PathApplyParams(pv.Data);
            string sn = sp == 0 ? "none" : SplatLayerNames[System.Math.Clamp(System.Numerics.BitOperations.TrailingZeroCount(sp), 0, 7)];
            _pathTerrainEditInfo.Text = $"'{pv.Data.name}': {n} nodes, node {_selNode}  splat={sn}{(pv.Data.splat == 0 && sp != 0 ? "*" : "")} topo={TopoBitNames(tp)}{(pv.Data.topology == 0 && tp != 0 ? "*" : "")}  (* = default)";
        }
        _pathTerrainEditLastPath = pv; _pathTerrainEditLastSel = _selNode; _pathTerrainEditLastN = n;
        UpdatePt2NodeMark();
        PathSettingsRefresh();   // PathSettings.cs
    }

    static string TopoBitNames(int bits)
    {
        if (bits == 0) return "none";
        var names = new List<string>();
        foreach (var (b, nm) in new[] { (2048, "Road"), (4096, "Roadside"), (16384, "River"), (32768, "Riverside"), (524288, "Rail"), (1048576, "Railside"), (65536, "Lake"), (128, "Ocean") })
            if ((bits & b) != 0) { names.Add(nm); bits &= ~b; }
        if (bits != 0) names.Add($"0x{bits:X}");
        return string.Join("+", names);
    }

    // red marker on the selected node (the stock handles don't show which one is selected)
    void UpdatePt2NodeMark()
    {
        bool show = _selPath != null && _selNode >= 0 && _selNode < _nodeWorld.Count && _pathsRoot != null && IsInstanceValid(_pathsRoot);
        if (!show) { if (_pathTerrainEditNodeMark != null && IsInstanceValid(_pathTerrainEditNodeMark)) _pathTerrainEditNodeMark.Visible = false; return; }
        if (_pathTerrainEditNodeMark == null || !IsInstanceValid(_pathTerrainEditNodeMark) || _pathTerrainEditNodeMark.GetParent() != _pathsRoot)
        {
            _pathTerrainEditNodeMark = new MeshInstance3D
            {
                Name = "PathNodeSel", Mesh = new BoxMesh(), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(1f, 0.25f, 0.2f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true, RenderPriority = 1 },
            };
            _pathsRoot.AddChild(_pathTerrainEditNodeMark);
        }
        float s = _handleSize * 1.3f;
        ((BoxMesh)_pathTerrainEditNodeMark.Mesh).Size = new Vector3(s, s, s);
        _pathTerrainEditNodeMark.Position = _nodeWorld[_selNode];
        _pathTerrainEditNodeMark.Visible = true;
    }

    // ---- property edits ----------------------------------------------------------------------
    void SetPathProp(PathViz pv, int f, float v)
    {
        if (pv == null || pv.BlobKind != 0) return;
        float old = GetPathProp(pv.Data, f);
        if (System.Math.Abs(old - v) < 1e-6f) return;
        ulong now = Time.GetTicksMsec();
        var last = _pathTerrainEditLastProp;
        if (last != null && last.pv == pv && last.field == f && now - _pathTerrainEditLastPropMs < 800 && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] == last)
        { last.after = v; last.DoRedo(); ZipMarkDirty(); CoopMarkDirty(); }   // spin-drag on one field = one undo step
        else { var op = new PathPropOp(this, pv, f, old, v); op.DoRedo(); Push(op); _pathTerrainEditLastProp = op; }
        _pathTerrainEditLastPropMs = now;
    }

    sealed class PathPropOp : IUndoable
    {
        readonly Main m; public readonly PathViz pv; public readonly int field; readonly float before; public float after;
        public string Label => "path " + PathPropNames[field].ToLowerInvariant();
        public PathPropOp(Main m, PathViz pv, int field, float b, float a) { this.m = m; this.pv = pv; this.field = field; before = b; after = a; }
        void Apply(float v) { SetPathPropRaw(pv.Data, field, v); m.RebuildPathViz(pv); m.UpdatePathStatus(); m.RefreshPathTools2(); }
        public void DoUndo() => Apply(before);
        public void DoRedo() => Apply(after);
    }

    // ---- node ops ------------------------------------------------------------------------------
    // Whole-array snapshot op: nodes are always deep-copied on apply because PathNodeOp/drags mutate the
    // live VectorData objects in place (sharing the snapshot would corrupt later redo).
    sealed class PathNodesOp : IUndoable
    {
        readonly Main m; readonly PathViz pv; readonly string label; readonly VD[] before, after; readonly bool bs, be, as_, ae; readonly int selB, selA;
        public string Label => label;
        public PathNodesOp(Main m, PathViz pv, string label, VD[] before, VD[] after, bool bs, bool be, bool as_, bool ae, int selB, int selA)
        { this.m = m; this.pv = pv; this.label = label; this.before = CloneNodes(before); this.after = CloneNodes(after); this.bs = bs; this.be = be; this.as_ = as_; this.ae = ae; this.selB = selB; this.selA = selA; }
        void Apply(VD[] src, bool s, bool e, int sel)
        {
            pv.Data.nodes = CloneNodes(src); pv.Data.start = s; pv.Data.end = e;
            m.RebuildPathViz(pv);
            if (pv.BlobKind == 1) m._oceanDirty = true; else if (pv.BlobKind == 2) m._apcDirty = true;
            m.PathTerrainEditReselect(pv, sel);
        }
        public void DoUndo() => Apply(before, bs, be, selB);
        public void DoRedo() => Apply(after, as_, ae, selA);
    }

    // A path added by Split (or the verifier). The caller has already inserted it; undo detaches the mesh
    // (kept alive for redo, like DeletePathOp) and removes it from world.paths + picking.
    sealed class PathAddOp : IUndoable
    {
        readonly Main m; readonly PathViz pv; readonly int index; readonly string label;
        public string Label => label;
        public PathAddOp(Main m, PathViz pv, int index, string label) { this.m = m; this.pv = pv; this.index = index; this.label = label; }
        public void DoUndo()
        {
            if (m._selPath == pv) m.DeselectPath();
            m._world.paths.Remove(pv.Data); m._pathVizes.Remove(pv);
            if (pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh);
        }
        public void DoRedo()
        {
            if (!m._world.paths.Contains(pv.Data)) m._world.paths.Insert(System.Math.Min(index, m._world.paths.Count), pv.Data);
            if (!m._pathVizes.Contains(pv)) m._pathVizes.Add(pv);
            if (!pv.Mesh.IsInsideTree()) m._pathsRoot.AddChild(pv.Mesh);
            pv.Mesh.Visible = true;
        }
    }

    // Runs a refresh after the wrapped op in BOTH directions (CompositeOp alone can't: undo runs children reversed).
    sealed class AfterOp : IUndoable
    {
        readonly IUndoable inner; readonly System.Action after;
        public string Label => inner.Label;
        public AfterOp(IUndoable inner, System.Action after) { this.inner = inner; this.after = after; }
        public void DoUndo() { inner.DoUndo(); after(); }
        public void DoRedo() { inner.DoRedo(); after(); }
    }

    // After a node-array swap: rebuild handles if this path is selected and restore the node selection.
    void PathTerrainEditReselect(PathViz pv, int sel)
    {
        if (_selPath == pv) { SelectPath(pv); _selNode = System.Math.Clamp(sel, -1, pv.Data.nodes.Length - 1); }
        RefreshPathTools2();
    }

    PathViz MakePathViz(PD pd, int index)
    {
        EnsureRoadMaterial();
        var am = BuildPathMesh(pd, out var bounds, out var mat);
        mat ??= RibbonMaterial(pd);
        var mi = new MeshInstance3D { Name = $"Path_{pd.name}_{_pathCount}", Mesh = am, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _pathsRoot.AddChild(mi);
        var pv = new PathViz { Data = pd, Mesh = mi, Index = index, Bounds = bounds };
        _pathVizes.Add(pv); _pathCount++;
        return pv;
    }

    bool PathNodeOpGuard(string what, out PathViz pv, out int s)
    {
        pv = _selPath; s = _selNode;
        if (pv?.Data?.nodes == null) { PathMsg($"[pathtools] {what}: no path selected"); return false; }
        if (s < 0 || s >= pv.Data.nodes.Length) { PathMsg($"[pathtools] {what}: select a node first (click a yellow handle or set Node)"); return false; }
        return true;
    }
    void PathMsg(string s) { GD.Print(s); if (_pathTerrainEditMsg != null && IsInstanceValid(_pathTerrainEditMsg)) _pathTerrainEditMsg.Text = s.Replace("[pathtools] ", ""); }

    void PushPathNodes(PathViz pv, string label, VD[] after, bool aStart, bool aEnd, int selAfter)
    {
        var pd = pv.Data;
        var op = new PathNodesOp(this, pv, label, pd.nodes, after, pd.start, pd.end, aStart, aEnd, _selNode, selAfter);
        op.DoRedo(); Push(op);
    }

    public bool PathInsertNode()
    {
        if (!PathNodeOpGuard("insert", out var pv, out int s)) return false;
        var nodes = pv.Data.nodes; int n = nodes.Length;
        var a = nodes[s];
        VD nn = s < n - 1 ? new VD((a.x + nodes[s + 1].x) * 0.5f, (a.y + nodes[s + 1].y) * 0.5f, (a.z + nodes[s + 1].z) * 0.5f)
                          : new VD(a.x + (a.x - nodes[s - 1].x) * 0.5f, a.y, a.z + (a.z - nodes[s - 1].z) * 0.5f);   // past the end: extend by half the last segment
        var list = new List<VD>(CloneNodes(nodes)); list.Insert(s + 1, nn);
        PushPathNodes(pv, "insert path node", list.ToArray(), pv.Data.start, pv.Data.end, s + 1);
        PathMsg($"[pathtools] inserted node {s + 1} in '{pv.Data.name}' (nodes={n + 1})");
        return true;
    }

    public bool PathDeleteNode()
    {
        if (!PathNodeOpGuard("delete node", out var pv, out int s)) return false;
        int n = pv.Data.nodes.Length;
        if (n <= 2) { PathMsg("[pathtools] delete node: a path needs at least 2 nodes (delete the path instead)"); return false; }
        var list = new List<VD>(CloneNodes(pv.Data.nodes)); list.RemoveAt(s);
        PushPathNodes(pv, "delete path node", list.ToArray(), pv.Data.start, pv.Data.end, System.Math.Min(s, n - 2));
        PathMsg($"[pathtools] deleted node {s} of '{pv.Data.name}' (nodes={n - 1})");
        return true;
    }

    public bool PathReverse()
    {
        var pv = _selPath;
        if (pv?.Data?.nodes == null) { PathMsg("[pathtools] reverse: no path selected"); return false; }
        var arr = CloneNodes(pv.Data.nodes); System.Array.Reverse(arr);
        int n = arr.Length;
        PushPathNodes(pv, "reverse path", arr, pv.Data.end, pv.Data.start, _selNode >= 0 ? n - 1 - _selNode : -1);   // start/end connection flags follow the ends
        PathMsg($"[pathtools] reversed '{pv.Data.name}'");
        return true;
    }

    // Split at the selected interior node: the original keeps [0..s], a new path (same properties) gets [s..n-1].
    public bool PathSplitAtNode()
    {
        if (!PathNodeOpGuard("split", out var pv, out int s)) return false;
        if (pv.BlobKind != 0) { PathMsg("[pathtools] split: ocean/APC blob paths can't be split"); return false; }
        var pd = pv.Data; int n = pd.nodes.Length;
        if (s <= 0 || s >= n - 1) { PathMsg("[pathtools] split: select an interior node (not the first/last)"); return false; }
        var head = CloneNodes(pd.nodes[..(s + 1)]); var tail = CloneNodes(pd.nodes[s..]);
        var npd = ClonePathProps(pd);
        npd.name = SplitPathName(pd.name); npd.nodes = tail; npd.start = false; npd.end = pd.end;
        var nodesOp = new PathNodesOp(this, pv, "split path", pd.nodes, head, pd.start, pd.end, pd.start, false, s, s);
        nodesOp.DoRedo();
        int ix = _world.paths.IndexOf(pd) + 1; if (ix <= 0) ix = _world.paths.Count;
        _world.paths.Insert(ix, npd);
        var npv = MakePathViz(npd, ix);
        Push(new CompositeOp("split path", new List<IUndoable> { nodesOp, new PathAddOp(this, npv, ix, "split path (new half)") }));
        PathMsg($"[pathtools] split '{pd.name}' at node {s}: {s + 1} + {n - s} nodes → new '{npd.name}'");
        return true;
    }

    // "Road 3" → next free "Road N" (Rust names paths <Type> <index>; prefixes drive mesh/material choice)
    string SplitPathName(string name)
    {
        string pre = name ?? "Path";
        int sp = pre.LastIndexOf(' ');
        if (sp > 0 && int.TryParse(pre[(sp + 1)..], out _)) pre = pre[..sp];
        var used = new HashSet<string>(); foreach (var p in _world.paths) if (p.name != null) used.Add(p.name);
        for (int k = 0; ; k++) if (!used.Contains($"{pre} {k}")) return $"{pre} {k}";
    }

    // ---- Apply to Terrain ----------------------------------------------------------------------
    (float w, float ip, float op, float ifd, float ofd, float toff, int splat, int topo, bool defPad) PathApplyParams(PD pd)
    {
        string n = pd.name ?? "";
        int kind = n.StartsWith("Road", System.StringComparison.OrdinalIgnoreCase) ? 1 : n.StartsWith("River", System.StringComparison.OrdinalIgnoreCase) ? 2
                 : n.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase) ? 3 : 0;
        float w = pd.width > 0.01f ? pd.width : kind == 1 ? 10f : kind == 2 ? 8f : kind == 3 ? 4f : 0f;
        float ip = pd.innerPadding, op = pd.outerPadding, ifd = pd.innerFade, ofd = pd.outerFade;
        bool defPad = ip == 0f && op == 0f && ifd == 0f && ofd == 0f;
        if (defPad) { ip = 1f; op = 1f; ifd = kind == 2 ? 16f : 1f; ofd = kind == 2 ? 64f : kind == 3 ? 32f : 8f; }
        int splat = pd.splat != 0 ? pd.splat : kind != 0 ? 128 : 0;
        int topo = pd.topology != 0 ? pd.topology : kind == 1 ? 2048 : kind == 2 ? 16384 : kind == 3 ? 524288 : 0;
        return (w, ip, op, ifd, ofd, pd.terrainOffset, splat, topo, defPad);
    }

    // Nearest-point query of a polyline on a square grid (cell (i=row from Godot Z, j=col from X) at origin+j*mps):
    // calls fn once per cell within maxR with (cellIdx, dist, path Y at the closest point, end-taper opacity).
    // Taper = Rust's InverseLerp(0, halfWidth, min(dist to start, dist to end)) for non-circular paths.
    static void PathFootprint(Vector2[] P, float[] Y, float halfW, float maxR, float mps, int res, float origin, System.Action<int, float, float, float> fn)
    {
        if (P.Length < 2 || res < 2 || mps <= 0f) return;
        bool circular = (P[0] - P[^1]).Length() < 0.1f;
        var best = new Dictionary<int, (float d2, float y, Vector2 q)>();
        float r2 = maxR * maxR;
        for (int s = 0; s < P.Length - 1; s++)
        {
            Vector2 a = P[s], b = P[s + 1], ab = b - a; float l2 = ab.LengthSquared();
            int j0 = System.Math.Max(0, (int)System.Math.Ceiling((System.Math.Min(a.X, b.X) - maxR - origin) / mps));
            int j1 = System.Math.Min(res - 1, (int)System.Math.Floor((System.Math.Max(a.X, b.X) + maxR - origin) / mps));
            int i0 = System.Math.Max(0, (int)System.Math.Ceiling((System.Math.Min(a.Y, b.Y) - maxR - origin) / mps));
            int i1 = System.Math.Min(res - 1, (int)System.Math.Floor((System.Math.Max(a.Y, b.Y) + maxR - origin) / mps));
            for (int i = i0; i <= i1; i++)
                for (int j = j0; j <= j1; j++)
                {
                    var c = new Vector2(origin + j * mps, origin + i * mps);
                    float t = l2 > 1e-8f ? Mathf.Clamp((c - a).Dot(ab) / l2, 0f, 1f) : 0f;
                    var q = a + ab * t; float d2 = (c - q).LengthSquared();
                    if (d2 > r2) continue;
                    int idx = i * res + j;
                    if (best.TryGetValue(idx, out var bv) && bv.d2 <= d2) continue;
                    best[idx] = (d2, Mathf.Lerp(Y[s], Y[s + 1], t), q);
                }
        }
        foreach (var kv in best)
        {
            var (d2, y, q) = kv.Value;
            float opa = circular ? 1f : PtInvLerp(0f, halfW, System.Math.Min((q - P[0]).Length(), (q - P[^1]).Length()));
            fn(kv.Key, Mathf.Sqrt(d2), y, opa);
        }
    }

    // Flatten (AdjustTerrainHeight) + paint splat (AdjustTerrainTexture) + OR topology (AdjustTerrainTopology)
    // along the path. The three existing commit paths (CommitSculpt → SculptOp incl. prefab auto-adjust,
    // CommitSplatPaint → PaintOp + albedo rebake, CommitTopoPaint → TopoPaintOp) push their ops, which are then
    // folded into ONE CompositeOp wrapped with a refresh (ribbons/handles/layer view) that runs on undo + redo.
    public string ApplySelectedPathToTerrain() => ApplyPathToTerrain(_selPath, true, true, true, true);   // eval/TCP entry point
    string ApplyPathToTerrain(PathViz pv, bool doH, bool doS, bool doT, bool useNodeY)
    {
        string Fail(string s) { PathMsg("[pathtools] apply: " + s); return "apply: " + s; }
        if (pv?.Data?.nodes == null || pv.Data.nodes.Length < 2) return Fail("select a path with ≥2 nodes");
        if (pv.BlobKind != 0) return Fail("ocean/APC paths have no terrain footprint");
        if (_heightRaw == null) return Fail("no terrain");
        // flush leftover brush-stroke data first (a held stroke can't coexist with a button click, so it is stale;
        // committing keeps its undo instead of letting our footprint overwrite the originals it recorded)
        if (_sculptTouched != null) CommitSculpt();
        if (_paintTouched != null && _paintTouchedType != 3) CommitPaint();
        if (_topoTouched != null) CommitTopoPaint();
        _paintTouched = null;
        var pd = pv.Data;
        var (w, ip, op, ifd, ofd, toff, splat, topo, defPad) = PathApplyParams(pd);
        if (w <= 0.01f) return Fail($"'{pd.name}' has no width (powerlines have no footprint)");
        float r = w * 0.5f;
        SplinePolyline(pd, 2f, out var P, out var Y);   // PathMesh.cs: same cubic-hermite curve the game/mesh uses
        if (!useNodeY) for (int i = 0; i < P.Length; i++) Y[i] = HeightAt(P[i].X, P[i].Y);
        int hres = _heightRes, sc = Step * Chunk;
        float mpsH = _heightSize / (float)(hres - 1), half = _heightSize * 0.5f;
        int hMinI = int.MaxValue, hMaxI = int.MinValue, hMinJ = int.MaxValue, hMaxJ = int.MinValue;
        void Grow(int i, int j) { if (i < hMinI) hMinI = i; if (i > hMaxI) hMaxI = i; if (j < hMinJ) hMinJ = j; if (j > hMaxJ) hMaxJ = j; }
        int hN = 0, sN = 0, tN = 0;
        if (doH)
        {
            _sculptTouched = new();
            PathFootprint(P, Y, r, r + op + ofd, mpsH, hres, -half, (idx, d, y, opa) =>
            {
                float wgt = PtInvLerp(r + op + ofd, r + op, d) * opa;
                if (wgt <= 0f) return;
                float t = PtInvLerp(r - ip, r - ip - ifd, d);
                float tgt = y + toff * (t * t * (3f - 2f * t));   // Mathf.SmoothStep(0, offset, t): sink the centre by terrainOffset
                float cur = YOff + _heightRaw[idx] / 32766f * MaxH;
                float nh = System.Math.Clamp(cur + (tgt - cur) * wgt, YOff, YOff + MaxH);
                short ns = (short)System.Math.Clamp((nh - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
                if (ns == _heightRaw[idx]) return;
                if (!_sculptTouched.ContainsKey(idx)) _sculptTouched[idx] = _heightRaw[idx];
                _heightRaw[idx] = ns; hN++;
                Grow(idx / hres, idx % hres);
            });
        }
        if (doS && splat != 0 && _splat != null && _splatRes >= 2)
        {
            int sr = _splatRes, plane = sr * sr, ch = System.Math.Clamp(System.Numerics.BitOperations.TrailingZeroCount(splat), 0, 7);   // multi-bit mask → lowest layer
            float mpsS = _splatSize / (float)sr;
            _paintTouched = new();
            PathFootprint(P, Y, r, r + op, mpsS, sr, -_splatSize * 0.5f, (idx, d, y, opa) =>
            {
                float v = PtInvLerp(r + op, r - ip, d) * opa;
                float old = _splat[ch * plane + idx] / 255f;
                if (v <= old + 1e-3f) return;   // never thin a heavier existing weight at the fade edge
                float sum = 0f; for (int j = 0; j < 8; j++) sum += _splat[j * plane + idx] / 255f;
                float other = sum - old, dlt = v - old;
                for (int j = 0; j < 8; j++)
                {
                    int abs = j * plane + idx;
                    float wj = _splat[abs] / 255f;
                    float nw = j == ch ? v : (other > 1e-5f ? System.Math.Max(0f, wj - dlt * (wj / other)) : wj);   // weight-preserving, like PaintSplatAt
                    byte nb = (byte)System.Math.Clamp(nw * 255f + 0.5f, 0f, 255f);
                    if (nb == _splat[abs]) continue;
                    if (!_paintTouched.ContainsKey(abs)) _paintTouched[abs] = _splat[abs];
                    _splat[abs] = nb;
                }
                sN++;
                Grow(idx / sr * (hres - 1) / sr, idx % sr * (hres - 1) / sr);   // splat texel → full-res index: chunk vertex colours follow the splat
            });
        }
        if (doT && topo != 0 && _topo != null && _topoRes >= 2 && _topoMap?.data != null)
        {
            int tr = _topoRes;
            _topoTouched = new();
            PathFootprint(P, Y, r, r + op, _heightSize / (float)tr, tr, -half, (idx, d, y, opa) =>
            {
                if (PtInvLerp(r + op, r - ip, d) * opa <= 0.3f) return;   // Rust's coverage threshold
                int cur = _topo[idx], nv = cur | topo;
                if (nv == cur) return;
                _topoTouched[idx] = cur; _topo[idx] = nv; tN++;
                System.Buffer.BlockCopy(new[] { nv }, 0, _topoMap.data, idx * 4, 4);   // keep the save blob in sync
            });
        }
        if (hN + sN + tN == 0) { _sculptTouched = null; _paintTouched = null; _topoTouched = null; return Fail($"'{pd.name}': nothing changed (terrain already matches)"); }
        // footprint rect in world XZ for the refresh (outer radius of the widest layer)
        float rr = r + op + (doH ? ofd : 0f) + 1f;
        float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
        foreach (var p in P) { x0 = System.Math.Min(x0, p.X - rr); x1 = System.Math.Max(x1, p.X + rr); z0 = System.Math.Min(z0, p.Y - rr); z1 = System.Math.Max(z1, p.Y + rr); }
        if (hMinI <= hMaxI)
        {
            int m = 2 * Step;   // shared chunk-edge vertices / normal stencil
            RebuildHeightRegion(System.Math.Clamp((hMinI - m) / sc, 0, _chunksX - 1), System.Math.Clamp((hMaxI + m) / sc, 0, _chunksX - 1),
                                System.Math.Clamp((hMinJ - m) / sc, 0, _chunksX - 1), System.Math.Clamp((hMaxJ + m) / sc, 0, _chunksX - 1));
        }
        // fold the three commits into one undo step (drop any redo branch first so the range is contiguous)
        if (_undoTop < _undoStack.Count) _undoStack.RemoveRange(_undoTop, _undoStack.Count - _undoTop);
        int top0 = _undoTop;
        if (_sculptTouched != null) CommitSculpt();
        if (_paintTouched != null) { if (_paintTouched.Count > 0) CommitSplatPaint(); else _paintTouched = null; }
        if (sN > 0 && !_realTerrainTex) RebakeAlbedoRect(x0, x1, z0, z1);   // CommitSplatPaint only rebakes the baked-albedo path; the splat shader needs it too
        if (_topoTouched != null)
        {
            bool any = _topoTouched.Count > 0;
            CommitTopoPaint();
            if (any && (topo & (128 | 16384 | 65536 | 262144)) != 0) BuildWaterMesh();   // water mask follows Ocean/River/Lake topology (TopoPaintOp does this on undo/redo)
        }
        int cnt = _undoTop - top0;
        System.Action refresh = () => PathTerrainRefresh(pv, x0, x1, z0, z1);
        if (cnt > 0)
        {
            var ops = _undoStack.GetRange(top0, cnt);
            _undoStack.RemoveRange(top0, cnt); _undoTop = top0;
            Push(new AfterOp(new CompositeOp($"apply path '{pd.name}' to terrain", ops), refresh));
        }
        refresh();
        string res = $"applied '{pd.name}': height texels={hN} splat texels={sN} topo texels={tN} (w={w:0.#} pad={ip:0.#}/{op:0.#} fade={ifd:0.#}/{ofd:0.#} off={toff:0.###}{(defPad ? " [Rust defaults]" : "")} splat={splat} topo={topo}) — one undo step";
        PathMsg("[pathtools] " + res);
        return res;
    }

    // Visual refresh after a path terrain apply/undo: terrain-snapped ribbons over the footprint, node handles, layer view.
    void PathTerrainRefresh(PathViz pv, float x0, float x1, float z0, float z1)
    {
        foreach (var v in _pathVizes)
        {
            if (v.BlobKind == 1 || v.Mesh == null || !IsInstanceValid(v.Mesh)) continue;   // ocean lanes float at a fixed Y
            var b = v.Bounds;
            if (v == pv || (b.Position.X <= x1 && b.End.X >= x0 && b.Position.Z <= z1 && b.End.Z >= z0)) RebuildPathViz(v);
        }
        if (_selPath != null && _handleMM != null && IsInstanceValid(_handleMM) && _handleMM.Multimesh.InstanceCount == _selPath.Data.nodes.Length && _nodeWorld.Count == _selPath.Data.nodes.Length)
            for (int i = 0; i < _nodeWorld.Count; i++)
            {
                var wp = NodeWorldPos(_selPath, _selPath.Data.nodes[i]);
                _nodeWorld[i] = wp; _handleMM.Multimesh.SetInstanceTransform(i, new GTransform(Basis.Identity, wp));
            }
        if (_layerViewOn && (_layerViewMode == 1 || _layerViewMode == 4)) SetLayerView(_layerViewMode);   // splat / topology false-colour view
        UpdatePt2NodeMark();
    }

}
