using Godot;
using AssetStudio;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Unity's built-in primitives live in "unity default resources", which is part of the Unity player, not of
// Rust's bundles. Rust's modding cubes / glass panes / tiled blocks reference them, so without a stand-in
// they rendered as nothing (just the magenta name label). Same dimensions as Unity's primitives.
public partial class Main
{
    readonly Dictionary<long, ArrayMesh> _builtinMeshes = new();

    ArrayMesh BuiltinMesh(PPtr<ASM> p, GameObject owner) => BuiltinMesh(p, owner?.assetsFile);
    ArrayMesh BuiltinMesh(PPtr<ASM> p, SerializedFile file)
    {
        if (p == null || p.m_FileID <= 0) return null;
        var ext = file?.m_Externals;
        if (ext == null || p.m_FileID - 1 >= ext.Count) return null;
        var e = ext[p.m_FileID - 1];
        string name = e.fileName ?? e.pathName ?? "";
        if (!name.Contains("unity default resources", System.StringComparison.OrdinalIgnoreCase)
            && !name.Contains("unity_builtin_extra", System.StringComparison.OrdinalIgnoreCase)) return null;
        return BuiltinMeshById(p.m_PathID);
    }

    // Built-in primitive by Unity fileId (FerriteAssets.cs: cooked refs carry the builtin-extra guid
    // 0000000000000000e000000000000000 with these fileIds; the packs do not contain the meshes).
    ArrayMesh BuiltinMeshById(long id)
    {
        if (_builtinMeshes.TryGetValue(id, out var am)) return am;
        PrimitiveMesh prim = id switch
        {
            10202 => new BoxMesh { Size = Vector3.One },
            10206 => new CylinderMesh { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 2f, RadialSegments = 24 },
            10207 => new SphereMesh { Radius = 0.5f, Height = 1f, RadialSegments = 24, Rings = 12 },
            10208 => new CapsuleMesh { Radius = 0.5f, Height = 2f, RadialSegments = 24, Rings = 8 },
            10209 => new PlaneMesh { Size = new Vector2(10f, 10f), SubdivideWidth = 9, SubdivideDepth = 9 },
            10210 => new QuadMesh { Size = Vector2.One },   // Unity quad faces -Z; after the z flip that is Godot's +Z
            _ => null,
        };
        if (prim == null) { _builtinMeshes[id] = null; return null; }
        var arrays = prim.GetMeshArrays();
        if (prim is BoxMesh)
        {
            // Unity's cube maps the full texture onto every face; Godot's BoxMesh uses a 3×2 atlas.
            var v = (Vector3[])arrays[(int)Mesh.ArrayType.Vertex];
            var n = (Vector3[])arrays[(int)Mesh.ArrayType.Normal];
            var uv = new Vector2[v.Length];
            for (int i = 0; i < v.Length; i++)
            {
                var a = n[i].Abs();
                if (a.X >= a.Y && a.X >= a.Z) uv[i] = new Vector2(-v[i].Z * Mathf.Sign(n[i].X) + 0.5f, 0.5f - v[i].Y);
                else if (a.Y >= a.Z) uv[i] = new Vector2(v[i].X + 0.5f, v[i].Z * Mathf.Sign(n[i].Y) + 0.5f);
                else uv[i] = new Vector2(v[i].X * Mathf.Sign(n[i].Z) + 0.5f, 0.5f - v[i].Y);
            }
            arrays[(int)Mesh.ArrayType.TexUV] = uv;
        }
        var st = new SurfaceTool();
        st.CreateFromArrays(arrays);
        st.GenerateTangents();
        am = st.Commit();
        am.ResourceName = id switch { 10202 => "Cube", 10206 => "Cylinder", 10207 => "Sphere", 10208 => "Capsule", 10209 => "Plane", _ => "Quad" };
        _builtinMeshes[id] = am;
        return am;
    }
}
