using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Godot / meshoptimizer LOD index buffers for a runtime-built surface (as the scene importer makes them); the LOD indices
// reuse the vertex buffer and Godot picks a level per instance below Viewport.MeshLodThreshold. Used for terrain chunks
// (PerfTerrainLod.cs). Measured and NOT used for prefab meshes (DebugPerfMeshLod): the game LOD meshes already cover them
// (3500 map, Very Low: 5-8 % fewer primitives, 1-3 % faster) while index buffers added ~1.3 GB of video memory.
public partial class Main
{
    const int MeshLodMinTris = 128;
    static long _mlodSurfaces, _mlodLevels, _mlodTicks;

    // LOD index arrays for one triangle surface (null = too small / nothing gained). Thread-safe (no server calls).
    static Godot.Collections.Dictionary MeshLods(Godot.Collections.Array arrays)
    {
        if (arrays[(int)Mesh.ArrayType.Index].VariantType != Variant.Type.PackedInt32Array) return null;
        int ni = arrays[(int)Mesh.ArrayType.Index].AsInt32Array().Length;
        if (ni < MeshLodMinTris * 3 || arrays[(int)Mesh.ArrayType.Bones].VariantType != Variant.Type.Nil) return null;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        using var im = new ImporterMesh();
        im.AddSurface(Mesh.PrimitiveType.Triangles, arrays);
        im.GenerateLods(60f, 25f, new Godot.Collections.Array());
        int n = im.GetSurfaceLodCount(0);
        Godot.Collections.Dictionary d = null;
        if (n > 0)
        {
            d = new Godot.Collections.Dictionary();
            for (int i = 0; i < n; i++) d[im.GetSurfaceLodSize(0, i)] = im.GetSurfaceLodIndices(0, i);
        }
        System.Threading.Interlocked.Increment(ref _mlodSurfaces);
        System.Threading.Interlocked.Add(ref _mlodLevels, n);
        System.Threading.Interlocked.Add(ref _mlodTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        return d;
    }

}
