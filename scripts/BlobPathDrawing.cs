using Godot;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VD = RustBuild.MapIO.VectorData;
using Vector2 = Godot.Vector2;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// fix36: cargo ship path (and every other blob path) drawing and node numbers.
//  • BuildBlobRibbon stopped at 4000 points of 8 m (32 km): a long cargo loop (the user's 628 nodes) was cut there and the
//    "last point" (node 0, the loop closer) joined straight on, so the line ran from about node 550 back to node 0. The point
//    spacing now grows with the length instead (8 m up to 160 km), every node is a ribbon point, the loop closes last → 0.
//  • Node numbers on paths over 400 nodes (every 2nd/3rd node numbered) never moved, and on short paths they only moved
//    after the drag ended: every label now follows its node every frame, and the node handles are re-synced from the node
//    data, so undo/redo and co-op edits move them too.
public partial class Main
{
    readonly List<int> _pedLabelIdx = new();   // node index of each _pedLabels entry
    int _pedSyncCursor;

    static float BlobRibbonStep(List<Vector3> pts)
    {
        double total = 0;
        for (int i = 0; i < pts.Count - 1; i++) total += new Vector2(pts[i + 1].X - pts[i].X, pts[i + 1].Z - pts[i].Z).Length();
        return Mathf.Max(8f, (float)(total / 20000.0));
    }

    void PedMoveLabels()
    {
        var pv = _selPath; var nodes = pv?.Data?.nodes;
        if (nodes == null) return;
        int n = nodes.Length;
        if (_nodeWorld.Count == n && n > 0)
        {
            bool mm = _handleMM != null && IsInstanceValid(_handleMM) && _handleMM.Multimesh.InstanceCount == n;
            int budget = Math.Min(n, 3000);   // long road paths: re-sync a slice per frame
            for (int k = 0; k < budget; k++)
            {
                int i = (_pedSyncCursor + k) % n;
                var wp = NodeWorldPos(pv, nodes[i]);
                if (wp.IsEqualApprox(_nodeWorld[i])) continue;
                _nodeWorld[i] = wp;
                if (mm) _handleMM.Multimesh.SetInstanceTransform(i, new GTransform(Basis.Identity, wp));
            }
            _pedSyncCursor = (_pedSyncCursor + budget) % n;
        }
        var up = new Vector3(0, _handleSize * 0.9f + 1f, 0);
        for (int k = 0; k < _pedLabels.Count && k < _pedLabelIdx.Count; k++)
        {
            int i = _pedLabelIdx[k]; var lb = _pedLabels[k];
            if (i >= _nodeWorld.Count || !IsInstanceValid(lb)) continue;
            var p = _nodeWorld[i] + up;
            if (lb.Position != p) lb.Position = p;
        }
    }

    // ---- verifier: DebugFixCargo(nodes) → long wobbly cargo loop; the ribbon passes every node in order and closes n-1 → 0;
    // node numbers follow a drag, undo, redo and an in-place (co-op style) edit. Poll BlobPathDrawingCargoResult().
    string _blobPathDrawingCargoRes = "";
    public string BlobPathDrawingCargoResult() => _blobPathDrawingCargoRes;

