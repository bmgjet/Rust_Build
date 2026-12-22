using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Text;
using ASMGo = AssetStudio.GameObject;
using ASM = AssetStudio.Mesh;
using Vector3 = Godot.Vector3;
using Quaternion = Godot.Quaternion;

namespace RustBuild;

// Play mode on a Ferrite client: what Recurse registers from the AssetStudio graph (PlayTagGo: IO entities, doors and their
// animators, computer stations, barricades, environment volumes) comes from the data shim (FerriteShim.cs) here, the
// colliders' own meshes from the packs, and the door clips from Ferrite's baked bone curves (the editor's
// AnimatorController lists them per state; Unity's runtime controller has a flat clip list).
public partial class Main
{
    const int ClAnimator = 95, ClOverrideController = 221, ClController = 91;

    // MonoBehaviour classes PlayTagGo's hooks look for besides IOClassNames and PlayModeDoorsBarricadesKind
    static readonly HashSet<string> FerritePlayClasses = new(StringComparer.Ordinal)
    {
        "ComputerStation", "CCTV_RC", "HarborProximityEntity",
        "EnvironmentVolume", "EnvironmentVolumeTrigger", "TerrainCollisionTrigger", "WaterVisibilityTrigger", "WaterCullingVolume",
    };
    static bool FerritePlayClass(string cls) => cls != null && (IOClassNames.Contains(cls) || FerritePlayClasses.Contains(cls) || PlayModeDoorsBarricadesKind(cls) != 0);

    /// <summary>The shim GameObject of one cooked object (index) of a prefab, components linked; null when it can't be made.</summary>
    ASMGo FShimGoAt(string path, int goIndex)
    {
        if (!FerriteReady || bundles == null || !_ferrite.TryFindPath(path, out var pack, out int entry)) return null;
        var a = FShimAssetOf(pack.Entries[entry].Id.Guid);
        if (a?.Ids == null || goIndex >= a.Ids.Length) return null;
        var go = FShimResolve(a.Ids[goIndex]) as ASMGo;
        go?.EnsureLinks();
        return go;
    }

    // PlayTagGo parity for one built GameObject (FerriteFxFor marked the ones that matter).
    void FerritePlayTag(FerriteBuildFx fx, int goIndex, Node3D host)
    {
        if (!fx.PlayGos.TryGetValue(goIndex, out var go)) return;
        if (go == null) fx.PlayGos[goIndex] = go = FShimGoAt(fx.Path, goIndex);
        if (go == null) { fx.PlayGos.Remove(goIndex); return; }
        PlayIOTagGo(go, host);
        SimTagGo(go, host);
        EnvTagGo(go, host);
        if (go.m_Animator != null) _animHosts.Add((host, go));
    }

    // ---------------------------------------------------------------- collider meshes
    bool ColMeshInShim(PPtr<ASM> p) => p != null && _fShimFile != null && p.TryGetFile(out var sf) && sf == _fShimFile;

    /// <summary>A collider's own mesh on either client (null when it can't be read). <paramref name="owner"/>: also Unity's built-in primitives.</summary>
    ArrayMesh ColMeshOf(PPtr<ASM> p, ASMGo owner = null)
    {
        if (p == null) return null;
        if (ColMeshInShim(p)) return FShimMesh(_fShimFile, p.m_PathID);
        return p.TryGet(out var m) && m != null ? GetArrayMesh(m) : owner != null ? BuiltinMesh(p, owner) : null;
    }

    // ---------------------------------------------------------------- the shim's Animator
    Animator FShimAnimator(CookedBlock fields, long id, long owner)
    {
        var a = FShimNew<Animator>(id, ClassIDType.Animator);
        a.m_GameObject = new PPtr<ASMGo>(0, owner, FShimFile); a.m_Enabled = 1; a.VirtualFill = _fShimFill ??= FShimFill;
        a.m_Controller = new PPtr<RuntimeAnimatorController>(0, fields.TryGet("m_Controller"u8, out var cv) && FerriteTryRef(cv, out var cg, out long cf) ? FShimId(cg, cf) : 0, FShimFile);
        a.m_Avatar = new PPtr<Avatar>(0, fields.TryGet("m_Avatar"u8, out var av) && FerriteTryRef(av, out var ag, out long af) ? FShimId(ag, af) : 0, FShimFile);
        return a;
    }

