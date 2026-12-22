using Godot;
using System.Collections.Generic;
using System.Linq;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;
using MapData = RustBuild.MapIO.MapData;
using WorldData = RustBuild.MapIO.WorldData;
using BlobCrypto = RustBuild.MapIO.BlobCrypto;

namespace RustBuild;

// Path save/load as compatible map editors do it:
//   • save: roads (incl. trails), rivers and rails write FillBetweenAnchorNodes(anchors) as PathData.nodes (PathFill.cs) and
//     the anchors themselves into the AES-named "anchorpaths" blob (AnchoredPathList XML, blobIdentifiers[8]); the editor
//     keeps its anchor nodes and undo history (the file gets copies). Paths the fill leaves unchanged (procgen, already
//     ≤ 15 m) are written as-is and get no entry — compatible editors then use the PathData nodes as anchors, the same result;
//   • load: a path whose name has an entry (first match, like other editors) gets its anchors back, so save/load is stable —
//     only when every anchor is linear and the fill reproduces the stored nodes (stale / rotated / bezier entries keep
//     the stored nodes);
//   • meshes, centre lines, picking and Apply to Terrain run on the filled nodes (PathMesh.cs RustPathOf), so the editor
//     shows the curve the game builds from the saved file (other editors draw their mesh on the anchors).
public partial class Main
{
    const string AnchorBlobId = "anchorpaths";
    int _anchorsRestored;

    static VD[] PathDrawNodes(PD pd) => pd?.nodes != null && pd.nodes.Length >= 2 && PathFill.FillsOnSave(pd.name) ? PathFill.Fill(pd.nodes) : pd?.nodes;

    static bool IsAnchorBlob(MapData m, int count) => m?.data != null && !string.IsNullOrEmpty(m.name) && m.name.Length >= 24 && BlobCrypto.DecryptName(m.name, count) == AnchorBlobId;

    static PD CopyPathData(PD p, VD[] nodes) => new PD
    {
        name = p.name, spline = p.spline, start = p.start, end = p.end, width = p.width, innerPadding = p.innerPadding, outerPadding = p.outerPadding,
        innerFade = p.innerFade, outerFade = p.outerFade, randomScale = p.randomScale, meshOffset = p.meshOffset, terrainOffset = p.terrainOffset,
        splat = p.splat, topology = p.topology, nodes = nodes, hierarchy = p.hierarchy,
    };

    // Hook (BuildWorldAsync, before RenderPaths): anchors back from the anchorpaths blob.
    void RestorePathAnchors(WorldData w)
    {
        _anchorsRestored = 0;
        if (w?.paths == null || w.maps == null) return;
        var blob = w.maps.FirstOrDefault(m => IsAnchorBlob(m, w.prefabs?.Count ?? 0));
        if (blob == null) return;
        var table = PathFill.ParseAnchorXml(blob.data);
        if (table == null) { GD.Print("[pathsave] anchorpaths blob unreadable — paths keep their stored nodes"); return; }
        int kept = 0;
        foreach (var pd in w.paths)
        {
            if (pd?.nodes == null || !PathFill.FillsOnSave(pd.name) || !table.TryGetValue(pd.name ?? "", out var an)) continue;
            if (an.Count < 2 || an.Any(a => a.Mode != 0)) { kept++; continue; }
            var anchors = an.Select(a => new VD(a.Pos.x, a.Pos.y, a.Pos.z)).ToArray();
            if (PathFill.MaxDev(PathFill.Fill(anchors), pd.nodes) > 0.01f) { kept++; continue; }
            pd.nodes = anchors; _anchorsRestored++;
        }
        GD.Print($"[pathsave] anchors restored for {_anchorsRestored} path(s) ({table.Count} entries, {kept} kept their stored nodes)");
    }

    // Hook (SaveTo, after the blob renames): the paths written to the file + a fresh anchorpaths blob for the filled ones.
    List<MapData> WritePathAnchorBlob(List<MapData> maps, int count, out List<PD> savePaths)
    {
        savePaths = new List<PD>(_world.paths.Count);
        var entries = new List<(string, IList<PathFill.Anchor>)>();
        var names = new Dictionary<string, int>();
        foreach (var p in _world.paths) { string n = p?.name ?? ""; names[n] = names.TryGetValue(n, out int c) ? c + 1 : 1; }
        int added = 0;
        foreach (var pd in _world.paths)
        {
            if (pd?.nodes == null || pd.nodes.Length < 2 || !PathFill.FillsOnSave(pd.name)) { savePaths.Add(pd); continue; }
            var filled = PathFill.Fill(pd.nodes);
            if (PathFill.Same(filled, pd.nodes)) { savePaths.Add(pd); continue; }
            if (names[pd.name] > 1)   // anchors are looked up by name: a duplicate would take this path's anchors
            {
                string type = pd.name.Split(' ')[0]; int k = 0;
                while (names.ContainsKey($"{type} {k}")) k++;
                string nn = $"{type} {k}";
                GD.Print($"[pathsave] renamed duplicate '{pd.name}' -> '{nn}'");
                names[pd.name]--; names[nn] = 1; pd.name = nn;
            }
            savePaths.Add(CopyPathData(pd, filled));
            entries.Add((pd.name, pd.nodes.Select(v => new PathFill.Anchor { Pos = new VD(v.x, v.y, v.z), Pre = new VD(), Post = new VD() }).ToList()));
            added += filled.Length - pd.nodes.Length;
        }
        var outMaps = maps.Where(m => !IsAnchorBlob(m, count)).ToList();
        if (entries.Count > 0) outMaps.Add(new MapData { name = BlobCrypto.EncryptName(AnchorBlobId, count), data = PathFill.AnchorXml(entries) });
        if (entries.Count > 0 || outMaps.Count != maps.Count) GD.Print($"[pathsave] {entries.Count} path(s) filled (+{added} nodes, standard anchor fill), anchorpaths blob {(entries.Count > 0 ? "written" : "removed")}");
        return outMaps;
    }
}
