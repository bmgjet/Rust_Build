using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;
using Node = Godot.Node;

namespace RustBuild;

// Skinned door leaves (silo hatch, roll-up doors): the mesh is baked once in its rest pose, so moving the bones does
// nothing. While a door animates it is re-skinned on the CPU from the animated bone nodes:
// v = sum w * Z(inv(rendererNode) * boneNode)Z * bindpose * v   (Unity space; Z = z flip, GetArrayMesh flips back).
public partial class Main
{
    sealed class DoorSkin { public MeshInstance3D Mi; public ASM Mesh; public Node3D[] Bones; public Transform3D[] Bind; public FerriteSkin Ferrite; public Godot.Mesh Original; public ulong LastMs; }

    void BuildDoorSkins(AnimDoor d, List<(GameObject go, Node3D node)> pairs)
    {
        var byTransform = new Dictionary<long, Node3D>();
        foreach (var (g, n) in pairs) if (g.m_Transform != null) byTransform[g.m_Transform.m_PathID] = n;
        foreach (var (g, n) in pairs)
        {
            if (_fShimFile != null && g.assetsFile == _fShimFile) { if (n is MeshInstance3D fm) FerriteDoorSkin(d, g, fm, byTransform); continue; }   // FerritePlay.cs
            var smr = g.m_SkinnedMeshRenderer;
            if (smr == null || n is not MeshInstance3D mi || smr.m_Bones == null || !smr.m_Mesh.TryGet(out var mesh)) continue;
            if (mesh.m_Skin == null || mesh.m_BindPose == null || mesh.m_Vertices == null) continue;
            var bones = new Node3D[smr.m_Bones.Length]; var bind = new Transform3D[bones.Length]; int mapped = 0;
            for (int b = 0; b < bones.Length; b++)
            {
                if (smr.m_Bones[b].TryGet(out UTransform bt) && byTransform.TryGetValue(bt.m_PathID, out var bn)) { bones[b] = bn; mapped++; }
                if (b < mesh.m_BindPose.Length)
                {
                    var bp = mesh.m_BindPose[b];   // AssetStudio Matrix4x4 names are transposed (see SkinnedBake)
                    bind[b] = new Transform3D(new Basis(new Vector3(bp.M00, bp.M01, bp.M02), new Vector3(bp.M10, bp.M11, bp.M12), new Vector3(bp.M20, bp.M21, bp.M22)), new Vector3(bp.M30, bp.M31, bp.M32));
                }
                else bind[b] = Transform3D.Identity;
            }
            if (mapped == 0) continue;
            d.Skins.Add(new DoorSkin { Mi = mi, Mesh = mesh, Bones = bones, Bind = bind, Original = mi.Mesh });
        }
    }

    static readonly Transform3D ZMirror = new(new Basis(new Vector3(1, 0, 0), new Vector3(0, 1, 0), new Vector3(0, 0, -1)), Vector3.Zero);
    static Transform3D ZFlip(Transform3D t) => ZMirror * t * ZMirror;

    void ReskinDoor(AnimDoor d, bool force)
    {
        ulong now = Time.GetTicksMsec();
        foreach (var sk in d.Skins)
        {
            if (!GodotObject.IsInstanceValid(sk.Mi) || (!force && now - sk.LastMs < 33)) continue;
            sk.LastMs = now;
            if (force && !d.Open) { sk.Mi.Mesh = sk.Original; continue; }   // closed again: the baked rest mesh
            var inv = sk.Mi.GlobalTransform.AffineInverse();
            var mats = new Transform3D[sk.Bones.Length];
            if (sk.Ferrite != null)
            {
                for (int b = 0; b < mats.Length; b++)
                    mats[b] = sk.Bones[b] != null && GodotObject.IsInstanceValid(sk.Bones[b]) ? inv * sk.Bones[b].GlobalTransform * sk.Ferrite.Bind[b] : Transform3D.Identity;
                sk.Mi.Mesh = FerriteSkinMesh(sk.Ferrite, mats);
                continue;
            }
            for (int b = 0; b < mats.Length; b++)
                mats[b] = sk.Bones[b] != null && GodotObject.IsInstanceValid(sk.Bones[b]) ? ZFlip(inv * sk.Bones[b].GlobalTransform) * sk.Bind[b] : Transform3D.Identity;
            var mesh = sk.Mesh; int n = mesh.m_VertexCount; var skin = mesh.m_Skin;
            if (skin.Length < n || mesh.m_Vertices.Length < n * 3) continue;
            var pos = new float[n * 3];
            float[] nrm = null; int ns = 0;
            if (mesh.m_Normals != null && mesh.m_Normals.Length >= n * 3) { nrm = new float[n * 3]; ns = mesh.m_Normals.Length / n; }
            for (int i = 0; i < n; i++)
            {
                var v = new Vector3(mesh.m_Vertices[i * 3], mesh.m_Vertices[i * 3 + 1], mesh.m_Vertices[i * 3 + 2]);
                var nv = nrm != null ? new Vector3(mesh.m_Normals[i * ns], mesh.m_Normals[i * ns + 1], mesh.m_Normals[i * ns + 2]) : Vector3.Zero;
                Vector3 acc = Vector3.Zero, accN = Vector3.Zero; float ws = 0f;
                var sw = skin[i];
                bool rigid = sw.weight[0] + sw.weight[1] + sw.weight[2] + sw.weight[3] <= 0f;   // 1 bone per vertex: Unity stores indices only
                for (int k = 0; k < 4; k++)
                {
                    float w = rigid ? (k == 0 ? 1f : 0f) : sw.weight[k]; int bi = sw.boneIndex[k];
                    if (w <= 0f || bi < 0 || bi >= mats.Length) continue;
                    acc += mats[bi] * v * w; accN += mats[bi].Basis * nv * w; ws += w;
                }
                if (ws <= 1e-5f) { acc = v; accN = nv; } else if (Math.Abs(ws - 1f) > 1e-3f) acc /= ws;
                pos[i * 3] = acc.X; pos[i * 3 + 1] = acc.Y; pos[i * 3 + 2] = acc.Z;
                if (nrm != null) { nrm[i * 3] = accN.X; nrm[i * 3 + 1] = accN.Y; nrm[i * 3 + 2] = accN.Z; }
            }
            sk.Mi.Mesh = GetArrayMesh(mesh, pos, nrm);
        }
    }

    // ExitPlayMode hook: skinned door leaves back to their baked rest mesh (ExitPlayMode resets the bone nodes).
    void PlayExtrasExit()
    {
        ElevatorPlayExit();   // ElevatorPlay.cs: cars back at the top
        PlayItemsExit();   // PlayItems.cs
        PlayOverlaysExit();   // PlayOverlays.cs
        foreach (var d in _animDoors.Values)
            foreach (var sk in d.Skins) if (GodotObject.IsInstanceValid(sk.Mi) && sk.Original != null) sk.Mi.Mesh = sk.Original;
        foreach (var d in _animDoors.Values) { d.Open = false; d.Playing = false; }
        _animActive.Clear(); _blockedHosts.Clear(); _playLadder = null; _playTerrainOff = false;
        if (_zipPhysRoot != null) _zipPhysRoot.ProcessMode = ProcessModeEnum.Inherit;
    }

}
