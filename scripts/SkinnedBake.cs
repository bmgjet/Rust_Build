using Godot;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Skinned meshes (excavator arm and bucket wheel, hinged doors, cranes…) were drawn in their BIND pose at the
// renderer's transform, so rigged parts sat where the artist modelled them rather than where the prefab's bones put
// them. Bake the default pose instead: v' = Σ w_b · inverse(rendererWorld) · boneWorld_b · bindpose_b · v,
// all in Unity space (the usual z flip happens in GetArrayMesh).
public partial class Main
{
    // Unity local TRS of a transform as an affine matrix (Unity space; quaternion algebra is handedness-agnostic).
    static Transform3D UnityLocal(UTransform t)
    {
        var r = t.m_LocalRotation; var p = t.m_LocalPosition; var s = t.m_LocalScale;
        var q = new Godot.Quaternion(r.X, r.Y, r.Z, r.W);
        if (q.LengthSquared() < 1e-8f) q = Godot.Quaternion.Identity; else q = q.Normalized();
        return new Transform3D(new Basis(q).ScaledLocal(new Vector3(s.X, s.Y, s.Z)), new Vector3(p.X, p.Y, p.Z));
    }

    // Transform relative to the top of its hierarchy (the prefab root), Unity space.
    static Transform3D UnityWorld(UTransform t)
    {
        var m = Transform3D.Identity;
        int guard = 0;
        while (t != null && guard++ < 256)
        {
            m = UnityLocal(t) * m;
            if (t.m_Father == null || !t.m_Father.TryGet(out UTransform f)) break;
            t = f;
        }
        return m;
    }

    ArrayMesh SkinnedPoseMesh(ASM mesh, AssetStudio.SkinnedMeshRenderer smr, UTransform rendererT)
    {
        var pos = SkinnedPosePositions(mesh, smr, rendererT, out var nrm);
        return pos == null ? null : GetArrayMesh(mesh, pos, nrm);
    }

    float[] SkinnedPosePositions(ASM mesh, AssetStudio.SkinnedMeshRenderer smr, UTransform rendererT, out float[] nrm)
    {
        nrm = null;
        int n = mesh.m_VertexCount;
        var skin = mesh.m_Skin; var bind = mesh.m_BindPose; var bones = smr.m_Bones;
        if (skin == null || skin.Length < n || bind == null || bones == null || bones.Length == 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length < n * 3) return null;
        var inv = UnityWorld(rendererT).AffineInverse();
        var mats = new Transform3D[bones.Length];
        bool any = false;
        for (int b = 0; b < bones.Length; b++)
        {
            if (b >= bind.Length || !bones[b].TryGet(out UTransform bt)) { mats[b] = Transform3D.Identity; continue; }
            var bp = bind[b];
            // Unity serializes Matrix4x4 row-major (e00,e01,e02,e03,e10...) but AssetStudio's constructor fills it
            // column-major, so its Mrc names are transposed: element(r,c) = bp.Mcr. Translation is in M30/M31/M32.
            var bindT = new Transform3D(new Basis(new Vector3(bp.M00, bp.M01, bp.M02), new Vector3(bp.M10, bp.M11, bp.M12), new Vector3(bp.M20, bp.M21, bp.M22)),
                                        new Vector3(bp.M30, bp.M31, bp.M32));
            mats[b] = inv * UnityWorld(bt) * bindT;
            any = true;
        }
        if (!any) return null;
        var pos = new float[n * 3];
        int ns = 0;
        if (mesh.m_Normals != null && mesh.m_Normals.Length >= n * 3) { nrm = new float[n * 3]; ns = mesh.m_Normals.Length / n; }
        for (int i = 0; i < n; i++)
        {
            var v = new Vector3(mesh.m_Vertices[i * 3], mesh.m_Vertices[i * 3 + 1], mesh.m_Vertices[i * 3 + 2]);
            var nv = nrm != null ? new Vector3(mesh.m_Normals[i * ns], mesh.m_Normals[i * ns + 1], mesh.m_Normals[i * ns + 2]) : Vector3.Zero;
            Vector3 acc = Vector3.Zero, accN = Vector3.Zero; float wsum = 0f;
            var sw = skin[i];
            bool rigid = sw.weight[0] + sw.weight[1] + sw.weight[2] + sw.weight[3] <= 0f;   // 1 bone per vertex: Unity stores indices only
            for (int k = 0; k < 4; k++)
            {
                float w = rigid ? (k == 0 ? 1f : 0f) : sw.weight[k]; int bi = sw.boneIndex[k];
                if (w <= 0f || bi < 0 || bi >= mats.Length) continue;
                acc += mats[bi] * v * w;
                accN += mats[bi].Basis * nv * w;
                wsum += w;
            }
            if (wsum <= 1e-5f) { acc = v; accN = nv; } else if (System.Math.Abs(wsum - 1f) > 1e-3f) { acc /= wsum; }
            pos[i * 3] = acc.X; pos[i * 3 + 1] = acc.Y; pos[i * 3 + 2] = acc.Z;
            if (nrm != null) { nrm[i * 3] = accN.X; nrm[i * 3 + 1] = accN.Y; nrm[i * 3 + 2] = accN.Z; }
        }
        return pos;
    }

    readonly Dictionary<(object, long), ArrayMesh> _skinnedCache = new();

    ArrayMesh GetSkinnedPose(ASM mesh, AssetStudio.SkinnedMeshRenderer smr, UTransform rendererT)
    {
        var key = ((object)smr.assetsFile, smr.m_PathID);
        if (_skinnedCache.TryGetValue(key, out var am)) return am;
        try { am = SkinnedPoseMesh(mesh, smr, rendererT); } catch (System.Exception ex) { GD.Print($"[skin] {mesh.m_Name}: {ex.Message}"); am = null; }
        _skinnedCache[key] = am ?? GetArrayMesh(mesh);
        return _skinnedCache[key];
    }
}
