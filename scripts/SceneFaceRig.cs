// Copied from Rust Royale (render/RW_Face.cs), so a face in the Scene Creator is the one the game shows: change it there.
// A player's face that moves: Rust's head has bones for the jaw, the eyes and the upper lids and nothing for the lips, the cheeks and the
// brows. Those get shapes of their own here, worked out from where the eyes and the mouth of that head are, and the same ones go over its
// brows, lashes and beard, so they stay on the skin. The numbers of a face: SceneFace.cs.
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using FP = RustBuild.Scene.SceneFace;

namespace RustBuild;

public partial class Main
{
    /// <summary>The parts of a face that are shapes of the mesh (the others are bones).</summary>
    static readonly int[] FaceShapeParts = { FP.Wide, FP.Round, FP.Press, FP.Tuck, FP.LipUp, FP.LipDown, FP.SmileL, FP.SmileR, FP.Frown, FP.BrowUpL, FP.BrowUpR, FP.BrowDown, FP.BrowSad, FP.Squint, FP.Sneer };

    sealed class FaceRig
    {
        public Skeleton3D Sk; public readonly List<MeshInstance3D> Parts = new(); public int Jaw, EyeL, EyeR, LidL, LidR, Head; public Quaternion JawRest, LidLRest, LidRRest, EyeLRest, EyeRRest; public Vector3 X, Y, Z; public readonly float[] Sent = Enumerable.Repeat(-9f, FP.Count).ToArray();
    }
    /// <summary>Where the features of a head are, at rest, in its mesh's own metres.</summary>
    struct FaceMarks { public Vector3 EyeL, EyeR, Mouth; public float Corner, K; public string Key; }

    readonly Dictionary<ulong, FaceRig> _faces = new(); readonly Dictionary<string, ArrayMesh> _faceMeshes = new(); readonly Dictionary<ulong, FaceMarks> _faceMarks = new();

    /// <summary>Has this avatar a face to move (a helmet or a mask that takes the head away: no)?</summary>
    bool SceHasFace(AnimAvatar a) => FaceOf(a) is { Parts.Count: > 0 };

    /// <summary>The numbers of a face (SceneFace.Count of them) put on, and the way the eyes look (radians to the right and up, against the head). After AnimAvatarTick, which starts from the clip again.</summary>
    bool SceFace(AnimAvatar av, float[] v, float eyeYaw = 0f, float eyePitch = 0f, float blinkL = 0f, float blinkR = 0f)
    {
        if (v == null || v.Length < FP.Count || FaceOf(av) is not { } f) return false; var sk = f.Sk;
        Quaternion Turn(Vector3 axis, float a) => new(axis, a);
        if (f.Jaw >= 0) sk.SetBonePoseRotation(f.Jaw, (Turn(f.X, -Mathf.Clamp(v[FP.Jaw], -0.1f, 1.3f) * 0.33f) * Turn(f.Y, Mathf.Clamp(v[FP.JawSide], -1f, 1f) * 0.07f) * f.JawRest).Normalized());
        var gaze = Turn(f.Y, -Mathf.Clamp(eyeYaw, -0.6f, 0.6f)) * Turn(f.X, Mathf.Clamp(eyePitch, -0.42f, 0.36f));
        // (the lids hang on the eyes: they follow them up and down, not sideways)
        void Eye(int eye, int lid, Quaternion eyeRest, Quaternion lidRest, float blink)
        {
            if (eye < 0) return; var e = gaze * eyeRest; sk.SetBonePoseRotation(eye, e.Normalized()); if (lid < 0) return;
            float shut = Mathf.Clamp(Mathf.Max(v[FP.Lids], blink), -1f, 1f); float down = shut >= 0 ? shut * 0.85f : shut * 0.2f;
            var want = Turn(f.X, Mathf.Clamp(eyePitch, -0.42f, 0.36f) * 0.55f * (1f - Mathf.Max(0f, shut)) - down); sk.SetBonePoseRotation(lid, (e.Inverse() * want * eyeRest * lidRest).Normalized());
        }
        Eye(f.EyeL, f.LidL, f.EyeLRest, f.LidLRest, blinkL); Eye(f.EyeR, f.LidR, f.EyeRRest, f.LidRRest, blinkR);
        for (int i = 0; i < FaceShapeParts.Length; i++)
        {
            int p = FaceShapeParts[i]; float w = Mathf.Clamp(v[p], -1f, 1.6f); if (Mathf.Abs(w - f.Sent[p]) < 0.002f) continue; f.Sent[p] = w;
            foreach (var mi in f.Parts) if (GodotObject.IsInstanceValid(mi)) mi.SetBlendShapeValue(i, w);
        }
        return true;
    }

