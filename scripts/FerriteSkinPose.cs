using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System;
using System.Collections.Generic;

namespace RustBuild;

// Rigged meshes on a Ferrite client, posed as Unity's SkinnedPoseMesh does.
// A SkinnedMeshRenderer's mesh is stored in its bind space. Unity (SkinnedBake.cs) moves every vertex by its bones as
// the prefab places them: inverse(renderer) * bone * bindpose. Without that a rigged gun (w_ak47_rigged: its bind space is
// the FBX's, turned a quarter turn from the prefab's bones) came out sideways in the hand on Ferrite. Here the same on the
// cooked prefab: bone and renderer transforms from the cooked hierarchy, bind poses and weights from the render mesh.
// Everything is in Godot space (z mirrored); the mirror is a conjugation, so the product is the same as Unity's.
public partial class Main
{
    readonly Dictionary<(AssetGuid, long, int), ArrayMesh> _fSkinPose = new();

    /// <summary>The renderer's mesh posed by its bones (cached); <paramref name="plain"/> when the bones sit at the bind pose
    /// or anything is missing.</summary>
    unsafe ArrayMesh FerriteSkinnedPoseMesh(CookedAsset ca, int goIndex, int rendererObj, AssetGuid meshGuid, long meshFileId, ArrayMesh plain)
    {
        try
        {
            var rf = ca.FieldsOf(rendererObj);
            if (!rf.TryGet("m_Bones"u8, out var bl) || !bl.TryGetBlock(out var blk) || blk.Count == 0) return plain;
            if (!_ferrite.TryFindById(RenderMeshFormat.Id(new AssetId(meshGuid, meshFileId)), out var rp, out int re)) return plain;
            byte[] rb = _ferrite.ReadBlob(rp, re);
            if (rb == null) return plain;
            using var pin = _ferrite.Pin(rb);
            if (!CookedRenderMesh.TryOpen(pin.Pointer, pin.Length, out CookedRenderMesh m)) return plain;
            var rbones = m.Bones;
            int nb = Math.Min(blk.Count, rbones.Length);
            if (nb == 0) return plain;
            var inv = FerriteGodotWorld(ca, goIndex).AffineInverse();
            var mats = new Transform3D[blk.Count];
            bool posed = false;
            int hash = 17;
            for (int b = 0; b < blk.Count; b++)
            {
                mats[b] = Transform3D.Identity;
                if (b >= nb) continue;
                int xf = FerriteRefObject(ca, blk[b]);
                if (xf < 0 || xf >= ca.ObjectCount) continue;
                int owner = ca.Object(xf).Owner;
                if (owner < 0) continue;
                mats[b] = inv * FerriteGodotWorld(ca, owner) * FerriteBind(rbones[b]);   // FerritePlay.cs
                if (!mats[b].IsEqualApprox(Transform3D.Identity)) posed = true;
                hash = hash * 31 + mats[b].GetHashCode();
            }
            if (!posed) return plain;
            var key = (meshGuid, meshFileId, hash);
            lock (_fSkinPose) if (_fSkinPose.TryGetValue(key, out var have)) return have;
            var sk = FerriteReadSkin(meshGuid, meshFileId);
            if (sk == null) return plain;
            var am = FerriteSkinMesh(sk, mats);
            if (am.GetSurfaceCount() != plain.GetSurfaceCount()) return plain;   // (material slots must line up with the plain mesh)
            lock (_fSkinPose) _fSkinPose[key] = am;
            return am;
        }
        catch (Exception ex) { GD.Print($"[ferrite] skinned pose {meshGuid}: {ex.Message}"); return plain; }
    }

    /// <summary>The object a cooked reference points at in the same asset, or -1.</summary>
    static int FerriteRefObject(CookedAsset ca, CookedValueRef v)
    {
        if (v.Kind == CookedValueKind.LocalRef) return v.LocalObject >= 0 && v.LocalObject < ca.ObjectCount ? v.LocalObject : -1;
        if (v.Kind != CookedValueKind.Ref || !v.TryGetReference(out long fid, out var g, out _) || !g.IsEmpty) return -1;
        return ca.TryFindObject(fid, out int o) ? o : -1;
    }

    /// <summary>A GameObject's transform relative to the top of its cooked hierarchy, in Godot space.</summary>
    static Transform3D FerriteGodotWorld(CookedAsset ca, int goIndex)
    {
        var m = Transform3D.Identity;
        for (int g = goIndex, guard = 0; g >= 0 && guard < 256; g = ca.Object(g).Parent, guard++)
        {
            int xf = -1;
            foreach (int co in ca.ComponentsOf(g)) if ((ca.Object(co).Flags & CookedObjectFlags.Transform) != 0) { xf = co; break; }
            if (xf < 0) continue;
            var tf = ca.FieldsOf(xf);
            Vector3 pos = Vector3.Zero, scl = Vector3.One; Quaternion q = Quaternion.Identity;
            if (tf.TryGet("m_LocalPosition"u8, out var pv)) FerriteVec3(pv, out pos);
            if (tf.TryGet("m_LocalRotation"u8, out var rv)) FerriteQuat(rv, out q);
            if (tf.TryGet("m_LocalScale"u8, out var sv)) FerriteVec3(sv, out scl);
            var basis = new Basis(new Quaternion(-q.X, -q.Y, q.Z, q.W));
            if (scl != Vector3.One) basis = basis.ScaledLocal(scl);
            m = new Transform3D(basis, new Vector3(pos.X, pos.Y, -pos.Z)) * m;
        }
        return m;
    }
}
