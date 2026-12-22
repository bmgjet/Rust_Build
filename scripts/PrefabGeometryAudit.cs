using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Prefab geometry audit: hierarchy dump with Unity TRS + skinned-renderer details, and a pool-wide scan for the
// transform/skinning cases the builder used to get wrong (unweighted rigid skins, bones outside the prefab,
// non-uniform scale under rotation, negative scale, root offsets, Animators).
//   get_tree().root.get_node("Main").DebugGeoTree("assets/…prefab")
//   get_tree().root.get_node("Main").DebugGeoAudit("")   → writes geo_audit.txt
public partial class Main
{
    static string V3(AssetStudio.Vector3 v) => $"({v.X:0.###},{v.Y:0.###},{v.Z:0.###})";
    static string Q4(AssetStudio.Quaternion q)
    {
        var e = new Godot.Quaternion(q.X, q.Y, q.Z, q.W).Normalized().GetEuler() * (180f / Mathf.Pi);
        return $"q({q.X:0.###},{q.Y:0.###},{q.Z:0.###},{q.W:0.###})~e({e.X:0},{e.Y:0},{e.Z:0})";
    }

    static string SkinInfo(ASM mesh, SkinnedMeshRenderer smr)
    {
        int resolved = 0, inPrefab = 0;
        if (smr.m_Bones != null) foreach (var b in smr.m_Bones) if (b.TryGet(out UTransform _)) resolved++;
        var sk = mesh.m_Skin;
        int zeroW = 0, multi = 0, maxIdx = -1;
        if (sk != null)
            for (int i = 0; i < System.Math.Min(sk.Length, mesh.m_VertexCount); i++)
            {
                float s = sk[i].weight.Sum(); if (s <= 1e-5f) zeroW++;
                if (sk[i].weight.Count(w => w > 0f) > 1) multi++;
                maxIdx = System.Math.Max(maxIdx, sk[i].boneIndex.Max());
            }
        string root = smr.m_RootBone != null && smr.m_RootBone.TryGet(out UTransform rt) && rt.m_GameObject.TryGet(out GameObject rg) ? rg.m_Name : "-";
        _ = inPrefab;
        return $" SKIN bones={smr.m_Bones?.Length}/{resolved} bind={mesh.m_BindPose?.Length} skin={sk?.Length} zeroW={zeroW} multi={multi} maxIdx={maxIdx} root={root} shapes={smr.m_BlendShapeWeights?.Length}";
    }

    static string MeshBB(ASM m)
    {
        var v = m.m_Vertices; int n = m.m_VertexCount;
        if (v == null || n == 0 || v.Length < n * 3) return "-";
        Vector3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn;
        for (int i = 0; i < n; i++) { var p = new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]); mn = mn.Min(p); mx = mx.Max(p); }
        return $"[{mn.X:0.##},{mn.Y:0.##},{mn.Z:0.##}..{mx.X:0.##},{mx.Y:0.##},{mx.Z:0.##}]";
    }





}

public partial class Main
{
}

public partial class Main
{
}

public partial class Main
{
}

public partial class Main
{

    string SkinCheck(ASM m, SkinnedMeshRenderer smr, UTransform t)
    {
        int n = m.m_VertexCount;
        int unres = 0; if (smr.m_Bones != null) foreach (var b in smr.m_Bones) if (!b.TryGet(out UTransform _)) unres++;
        float[] pos; try { pos = SkinnedPosePositions(m, smr, t, out _); } catch (System.Exception ex) { return "EXC " + ex.Message; }
        if (pos == null) return unres > 0 || (smr.m_Bones?.Length ?? 0) == 0 ? null : $"NOBAKE bones={smr.m_Bones?.Length} bind={m.m_BindPose?.Length} skin={m.m_Skin?.Length}";
        var v = m.m_Vertices;
        float maxR = 0f; int bad = 0, edges = 0;
        int cursor = 0;
        foreach (var sm in m.m_SubMeshes)
        {
            int count = (int)sm.indexCount; int bv = (int)sm.baseVertex;
            if (sm.topology != GfxPrimitiveType.Triangles || cursor + count > m.m_Indices.Count) { cursor += count; continue; }
            for (int i = 0; i + 2 < count; i += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = (int)m.m_Indices[cursor + i + e] + bv, b = (int)m.m_Indices[cursor + i + (e + 1) % 3] + bv;
                    if ((uint)a >= (uint)n || (uint)b >= (uint)n) continue;
                    float l0 = new Vector3(v[a * 3] - v[b * 3], v[a * 3 + 1] - v[b * 3 + 1], v[a * 3 + 2] - v[b * 3 + 2]).Length();
                    float l1 = new Vector3(pos[a * 3] - pos[b * 3], pos[a * 3 + 1] - pos[b * 3 + 1], pos[a * 3 + 2] - pos[b * 3 + 2]).Length();
                    if (l0 < 1e-4f) continue;
                    edges++;
                    float r = System.Math.Max(l1 / l0, l0 / System.Math.Max(l1, 1e-6f));
                    if (r > 1.5f && System.Math.Abs(l1 - l0) > 0.05f) bad++;
                    if (r > maxR) maxR = r;
                }
            cursor += count;
        }
        if (bad == 0 && unres == 0) return null;
        return $"bad={bad}/{edges} maxRatio={maxR:0.0} unresolvedBones={unres}/{smr.m_Bones?.Length} v={n}";
    }
}

public partial class Main
{
}

public partial class Main
{
}

public partial class Main
{
}

public partial class Main
{

}