    FaceRig FaceOf(AnimAvatar av)
    {
        if (av?.Root is not { } root || !GodotObject.IsInstanceValid(root) || av.Skel is not { } sk || !GodotObject.IsInstanceValid(sk)) return null; ulong id = root.GetInstanceId(); if (_faces.TryGetValue(id, out var f)) return f;
        if (_faces.Count > 64) foreach (var k in _faces.Keys.Where(k => !GodotObject.IsInstanceIdValid(k)).ToList()) _faces.Remove(k);
        f = new FaceRig { Sk = sk, Head = sk.FindBone("head"), Jaw = sk.FindBone("jaw"), EyeL = sk.FindBone("l_eye"), EyeR = sk.FindBone("r_eye"), LidL = sk.FindBone("l_eyelid"), LidR = sk.FindBone("r_eyelid") }; _faces[id] = f;
        if (f.Head < 0 || f.EyeL < 0 || f.EyeR < 0) { f.Jaw = f.EyeL = f.EyeR = -1; return f; }
        Quaternion R(int b) => b < 0 ? Quaternion.Identity : sk.GetBoneRest(b).Basis.Orthonormalized().GetRotationQuaternion();
        f.JawRest = R(f.Jaw); f.EyeLRest = R(f.EyeL); f.EyeRRest = R(f.EyeR); f.LidLRest = R(f.LidL); f.LidRRest = R(f.LidR); var inv = sk.GetBoneGlobalRest(f.Head).Basis.Orthonormalized().Inverse(); f.X = (inv * Vector3.Right).Normalized(); f.Y = (inv * Vector3.Up).Normalized(); f.Z = (inv * Vector3.Back).Normalized();
        var mine = root.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Where(m => m.HasMeta("face") && m.Skin != null && m.Mesh is ArrayMesh).ToList(); FaceMarks? marks = null;
        foreach (var mi in mine) if (FaceMarksOf(sk, mi, f) is { } mk) { marks = mk; break; } if (marks is not { } at) return f;
        foreach (var mi in mine) if (FaceMesh(sk, mi, at) is { } am) { var mats = Enumerable.Range(0, mi.Mesh.GetSurfaceCount()).Select(s => mi.GetSurfaceOverrideMaterial(s)).ToArray(); mi.Mesh = am; for (int s = 0; s < mats.Length; s++) mi.SetSurfaceOverrideMaterial(s, mats[s]); f.Parts.Add(mi); }
        return f;
    }

    static (int[] bones, float[] w, int per, string[] names) FaceWeights(Skeleton3D sk, MeshInstance3D mi, Godot.Collections.Array ar, int n)
    {
        var b = ar[(int)Mesh.ArrayType.Bones].AsInt32Array(); var w = ar[(int)Mesh.ArrayType.Weights].AsFloat32Array(); var names = Enumerable.Range(0, mi.Skin.GetBindCount()).Select(i => mi.Skin.GetBindBone(i) is >= 0 and var q ? sk.GetBoneName(q) : mi.Skin.GetBindName(i).ToString()).ToArray(); return (b, w, n > 0 ? b.Length / n : 0, names);
    }
    static float[] FaceWeightOf((int[] bones, float[] w, int per, string[] names) k, int n, Func<string, bool> which) { var yes = k.names.Select(which).ToArray(); var o = new float[n]; for (int i = 0; i < n; i++) for (int j = 0; j < k.per; j++) { int b = k.bones[i * k.per + j]; if (b < yes.Length && yes[b]) o[i] += k.w[i * k.per + j]; } return o; }