    // ---------------------------------------------------------------- clips
    static int FerriteObjectByFid(CookedAsset ca, long fid, int classId)
    {
        int byClass = -1;
        for (int o = 0; o < ca.ObjectCount; o++)
        {
            var ob = ca.Object(o);
            if (ob.FileId == fid) return o;
            if (byClass < 0 && ob.ClassId == classId) byClass = o;
        }
        return byClass;
    }

    /// <summary>The clips a shim controller plays (its states' and blend trees' motions, an override controller's swaps
    /// applied), bound to the built nodes by path hash.</summary>
    unsafe List<AnimClip> FerriteControllerClips(long shimId, Dictionary<uint, Node3D> nodes)
    {
        var res = new List<AnimClip>();
        (AssetGuid guid, long fid) key;
        lock (_fShimLock) if (!_fShimKeys.TryGetValue(shimId, out key)) return res;
        var over = new Dictionary<AssetId, AssetId>();
        var motions = new List<AssetId>();
        for (int guard = 0; guard < 4; guard++)
        {
            var pin = FerriteBlobByGuid(key.guid);
            if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return res;
            int o = FerriteObjectByFid(ca, key.fid, ClController);
            if (o < 0) return res;
            var f = ca.FieldsOf(o);
            if (ca.Object(o).ClassId == ClOverrideController)
            {
                if (f.TryGet("m_Clips"u8, out var cl) && cl.TryGetBlock(out var cb))
                    for (int i = 0; i < cb.Count; i++)
                        if (cb[i].TryGetBlock(out var e) && e.TryGet("m_OriginalClip"u8, out var a) && FerriteTryRef(a, out var ag, out long af)
                            && e.TryGet("m_OverrideClip"u8, out var b) && FerriteTryRef(b, out var bg, out long bf))
                            over.TryAdd(new AssetId(ag, af), new AssetId(bg, bf));
                if (!f.TryGet("m_Controller"u8, out var bc) || !FerriteTryRef(bc, out var cg, out long cfid)) return res;
                key = (cg, cfid);
                continue;
            }
            for (int i = 0; i < ca.ObjectCount; i++)
            {
                var fi = ca.FieldsOf(i);
                if (fi.TryGet("m_Motion"u8, out var mv) && FerriteTryRef(mv, out var mg, out long mf)) motions.Add(new AssetId(mg, mf));
                if (fi.TryGet("m_Childs"u8, out var chv) && chv.TryGetBlock(out var chb))
                    for (int k = 0; k < chb.Count; k++)
                        if (chb[k].TryGetBlock(out var ce) && ce.TryGet("m_Motion"u8, out var cm) && FerriteTryRef(cm, out var cmg, out long cmf)) motions.Add(new AssetId(cmg, cmf));
            }
            break;
        }
        var seen = new HashSet<AssetId>();
        foreach (var m0 in motions)
        {
            var m = over.TryGetValue(m0, out var swapped) ? swapped : m0;
            if (!seen.Add(m) || !_ferrite.TryFindById(m, out var pack, out int entry) || _ferrite.KindOf(pack, entry) != CookedKind.Clip) continue;
            var blob = _ferrite.ReadBlob(pack, entry);
            if (blob == null) continue;
            using var pin = _ferrite.Pin(blob);
            if (CookedClip.TryOpen(pin.Pointer, pin.Length, out var cc)) res.Add(FerriteAnimClip(cc, nodes));
        }
        return res;
    }

