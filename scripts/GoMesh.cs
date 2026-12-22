using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;

namespace RustBuild;

// The mesh a prefab object draws, as data, for the tools that measure pieces (road tunnels, caves, portal rocks, prefab
// sockets, building planner). Unity client: the object's MeshFilter. Ferrite client: ResolveDataGo's objects carry no
// meshes (FerriteShim.cs), so the cooked render mesh is decoded into the same form: Unity space, one index list.
public partial class Main
{
    readonly Dictionary<long, ASM> _goMeshF = new();

    ASM GoMeshFerrite(BreakShimM s)
    {
        long id = FShimId(s.guid, s.fid);
        lock (_goMeshF) if (_goMeshF.TryGetValue(id, out var have)) return have;
        ASM m = null;
        if (DecodeFerriteMeshFor(s.guid, s.fid) is { Pos: not null } raw)
        {
            m = FShimNew<ASM>(id, ClassIDType.Mesh);
            m.m_Name = s.name;
            m.m_VertexCount = raw.Pos.Length;
            var v = new float[raw.Pos.Length * 3];
            for (int i = 0; i < raw.Pos.Length; i++) { v[i * 3] = raw.Pos[i].X; v[i * 3 + 1] = raw.Pos[i].Y; v[i * 3 + 2] = -raw.Pos[i].Z; }
            m.m_Vertices = v;
            var idx = new List<uint>(raw.Subs.Sum(x => x.Length));
            m.m_SubMeshes = new SubMesh[raw.Subs.Count];
            for (int k = 0; k < raw.Subs.Count; k++)
            {
                var sm = (SubMesh)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
                sm.topology = GfxPrimitiveType.Triangles; sm.indexCount = (uint)raw.Subs[k].Length; sm.vertexCount = (uint)raw.Pos.Length;
                m.m_SubMeshes[k] = sm;
                foreach (int i in raw.Subs[k]) idx.Add((uint)i);
            }
            m.m_Indices = idx;
        }
        lock (_goMeshF) { if (_goMeshF.Count >= 64) _goMeshF.Clear(); _goMeshF[id] = m; }
        return m;
    }

    /// <summary>The object's mesh on either client.</summary>
    bool GoMesh(GameObject g, out ASM m)
    {
        m = null;
        if (g?.m_MeshFilter?.m_Mesh != null) return g.m_MeshFilter.m_Mesh.TryGet(out m);
        if (BreakShimMesh(g) is not { } s) return false;   // PrefabBreakExtras.cs: enabled renderers only
        m = GoMeshFerrite(s);
        return m != null;
    }

    /// <summary>GoMesh, only when the object's renderer is on.</summary>
    bool GoMeshDrawn(GameObject g, out ASM m)
    {
        m = null;
        if (g?.m_MeshFilter != null && !(g.m_MeshRenderer != null && g.m_MeshRenderer.m_Enabled)) return false;
        return GoMesh(g, out m);
    }

    bool GoHasMaterial(GameObject g, string prefix)
    {
        if (g?.m_MeshRenderer != null) return g.m_MeshRenderer.m_Materials != null && g.m_MeshRenderer.m_Materials.Any(pm => pm.TryGet(out var mt) && mt.m_Name.StartsWith(prefix));
        if (BreakShimMesh(g)?.mats is not { } mats) return false;
        foreach (var o in mats)
        {
            if (o is not System.Collections.IDictionary p) continue;
            (Ferrite.Content.AssetGuid guid, long fid) key; bool ok;
            lock (_fShimLock) ok = _fShimKeys.TryGetValue(System.Convert.ToInt64(p["m_PathID"]), out key);
            if (ok && FerritePathByGuid(key.guid) is string fp && System.IO.Path.GetFileName(fp).StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