    /// <summary>Finds the mouth in a head: where the skin the jaw carries meets the skin it does not, at the front.</summary>
    FaceMarks? FaceMarksOf(Skeleton3D sk, MeshInstance3D mi, FaceRig f)
    {
        var am = (ArrayMesh)mi.Mesh; ulong id = am.GetInstanceId(); if (_faceMarks.TryGetValue(id, out var known)) return known.Key == null ? null : known; _faceMarks[id] = default; if (f.Jaw < 0) return null;
        Vector3 el = sk.GetBoneGlobalRest(f.EyeL).Origin, er = sk.GetBoneGlobalRest(f.EyeR).Origin; float half = Mathf.Abs(er.X - el.X) / 2f, k = half / 0.0334f; if (half < 0.01f) return null; float mx = (el.X + er.X) / 2f;
        for (int s = 0; s < am.GetSurfaceCount(); s++)
        {
            var ar = am.SurfaceGetArrays(s); var v = ar[(int)Mesh.ArrayType.Vertex].AsVector3Array(); if (v.Length < 800) continue; var wk = FaceWeights(sk, mi, ar, v.Length); var jaw = FaceWeightOf(wk, v.Length, x => x == "jaw"); var head = FaceWeightOf(wk, v.Length, x => x == "head");
            float front = v.Where(p => Mathf.Abs(p.X - mx) < half * 0.4f && p.Y < el.Y - half * 1.2f && p.Y > el.Y - half * 3.2f).Select(p => p.Z).DefaultIfEmpty(0).Min(); if (front == 0) continue;
            float seam = -9, z = 0; for (int i = 0; i < v.Length; i++) if (Mathf.Abs(v[i].X - mx) < 0.012f * k && jaw[i] > 0.5f && v[i].Z < front + 0.022f * k && v[i].Y > seam) { seam = v[i].Y; z = v[i].Z; } if (seam < 0) continue; if (head.Count(h => h > 0.5f) < 500) continue;
            // its corners: the outermost place where the two still lie side by side
            float corner = half * 0.8f; var near = Enumerable.Range(0, v.Length).Where(i => Mathf.Abs(v[i].Y - seam) < 0.007f * k && v[i].Z < front + 0.045f * k && Mathf.Abs(v[i].X - mx) < half * 1.25f).ToArray(); float best = 0;
            foreach (int i in near) if (jaw[i] > 0.38f) foreach (int j in near) if (jaw[i] - jaw[j] > 0.28f && v[i].DistanceTo(v[j]) < 0.0045f * k && Mathf.Abs(v[i].X - mx) is var c && c > best) best = c; if (best > half * 0.5f && best < half * 1.15f) corner = best;
            var mk = new FaceMarks { EyeL = el, EyeR = er, Mouth = new Vector3(mx, seam, z), Corner = corner, K = k, Key = am.ResourceName + "/" + id }; GD.Print($"[face] {am.ResourceName}: mouth at {mk.Mouth}, {corner * 2000f:0} mm wide, eyes {half * 2000f:0} mm apart"); return _faceMarks[id] = mk;
        }
        return null;
    }

