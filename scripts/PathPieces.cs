using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Roads and railways drawn in pieces. Each was one mesh kilometres long, always in view and always drawn
// whole: a single ring railway on NZ5K is 1.5 million triangles. At map load each is cut every PathPieceLength metres (whole
// template segments: no seams), so what is out of view isn't drawn, and every piece carries simplified far versions Godot picks
// by their size on screen, made once from the template's one segment. The path keeps one node (pv.Mesh) with the pieces as its
// children, so showing, hiding and undo work as before; selecting or editing a path gives it its single mesh back (PathWhole).
public partial class Main
{
    const float PathPieceLength = 140f;
    static readonly StringName PathPieceMeta = "path_piece";
    readonly Dictionary<string, List<(float size, int[] idx)>> _pathLods = new();
    bool _pathPiecesOn;      // RenderPaths: BuildRustPathMesh2 hands the geometry over instead of making the mesh
    PathGeom _pathPieces;

    List<(float size, int[] idx)> PathTemplateLods(string name, PathTemplate t)
    {
        if (_pathLods.TryGetValue(name, out var have)) return have;
        var res = new List<(float, int[])>();
        try
        {
            var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
            arr[(int)Mesh.ArrayType.Vertex] = t.V; arr[(int)Mesh.ArrayType.Normal] = t.N; arr[(int)Mesh.ArrayType.TexUV] = t.UV; arr[(int)Mesh.ArrayType.Index] = t.Tri;
            using var im = new ImporterMesh();
            im.AddSurface(Mesh.PrimitiveType.Triangles, arr);
            im.GenerateLods(60f, 25f, new Godot.Collections.Array());
            int last = t.Tri.Length;
            for (int l = 0; l < im.GetSurfaceLodCount(0) && res.Count < 4; l++)
            {
                var ix = im.GetSurfaceLodIndices(0, l); float size = im.GetSurfaceLodSize(0, l);
                if (ix.Length < 3 || ix.Length > last * 0.7f || size <= 0f || ix.Any(i => i < 0 || i >= t.V.Length)) continue;   // a step worth its memory
                res.Add((size, ix)); last = ix.Length;
            }
        }
        catch (Exception e) { GD.PrintErr($"[paths] far versions of {name}: {e.Message}"); }
        return _pathLods[name] = res;
    }

    // Returns the number of pieces made (0: the caller keeps the whole mesh).
    int PathCut(MeshInstance3D mi, PathGeom g, int kind)
    {
        string name = kind == 1 ? PathMeshNames[0] : PathMeshNames[1];
        if (g.Nv <= 0 || g.Segs <= 0 || (!_pathTemplatesRaw.TryGetValue(name, out var tpl) && !_pathTemplates.TryGetValue(name, out tpl))) return 0;
        var lods = tpl.V.Length == g.Nv ? PathTemplateLods(name, tpl) : new();
        int nt = g.I.Length / g.Segs, n = 0;
        int per = Math.Clamp((int)MathF.Round(PathPieceLength / Math.Max(1f, g.SegLen)), 1, Math.Max(1, 65535 / g.Nv));   // 16 bit indices
        for (int s0 = 0; s0 < g.Segs; s0 += per)
        {
            int c = Math.Min(per, g.Segs - s0), v0 = s0 * g.Nv, vn = c * g.Nv;
            int[] Repeat(int[] one) { var o = new int[one.Length * c]; for (int k = 0; k < c; k++) for (int q = 0; q < one.Length; q++) o[k * one.Length + q] = k * g.Nv + one[q]; return o; }
            var idx = new int[c * nt]; for (int q = 0; q < idx.Length; q++) idx[q] = g.I[s0 * nt + q] - v0;
            var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
            arr[(int)Mesh.ArrayType.Vertex] = g.V.AsSpan(v0, vn).ToArray();
            arr[(int)Mesh.ArrayType.Normal] = g.N.AsSpan(v0, vn).ToArray();
            arr[(int)Mesh.ArrayType.TexUV] = g.UV.AsSpan(v0, vn).ToArray();
            arr[(int)Mesh.ArrayType.Index] = idx;
            Godot.Collections.Dictionary far = null;
            if (lods.Count > 0) { far = new(); foreach (var (size, ix) in lods) far[size] = Repeat(ix); }
            var am = new ArrayMesh();
            am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr, null, far, Mesh.ArrayFormat.FlagCompressAttributes);   // half the memory; 2 mm steps over a piece
            var p = new MeshInstance3D { Name = $"{mi.Name}_p{n++}", Mesh = am, MaterialOverride = mi.MaterialOverride, CastShadow = mi.CastShadow };
            p.SetMeta(PathPieceMeta, true);
            mi.AddChild(p);
        }
        mi.Mesh = null;
        return n;
    }

    // The nodes that draw a path: its pieces, or itself.
    static IEnumerable<MeshInstance3D> PathDrawn(MeshInstance3D mi)
    {
        if (mi == null || !GodotObject.IsInstanceValid(mi)) yield break;
        bool any = false;
        if (mi.Mesh == null) foreach (var c in mi.GetChildren()) if (c is MeshInstance3D p && p.HasMeta(PathPieceMeta)) { any = true; yield return p; }
        if (!any) yield return mi;
    }

    static void PathDropPieces(MeshInstance3D mi)
    {
        foreach (var c in mi.GetChildren()) if (c is MeshInstance3D p && p.HasMeta(PathPieceMeta)) { var m = p.Mesh; p.Visible = false; p.Mesh = null; m?.Dispose(); mi.RemoveChild(p); p.QueueFree(); }
    }

    // A road or railway rebuilt while it isn't selected is cut into pieces again, as at map load: left whole it was drawn whole
    // from then on, and the more was edited, the slower the view got. False: the caller builds the whole mesh.
    bool PathRecut(PathViz pv)
    {
        if (pv == _selPath || pv.BlobKind != 0 || pv.Data == null || IsTrailPath(pv.Data) || PathMeshKind(pv.Data) is not (1 or 2)) return false;
        _pathPieces = null; _pathPiecesOn = true;
        GAABB bounds; Godot.Material mat;
        try { if (BuildPathMesh(pv.Data, out bounds, out mat) == null) return false; } finally { _pathPiecesOn = false; }
        var geom = _pathPieces; _pathPieces = null;
        if (geom == null) return false;
        if (mat != null) pv.Mesh.MaterialOverride = mat;
        PathDropPieces(pv.Mesh);
        var whole = pv.Mesh.Mesh;
        if (PathCut(pv.Mesh, geom, PathMeshKind(pv.Data)) == 0) return false;
        whole?.Dispose();
        pv.Bounds = bounds;
        return true;
    }

    // SelectPath: the path as one mesh again (highlight overlay, live editing).
    void PathWhole(PathViz pv)
    {
        if (pv?.Mesh == null || !GodotObject.IsInstanceValid(pv.Mesh) || pv.Mesh.Mesh != null || pv.BlobKind != 0) return;
        var am = BuildPathMesh(pv.Data, out var bounds, out _);
        if (am == null) return;
        pv.Mesh.Mesh = am; pv.Bounds = bounds;
        PathDropPieces(pv.Mesh);
    }
}
