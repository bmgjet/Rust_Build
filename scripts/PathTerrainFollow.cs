using Godot;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// Road / rail meshes are kept on top of the terrain (PathMesh.cs), so they are rebuilt when the terrain under them
// changes: chunks rebuilt after a path mesh was made mark it stale; once edits pause (600 ms, like the terrain LODs) the
// stale road / rail meshes whose bounds touch those chunks are rebuilt.
public partial class Main
{
    readonly Dictionary<(int, int), ulong> _ptfDirty = new();
    readonly ConditionalWeakTable<PD, StrongBox<ulong>> _ptfBuilt = new();
    ulong _ptfEditMs, _ptfSeq;

    void PathMeshBuilt(PD pd) => _ptfBuilt.AddOrUpdate(pd, new StrongBox<ulong>(++_ptfSeq));

    // Hook in TerrLodQueue (end of every RebuildChunk).
    void PathTerrainDirty(int cx, int cz)
    {
        _ptfDirty[(cx, cz)] = ++_ptfSeq;
        _ptfEditMs = Time.GetTicksMsec();
    }

    // Hook in TerrLodTick.
    void PathTerrainTick()
    {
        if (_ptfDirty.Count == 0 || Time.GetTicksMsec() - _ptfEditMs < 600) return;
        if (_pathVizes.Count == 0 || _terrScale <= 0f) { _ptfDirty.Clear(); return; }
        float span = Chunk * _terrScale;
        int rebuilt = 0;
        foreach (var pv in _pathVizes.ToArray())
        {
            if (pv.BlobKind != 0 || pv.Data == null || pv.Mesh == null || !GodotObject.IsInstanceValid(pv.Mesh)) continue;
            int kind = PathMeshKind(pv.Data);
            if (kind != 1 && kind != 2 || IsTrailPath(pv.Data)) continue;
            ulong built = _ptfBuilt.TryGetValue(pv.Data, out var b) ? b.Value : 0;
            var bb = pv.Bounds;
            foreach (var ((cx, cz), seq) in _ptfDirty)
            {
                if (seq < built) continue;
                float x0 = -_terrHalf + cx * span, z0 = -_terrHalf + cz * span;
                if (bb.Position.X > x0 + span || bb.End.X < x0 || bb.Position.Z > z0 + span || bb.End.Z < z0) continue;
                RebuildPathViz(pv); rebuilt++;
                break;
            }
        }
        _ptfDirty.Clear();
        if (rebuilt > 0) GD.Print($"[paths] {rebuilt} road / rail mesh(es) refit to the edited terrain");
    }
}