    // Per-bone curves sampled at the frame rate -> dense columns, single samples -> constants (AnimClip's layout).
    static AnimClip FerriteAnimClip(CookedClip src, Dictionary<uint, Node3D> nodes)
    {
        var clip = new AnimClip { Name = Encoding.UTF8.GetString(src.Name), Start = 0f, Stop = Math.Max(1e-3f, src.Length) };
        var curves = src.Curves; var values = src.Values;
        int dense = 0, consts = 0;
        var use = new List<(int rec, int attr, Node3D node)>();
        for (int i = 0; i < curves.Length; i++)
        {
            ref readonly var cr = ref curves[i];
            if (cr.Form != ClipCurveForm.Samples || cr.Samples < 1) continue;   // keyed scalar curves are animator parameters
            int attr = cr.Target switch { ClipCurveTarget.Position => 1, ClipCurveTarget.Rotation => 2, ClipCurveTarget.Scale => 3, _ => 0 };
            if (attr == 0 || cr.Channels != (attr == 2 ? 4 : 3)) continue;
            if (!nodes.TryGetValue(Crc32(Encoding.UTF8.GetString(src.String(cr.PathOffset, cr.PathLength))), out var node)) continue;
            if (cr.Samples > 1) dense += cr.Channels; else consts += cr.Channels;
            use.Add((i, attr, node));
        }
        int frames = Math.Max(1, src.Frames);
        clip.DenseFrames = dense > 0 ? frames : 0; clip.DenseCurves = clip.DenseCount = dense;
        clip.DenseRate = frames > 1 ? (frames - 1) / clip.Stop : src.FrameRate > 0 ? src.FrameRate : 30f;
        clip.Dense = new float[clip.DenseFrames * dense]; clip.Const = new float[consts];
        int col = 0, ci = 0;
        foreach (var (rec, attr, node) in use)
        {
            ref readonly var cr = ref curves[rec];
            int ch = cr.Channels, n = cr.Samples;
            float V(ReadOnlySpan<float> v, int i) => i < v.Length ? v[i] : 0f;
            if (n > 1)
            {
                for (int f = 0; f < frames; f++)
                {
                    int s = frames <= 1 ? 0 : (int)Math.Round((double)f * (n - 1) / (frames - 1));
                    for (int k = 0; k < ch; k++) clip.Dense[f * dense + col + k] = V(values, cr.ValueIndex + s * ch + k);
                }
                clip.Binds.Add((node, attr, col));
                col += ch;
            }
            else
            {
                for (int k = 0; k < ch; k++) clip.Const[ci + k] = V(values, cr.ValueIndex + k);
                clip.Binds.Add((node, attr, dense + ci));
                ci += ch;
            }
        }
        return clip;
    }

    // ---------------------------------------------------------------- skinned door leaves (DoorSkin.cs)
    /// <summary>A Ferrite rigged mesh: its arrays, bone weights and bind poses, all in Godot space.</summary>
    sealed class FerriteSkin { public FerriteMeshRaw Raw; public float[] Idx, Wgt; public int Di, Dw; public Transform3D[] Bind; }

    unsafe FerriteSkin FerriteReadSkin(AssetGuid guid, long fid)
    {
        if (!_ferrite.TryFindById(RenderMeshFormat.Id(new AssetId(guid, fid)), out var rp, out int re)) return null;
        var rb = _ferrite.ReadBlob(rp, re);
        if (rb == null) return null;
        using var pin = _ferrite.Pin(rb);
        if (!CookedRenderMesh.TryOpen(pin.Pointer, pin.Length, out CookedRenderMesh m)) return null;
        var bones = m.Bones;
        if (bones.Length == 0) return null;
        var sk = new FerriteSkin { Raw = DecodeFerriteRenderMeshRaw(pin), Bind = new Transform3D[bones.Length] };
        if (sk.Raw == null) return null;
        for (int b = 0; b < bones.Length; b++) sk.Bind[b] = FerriteBind(bones[b]);
        int n = sk.Raw.Pos.Length;
        sk.Idx = new float[n * 4]; sk.Wgt = new float[n * 4];
        if (!m.TryGetStream(MeshAttribute.BlendIndices, out var bis)) return null;
        sk.Di = Math.Min(4, (int)bis.Dimension);
        if (!ReadRenderStream(m, in bis, sk.Idx, sk.Di)) return null;
        if (m.TryGetStream(MeshAttribute.BlendWeight, out var bws) && ReadRenderStream(m, in bws, sk.Wgt, Math.Min(4, (int)bws.Dimension))) sk.Dw = Math.Min(4, (int)bws.Dimension);
        return sk;
    }

