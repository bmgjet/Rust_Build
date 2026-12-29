using Godot;
using System;
using GArray = Godot.Collections.Array;
using GShapes = Godot.Collections.Array<Godot.Collections.Array>;
using GDict = Godot.Collections.Dictionary;

namespace RustBuild;

// Surfaces from arrays. The engine's own C# call makes an empty array and an empty dictionary where none is given and holds on
// to nothing it hands over: a garbage collection during the call freed them while the mesh was still being made from them, and
// the editor was gone (seen while a map loads, when many threads allocate). Everything handed over is held here until the call
// is done. Use these in place of AddSurfaceFromArrays / AddSurface / GenerateLods / MeshAddSurface.
public static class MeshSurfaces
{
    static readonly GArray None = new(); static readonly GShapes NoShapes = new(); static readonly GDict NoLods = new();

    public static void AddArrays(this ArrayMesh am, Mesh.PrimitiveType type, GArray arrays, GShapes shapes = null, GDict lods = null, Mesh.ArrayFormat flags = 0)
    {
        am.AddSurfaceFromArrays(type, arrays, shapes ?? NoShapes, lods ?? NoLods, flags);
        GC.KeepAlive(arrays); GC.KeepAlive(shapes); GC.KeepAlive(lods); GC.KeepAlive(am);
    }

    public static void AddArrays(this ImporterMesh im, Mesh.PrimitiveType type, GArray arrays)
    {
        im.AddSurface(type, arrays, NoShapes, NoLods);
        GC.KeepAlive(arrays); GC.KeepAlive(im);
    }

    public static void MakeLods(this ImporterMesh im, float mergeAngle, float splitAngle)
    {
        im.GenerateLods(mergeAngle, splitAngle, None);
        GC.KeepAlive(im);
    }

    public static void AddTo(Rid mesh, GDict surface)
    {
        RenderingServer.MeshAddSurface(mesh, surface);
        GC.KeepAlive(surface);
    }
}