    /// <summary>The same mesh with the shapes of a face.</summary>
    ArrayMesh FaceMesh(Skeleton3D sk, MeshInstance3D mi, FaceMarks at)
    {
        var from = (ArrayMesh)mi.Mesh; string key = from.GetInstanceId() + ">" + at.Key; if (_faceMeshes.TryGetValue(key, out var have) && GodotObject.IsInstanceValid(have)) return have;
        var am = new ArrayMesh { ResourceName = from.ResourceName, BlendShapeMode = Mesh.BlendShapeMode.Normalized }; foreach (int p in FaceShapeParts) am.AddBlendShape(FP.Parts[p]); foreach (var m in from.GetMetaList()) am.SetMeta(m, from.GetMeta(m));
        for (int s = 0; s < from.GetSurfaceCount(); s++)
        {
            var ar = from.SurfaceGetArrays(s); var v = ar[(int)Mesh.ArrayType.Vertex].AsVector3Array(); var n = ar[(int)Mesh.ArrayType.Normal].AsVector3Array(); var ix = ar[(int)Mesh.ArrayType.Index].AsInt32Array(); var tan = ar[(int)Mesh.ArrayType.Tangent].AsFloat32Array(); if (n.Length != v.Length) { n = new Vector3[v.Length]; Array.Fill(n, Vector3.Forward); }
            var wk = FaceWeights(sk, mi, ar, v.Length); var jaw = FaceWeightOf(wk, v.Length, x => x == "jaw"); var eye = FaceWeightOf(wk, v.Length, x => x is "l_eye" or "r_eye"); var lid = FaceWeightOf(wk, v.Length, x => x is "l_eyelid" or "r_eyelid");
            string mat = (mi.GetActiveMaterial(s)?.ResourceName ?? "").ToLowerInvariant(); bool stiff = mat.Contains("mouth") || mat.Contains("teeth") || eye.Count(e => e > 0.5f) > v.Length / 2; var smooth = FaceNormals(v, ix); var shapes = new Godot.Collections.Array<Godot.Collections.Array>();
            foreach (int p in FaceShapeParts)
            {
                var q = (Vector3[])v.Clone(); var nn = (Vector3[])n.Clone(); if (!stiff)
                {
                    bool any = false; for (int i = 0; i < v.Length; i++) { var d = FaceMove(p, v[i], jaw[i], at) * (1f - Mathf.Min(1f, eye[i])); if (d.LengthSquared() < 1e-12f) continue; q[i] += d; any = true; }
                    if (any) { var now = FaceNormals(q, ix); for (int i = 0; i < v.Length; i++) if (q[i] != v[i] || now[i] != smooth[i]) { var axis = smooth[i].Cross(now[i]); float l = axis.Length(); if (l > 1e-5f) nn[i] = n[i].Rotated(axis / l, Mathf.Min(0.6f, Mathf.Atan2(l, smooth[i].Dot(now[i])))).Normalized(); } }
                }
                var sh = new Godot.Collections.Array(); sh.Resize((int)Mesh.ArrayType.Max); sh[(int)Mesh.ArrayType.Vertex] = q; sh[(int)Mesh.ArrayType.Normal] = nn; if (tan.Length > 0) sh[(int)Mesh.ArrayType.Tangent] = tan; shapes.Add(sh);
            }
            am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, ar, shapes); am.SurfaceSetMaterial(s, from.SurfaceGetMaterial(s));
        }
        return _faceMeshes[key] = am;
    }

    /// <summary>Normals out of the triangles, the same at vertices that lie on one another (the seams of the texture).</summary>
    static Vector3[] FaceNormals(Vector3[] v, int[] ix)
    {
        var sum = new Dictionary<(int, int, int), Vector3>(); (int, int, int) K(Vector3 p) => ((int)MathF.Round(p.X * 40000f), (int)MathF.Round(p.Y * 40000f), (int)MathF.Round(p.Z * 40000f));
        for (int i = 0; i + 2 < ix.Length; i += 3) { var c = (v[ix[i + 1]] - v[ix[i]]).Cross(v[ix[i + 2]] - v[ix[i]]); for (int j = 0; j < 3; j++) { var k = K(v[ix[i + j]]); sum[k] = sum.GetValueOrDefault(k) + c; } }
        return v.Select(p => sum.TryGetValue(K(p), out var s) && s.LengthSquared() > 1e-16f ? s.Normalized() : Vector3.Up).ToArray();
    }

    /// <summary>How far a part of a face at its fullest moves the skin at p (the head looks along -Z, its right is +X). jaw: how much of it the jaw carries (the lower lip: all of it).</summary>
    static Vector3 FaceMove(int part, Vector3 p, float jaw, FaceMarks m)
    {
        float k = m.K, mm = 0.001f * k; float G(float d, float r) => MathF.Exp(-(d * d) / (r * r)); static float Smooth(float a, float b, float x) => Mathf.SmoothStep(0f, 1f, Mathf.Clamp((x - a) / (b - a), 0f, 1f));
        float eyeY = (m.EyeL.Y + m.EyeR.Y) / 2f, half = MathF.Abs(m.EyeR.X - m.EyeL.X) / 2f; if (p.Z > m.EyeL.Z + 45f * mm || p.Y > eyeY + 75f * mm || p.Y < m.Mouth.Y - 60f * mm) return Vector3.Zero; float face = 1f - Smooth(m.EyeL.Z + 15f * mm, m.EyeL.Z + 45f * mm, p.Z);
        float x = p.X - m.Mouth.X, y = p.Y - m.Mouth.Y, ax = MathF.Abs(x), sx = MathF.Sign(x), c = m.Corner, u = MathF.Min(1f, ax / c), past = MathF.Max(0f, ax - c); bool lower = jaw > 0.5f || jaw > 0.12f && y < -1f * mm || y < -9f * mm;
        float lips = G(y, 15f * mm) * G(past, 14f * mm) * face, tight = G(y, 9f * mm) * G(past, 9f * mm) * face;
        switch (part)
        {
            case FP.Wide: return new Vector3(x * 0.17f * G(past, 20f * mm), (lower ? -0.8f : 0.8f) * mm * (1f - u), 2.2f * mm * u * u) * lips;
            case FP.Round: return new Vector3(-x * 0.40f * (0.5f + 0.5f * u), (lower ? -1.2f : 1.2f) * mm * (1f - u), -6.5f * mm * (1f - 0.35f * u * u)) * lips;
            case FP.Press: return new Vector3(0, (lower ? 1.6f : -1.0f) * mm - Mathf.Clamp(y, -6f * mm, 6f * mm) * 0.22f, 2.4f * mm) * tight;
            case FP.Tuck: return lower ? new Vector3(0, 3.4f * mm, 4.2f * mm) * (tight * (1f - 0.6f * u)) : Vector3.Zero;
            case FP.LipUp: return lower ? Vector3.Zero : new Vector3(0, 5f * mm * (0.55f + 0.45f * G(ax - 9f * mm, 9f * mm)), 1.2f * mm) * (G(y - 3f * mm, 13f * mm) * G(past, 8f * mm) * (1f - 0.75f * u * u) * face);
            case FP.LipDown: return lower ? new Vector3(0, -5f * mm, 0.8f * mm) * (G(y + 3f * mm, 13f * mm) * G(past, 8f * mm) * (1f - 0.7f * u * u) * face) : Vector3.Zero;
            case FP.SmileL or FP.SmileR:
            {
                float side = part == FP.SmileR ? Smooth(-0.15f * c, 0.3f * c, x) : Smooth(-0.15f * c, 0.3f * c, -x); if (side <= 0f) return Vector3.Zero;
                float up = u * u, near = G(y - 2f * mm * up, 17f * mm) * G(past, 17f * mm); var lip = new Vector3(sx * 6.5f * mm * u, 6.5f * mm * up, 3.6f * mm * up) * near;
                float cheek = G(ax - half * 1.12f, 17f * mm) * G(p.Y - (m.Mouth.Y + (eyeY - m.Mouth.Y) * 0.52f), 17f * mm); return (lip + new Vector3(sx * 1.4f * mm, 4.2f * mm, -2.6f * mm) * cheek) * (side * face);
            }
            case FP.Frown: return new Vector3(sx * 0.8f * mm * u, -6f * mm * u * u + 1.1f * mm * (1f - u), 0.6f * mm * u) * (G(y + 2f * mm, 16f * mm) * G(past, 13f * mm) * face);
            case FP.Sneer: { float wing = G(ax - 15f * mm, 8f * mm) * G(p.Y - (m.Mouth.Y + 26f * mm), 13f * mm), nose = G(x, 13f * mm) * G(p.Y - (eyeY - 6f * mm), 14f * mm); return (new Vector3(sx * 1.3f * mm, 4.2f * mm, 0) * wing + new Vector3(0, 1.6f * mm, 0) * nose + (lower ? Vector3.Zero : new Vector3(0, 2.6f * mm, 0) * (G(y - 4f * mm, 10f * mm) * G(ax - c * 0.6f, 10f * mm)))) * face; }
            case FP.Squint: { float d = eyeY - p.Y, a = G(ax - half, 20f * mm); return new Vector3(0, 3.4f * mm * (Smooth(1.5f * mm, 5f * mm, d) * (1f - Smooth(13f * mm, 27f * mm, d))) - 1.8f * mm * (Smooth(8f * mm, 14f * mm, -d) * (1f - Smooth(20f * mm, 34f * mm, -d))), -0.8f * mm * Smooth(5f * mm, 11f * mm, d) * (1f - Smooth(13f * mm, 27f * mm, d))) * (a * face); }
        }
        // the brows: a band over the eyes that lets go before the lids below and the scalp above
        float h = p.Y - eyeY, band = Smooth(6.5f * mm, 15f * mm, h) * (1f - Smooth(26f * mm, 58f * mm, h)) * (1f - Smooth(half * 1.45f, half * 2.0f, ax)) * face; if (band <= 0f) return Vector3.Zero; float inner = 1f - Smooth(8f * mm, 34f * mm, ax), outer = Smooth(20f * mm, 44f * mm, ax);
        return part switch
        {
            FP.BrowUpL => new Vector3(0, 7f * mm, 0) * (band * Smooth(-6f * mm, 10f * mm, -x)), FP.BrowUpR => new Vector3(0, 7f * mm, 0) * (band * Smooth(-6f * mm, 10f * mm, x)),
            FP.BrowDown => new Vector3(-sx * 3f * mm * inner * Smooth(0f, 6f * mm, ax), -5.6f * mm * (0.35f + 0.65f * inner) + 1.2f * mm * outer, -1.4f * mm * inner) * band,
            FP.BrowSad => new Vector3(-sx * 1.6f * mm * inner * Smooth(0f, 6f * mm, ax), 7f * mm * inner - 2.6f * mm * outer, 0) * band, _ => Vector3.Zero,
        };
    }
}