    static Transform3D FerriteBind(in RenderBone bone)
    {
        var r0 = bone.BindRow0; var r1 = bone.BindRow1; var r2 = bone.BindRow2;
        return ZFlip(new Transform3D(new Basis(new Vector3(r0.X, r1.X, r2.X), new Vector3(r0.Y, r1.Y, r2.Y), new Vector3(r0.Z, r1.Z, r2.Z)), new Vector3(r0.W, r1.W, r2.W)));
    }

    /// <summary>The skin's mesh with every vertex moved by its bones (renderer-space matrices, bind pose included).</summary>
    ArrayMesh FerriteSkinMesh(FerriteSkin sk, Transform3D[] mats)
    {
        var raw = sk.Raw; int n = raw.Pos.Length, di = sk.Di, dw = sk.Dw;
        var pos = new Vector3[n]; var nrm = raw.Nrm != null ? new Vector3[n] : null; var tan = raw.Tan != null ? (float[])raw.Tan.Clone() : null;
        for (int i = 0; i < n; i++)
        {
            float sum = 0f;
            for (int k = 0; k < dw; k++) sum += sk.Wgt[i * dw + k];
            bool rigid = sum <= 0f;   // one bone per vertex: indices only
            Vector3 acc = Vector3.Zero, accN = Vector3.Zero, accT = Vector3.Zero; float ws = 0f;
            var v = raw.Pos[i]; var nv = nrm != null ? raw.Nrm[i] : Vector3.Zero;
            var tv = tan != null ? new Vector3(tan[i * 4], tan[i * 4 + 1], tan[i * 4 + 2]) : Vector3.Zero;
            for (int k = 0; k < Math.Max(1, di); k++)
            {
                float w = rigid ? (k == 0 ? 1f : 0f) : k < dw ? sk.Wgt[i * dw + k] / sum : 0f;
                int bi = k < di ? (int)sk.Idx[i * di + k] : 0;
                if (w <= 0f || bi < 0 || bi >= mats.Length) continue;
                acc += mats[bi] * v * w; accN += mats[bi].Basis * nv * w; accT += mats[bi].Basis * tv * w; ws += w;
            }
            if (ws <= 1e-5f) { acc = v; accN = nv; accT = tv; }
            pos[i] = acc;
            if (nrm != null) nrm[i] = accN.LengthSquared() > 1e-12f ? accN.Normalized() : nv;
            if (tan != null) { var t = accT.LengthSquared() > 1e-12f ? accT.Normalized() : tv; tan[i * 4] = t.X; tan[i * 4 + 1] = t.Y; tan[i * 4 + 2] = t.Z; }
        }
        return BuildFerriteArrayMesh(new FerriteMeshRaw { Pos = pos, Nrm = nrm, Tan = tan, Uv = raw.Uv, Uv2 = raw.Uv2, Col = raw.Col, Subs = raw.Subs, Name = raw.Name + "_posed" });
    }

    // BuildDoorSkins for one shim GameObject: the renderer lists its bones as transform references.
    void FerriteDoorSkin(AnimDoor d, ASMGo g, MeshInstance3D mi, Dictionary<long, Node3D> byTransform)
    {
        foreach (var cp in g.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c) || c.type != ClassIDType.SkinnedMeshRenderer) continue;
            var t = c.ToType();
            if (t?["m_Bones"] is not System.Collections.IList bl || t["m_Mesh"] is not System.Collections.IDictionary mp) return;
            (AssetGuid guid, long fid) key;
            lock (_fShimLock) if (!_fShimKeys.TryGetValue(Convert.ToInt64(mp["m_PathID"]), out key)) return;
            var sk = FerriteReadSkin(key.guid, key.fid);
            if (sk == null) return;
            var bones = new Node3D[Math.Min(bl.Count, sk.Bind.Length)]; int mapped = 0;
            for (int b = 0; b < bones.Length; b++)
                if (bl[b] is System.Collections.IDictionary bp && byTransform.TryGetValue(Convert.ToInt64(bp["m_PathID"]), out var bn)) { bones[b] = bn; mapped++; }
            if (mapped > 0) d.Skins.Add(new DoorSkin { Mi = mi, Ferrite = sk, Bones = bones, Original = mi.Mesh });
            return;
        }
    }
}