    async Task BlobPathDrawingCargoRun(int count)
    {
        string R(string s) { _blobPathDrawingCargoRes = s; GD.Print("[cargopath] " + s); return s; }
        try
        {
            if (_world == null || _pathsRoot == null) { R("FAIL no map"); return; }
            float half = _heightSize * 0.5f, rad = half * 0.8f, wob = half * 0.15f;
            var nodes = new VD[count];
            for (int i = 0; i < count; i++)
            {
                double a = i * Math.PI * 2 / count, r = rad + wob * Math.Sin(a * 60);
                nodes[i] = new VD((float)(Math.Cos(a) * r), 0f, (float)(Math.Sin(a) * r));
            }
            if (_oceanViz == null) _oceanViz = AddBlobPathViz(new RustBuild.MapIO.PathData { name = "Ocean path", spline = true, width = 6f, nodes = nodes }, 1, null, -1);
            else _oceanViz.Data.nodes = nodes;
            _oceanDirty = true;
            RebuildPathViz(_oceanViz);
            var pts = OceanLoopPts(_oceanViz.Data); double len = 0;
            for (int i = 0; i < pts.Count - 1; i++) len += pts[i].DistanceTo(pts[i + 1]);
            string line = BlobPathDrawingRibbonCheck(_oceanViz, out bool lineOk);
            int oldCut = -1, acc = 0;   // where the old 4000-point cap stopped the line
            for (int i = 0; i < pts.Count - 1 && oldCut < 0; i++) { acc += Math.Max(1, Mathf.CeilToInt(new Vector2(pts[i + 1].X - pts[i].X, pts[i + 1].Z - pts[i].Z).Length() / 8f)); if (acc >= 4000) oldCut = i; }
            var parts = new List<string> { $"nodes={count} loop={len / 1000:F1} km oldCapCutAtNode={oldCut} {line}" }; bool ok = lineOk;

            _pedShowNumbers = true; SelectPath(_oceanViz);
            await BlobPathDrawingFrames(3);
            int labels = _pedLabels.Count; int node = (count / 2) & ~3; int li = _pedLabelIdx.IndexOf(node);
            if (li < 0) { R($"FAIL no label for node {node} (labels={labels} step={_pedLabelStep})"); return; }
            float Off(int i) => _pedLabels[li].Position.DistanceTo(NodeWorldPos(_oceanViz, _oceanViz.Data.nodes[i]) + new Vector3(0, _handleSize * 0.9f + 1f, 0));
            var pd = _oceanViz.Data; var before = CloneNodes(pd.nodes);
            // drag (what PathEdMove does each mouse move)
            _pedDrag = true; _pedBefore = CloneNodes(pd.nodes);
            var b0 = pd.nodes[node];
            for (int s = 1; s <= 5; s++) { pd.nodes[node] = new VD(b0.x + 30f * s, 0f, b0.z + 20f * s); PedRefreshHandle(node); PedRebuildThrottled(); await BlobPathDrawingFrames(1); }
            float drag = Off(node);
            _pedDrag = false; if (_pedMeshDirty) { RebuildPathViz(_oceanViz); _pedMeshDirty = false; }
            Push(new PathNodesOp(this, _oceanViz, "move path node", before, pd.nodes, pd.start, pd.end, pd.start, pd.end, node, node));
            _pedBefore = null;
            string line2 = BlobPathDrawingRibbonCheck(_oceanViz, out bool l2);
            Undo(); await BlobPathDrawingFrames(3); li = _pedLabelIdx.IndexOf(node);
            float undo = li < 0 ? -1 : Off(node); bool undoPos = Math.Abs(_oceanViz.Data.nodes[node].x - b0.x) < 0.01f;
            Redo(); await BlobPathDrawingFrames(3); li = _pedLabelIdx.IndexOf(node);
            float redo = li < 0 ? -1 : Off(node); bool redoPos = Math.Abs(_oceanViz.Data.nodes[node].x - (b0.x + 150f)) < 0.01f;
            // in-place edit (co-op applies node data without the editor's handle refresh)
            _oceanViz.Data.nodes[node] = new VD(b0.x - 80f, 0f, b0.z); RebuildPathViz(_oceanViz);
            await BlobPathDrawingFrames(3);
            float coop = Off(node); bool handle = _nodeWorld[node].DistanceTo(NodeWorldPos(_oceanViz, _oceanViz.Data.nodes[node])) < 0.01f;
            parts.Add($"labels={labels} step={_pedLabelStep} node{node} drag={drag:F2} undo={undo:F2}/{undoPos} redo={redo:F2}/{redoPos} coop={coop:F2} handle={handle} after-drag {line2}");
            ok &= drag < 0.05f && undo >= 0 && undo < 0.05f && undoPos && redo >= 0 && redo < 0.05f && redoPos && coop < 0.05f && handle && l2;
            R($"{(ok ? "ok" : "FAIL")} " + string.Join(" | ", parts));
        }
        catch (Exception e) { R("FAIL " + e); }
    }



    async Task BlobPathDrawingFrames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }

    // Ribbon centre line (vertex pairs) must pass every node in order and end at node 0 again.
    string BlobPathDrawingRibbonCheck(PathViz pv, out bool ok)
    {
        ok = false;
        if (pv.Mesh?.Mesh is not ArrayMesh am || am.GetSurfaceCount() == 0) return "no mesh";
        var v = (Vector3[])am.SurfaceGetArrays(0)[(int)Mesh.ArrayType.Vertex];
        int c = v.Length / 2; var nodes = pv.Data.nodes; int j = 0, hit = 0;
        for (int k = 0; k <= nodes.Length; k++)
        {
            var n = nodes[k % nodes.Length]; var g = new Vector2(n.x, -n.z);
            while (j < c && new Vector2((v[2 * j].X + v[2 * j + 1].X) * 0.5f, (v[2 * j].Z + v[2 * j + 1].Z) * 0.5f).DistanceTo(g) > 0.05f) j++;
            if (j >= c) break;
            hit++;
        }
        var last = new Vector2((v[^2].X + v[^1].X) * 0.5f, (v[^2].Z + v[^1].Z) * 0.5f);
        bool closes = last.DistanceTo(new Vector2(nodes[0].x, -nodes[0].z)) < 0.05f;
        ok = hit == nodes.Length + 1 && closes;
        return $"ribbon points={c} nodesInOrder={hit}/{nodes.Length + 1} closes={closes}";
    }
}
