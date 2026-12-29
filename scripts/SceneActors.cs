using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using RustBuild.Scene;
using Quaternion = Godot.Quaternion;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Scene Creator (SceneCreator.cs): what a body of a cut scene can do besides walking: any of the game's player animations over it, a hand led to a place, a bone turned.
public partial class Main
{
    readonly record struct ScePose(HumanClip Clip, float T, float W, bool Full);
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<AnimAvatar, List<ScePose>> _scePoses = new(); readonly HumanPose _scePose = new();
    readonly Dictionary<string, HumanClip> _sceClips = new(StringComparer.Ordinal);   // null: these Rust files have no such animation

    /// <summary>Looks animations up by name, all at once (reading them one by one goes through all files every time).</summary>
    void SceClipsRead(IEnumerable<string> names)
    {
        if (bundles == null || !HumanAnimReady()) return; var want = names.Where(n => !string.IsNullOrEmpty(n) && !_sceClips.ContainsKey(n)).ToHashSet(); foreach (var n in want.ToList()) if (HumClip(n) is { } h) { _sceClips[n] = h; want.Remove(n); } if (want.Count == 0) return; ulong t0 = Time.GetTicksMsec();
        try
        {
            if (FerriteReady) foreach (var (n, c) in FaRead(want, true)) { if (want.Contains(n)) _sceClips[n] = HumanClip.FromBones(n, c.Length, c.Loop, c.Tracks, _humAv, Crc32); }
            else foreach (var (n, r) in bundles.FindByName(AssetStudio.ClassIDType.AnimationClip, want)) { var hc = HumanClip.Parse(r.sf.assetsManager.LoadObjectByPathID(r.sf, r.pathID).ToType()); if (hc != null && hc.Fits(_humAv)) _sceClips[n] = hc; }
        }
        catch (Exception e) { GD.PrintErr("[scene] animations: " + e.Message); }
        var not = want.Where(n => !_sceClips.ContainsKey(n)).ToList(); foreach (var n in not) _sceClips[n] = null; GD.Print($"[scene] {want.Count - not.Count} animations in {Time.GetTicksMsec() - t0} ms{(not.Count > 0 ? ", not there: " + string.Join(", ", not) : "")}");
    }
    HumanClip SceClip(string name) => name != null && _sceClips.TryGetValue(name, out var c) ? c : null;

    // AnimAvatarTick hook, before the pose goes to the skeleton
    void ScePoseOverlay(AnimAvatar a)
    {
        if (!_scePoses.TryGetValue(a, out var l)) return;
        foreach (var p in l)
        {
            if (p.Clip == null || p.W < 0.001f) continue; _scePose.Begin(); _scePose.Add(p.Clip, Mathf.Clamp(p.T, 0f, Mathf.Max(0f, p.Clip.Length - 1e-3f)), 1f); _scePose.End();
            if (_humAv?.Bones == true) { a.Pose.BlendBones(_scePose, p.W, p.Full ? null : _humAv.Upper); continue; }
            var M = a.Pose.M; var O = _scePose.M; for (int i = 0; i < M.Length; i++) if (p.Full || i <= 20 || i >= 37) M[i] += (O[i] - M[i]) * p.W;
            if (p.Full) { a.Pose.RootT = System.Numerics.Vector3.Lerp(a.Pose.RootT, _scePose.RootT, p.W); a.Pose.RootQ = System.Numerics.Quaternion.Slerp(a.Pose.RootQ, _scePose.RootQ, p.W); }
            a.Pose.BlendBones(_scePose, p.W, p.Full ? null : SceUpper());   // (what a humanoid clip moves besides the body: the bone the gun hangs on)
        }
    }
    HashSet<uint> _sceUpper; HashSet<uint> SceUpper() { if (_sceUpper != null) return _sceUpper; _sceUpper = new(); foreach (var kv in _humAv.ByHash) if (_humAv.Path[kv.Value].Contains("spine", StringComparison.Ordinal)) _sceUpper.Add(kv.Key); return _sceUpper; }

    static Transform3D? SceBone(AnimAvatar a, string bone)
    {
        if (a?.Skel == null || !IsInstanceValid(a.Skel) || !a.Skel.IsInsideTree()) return null; int b = a.Skel.FindBone(bone); if (b < 0) return null; return a.Skel.GlobalTransform * a.Skel.GetBoneGlobalPose(b);
    }
    /// <summary>Turns a bone (and all that hangs on it) about an axis of the world.</summary>
    static void SceBend(Skeleton3D sk, string bone, Vector3 axis, float angle) { int b = sk.FindBone(bone); if (b < 0) return; var x = (sk.GlobalBasis.Inverse() * axis).Normalized(); if (x.LengthSquared() > 0.5f) LookRotateBone(sk, b, new Quaternion(x, angle), Quaternion.Identity); }

    /// <summary>An arm reaches for a point of the world: the elbow stays on the side it is.</summary>
    static void SceReach(Skeleton3D sk, string upper, string fore, string hand, Vector3 to, float w)
    {
        int u = sk.FindBone(upper), f = sk.FindBone(fore), h = sk.FindBone(hand); if (u < 0 || f < 0 || h < 0 || w <= 0f) return; var target = sk.GlobalTransform.AffineInverse() * to;
        Vector3 pu = sk.GetBoneGlobalPose(u).Origin, pf = sk.GetBoneGlobalPose(f).Origin, ph = sk.GetBoneGlobalPose(h).Origin; float l1 = (pf - pu).Length(), l2 = (ph - pf).Length(), dist = (target - pu).Length(); if (l1 < 1e-4f || l2 < 1e-4f || dist < 1e-4f) return;
        float d = Mathf.Clamp(dist, Mathf.Abs(l1 - l2) + 1e-3f, l1 + l2 - 2e-3f); var dir = (target - pu) / dist; float ca = Mathf.Clamp((l1 * l1 + d * d - l2 * l2) / (2f * l1 * d), -1f, 1f), sa = Mathf.Sqrt(1f - ca * ca); var bend = (pf - pu) - dir * (pf - pu).Dot(dir); bend = bend.LengthSquared() > 1e-8f ? bend.Normalized() : Vector3.Down;
        void Turn(int bone, Vector3 from, Vector3 into) { if (from.Dot(into) is > 0.99999f or < -0.999f) return; LookRotateBone(sk, bone, Quaternion.Identity.Slerp(new Quaternion(from, into), w), Quaternion.Identity); }
        Turn(u, (pf - pu).Normalized(), (dir * ca + bend * sa).Normalized()); pf = sk.GetBoneGlobalPose(f).Origin; ph = sk.GetBoneGlobalPose(h).Origin; Turn(f, (ph - pf).Normalized(), (pu + dir * d - pf).Normalized());
    }
    static readonly string[] SceFingers = { "index1", "index2", "index3", "middle1", "middle2", "middle3", "ring1", "ring2", "ring3", "little1", "little2", "little3", "thumb2", "thumb3" };
    static void SceFist(Skeleton3D sk, bool right, float w)
    {
        string s = right ? "r_" : "l_"; int B(string n) => sk.FindBone(s + n); Vector3 P(int b) => sk.GetBoneGlobalPose(b).Origin; int hand = B("hand"), i1 = B("index1"), l1 = B("little1"), m1 = B("middle1"), m3 = B("middle3"); if (hand < 0 || i1 < 0 || l1 < 0 || m1 < 0 || m3 < 0) return;
        Vector3 across = (P(i1) - P(l1)).Normalized(), along = (P(m1) - P(hand)).Normalized(), palm = across.Cross(along); if (palm.Dot(P(m3) - P(m1)) < 0) palm = -palm; var axis = along.Cross(palm).Normalized(); if (axis.LengthSquared() < 0.5f) return;
        foreach (var n in SceFingers) if (B(n) is >= 0 and var b) LookRotateBone(sk, b, new Quaternion(axis, (n.StartsWith("thumb") ? 0.5f : 1.1f) * w), Quaternion.Identity);
    }

    /// <summary>How somebody holds this item, at ease and aiming (the game's own animations; null: like anything small).</summary>
    static (string idle, string aim) SceHold(string gun) => gun switch
    {
        "" or null => (null, null), "rifle.ak" => ("3p_ak47_idle", "3p_ak47_idle_aim"), "rifle.bolt" or "rifle.l96" => ("3p_bolt_rifle_idle", "3p_bolt_rifle_aim"), "smg.mp5" => ("3p_mp5_idle", "3p_mp5_aim"), "smg.thompson" or "smg.2" or "smg.uzi" => ("3p_smg_idle", "3p_smg_idle_aim"), "t1_smg" => ("3p_t1_smg_idle", "3p_t1_smg_idle_aim"), "lmg.m249" or "hmlmg" or "minigun" => ("3p_m249_idle", "3p_m249_aim"),
        "shotgun.m4" => ("3p_m4_shotgun_idle", "3p_m4_shotgun_aim"), "krieg.shotgun" => ("3p_krieg_shotgun_idle", "3p_krieg_shotgun_idle_aim"), "bow.hunting" => ("3p_bow_idle", "3p_bow_idle"), "bow.compound" => ("3p_compound_bow_idle", "3p_compound_bow_idle"), "crossbow" => ("3p_crsbow_idle", "3p_crossbow_bowless_aim"), "minicrossbow" => ("3p_minicrossbow_idle", "3p_minicrossbow_idle_aim"),
        _ when gun.StartsWith("pistol") || gun.StartsWith("revolver") => ("3p_pose_pistol_idle", "3p_pose_pistol_aim"), _ when gun.StartsWith("shotgun") || gun == "blunderbuss" => ("3p_pose_shotgun_idle", "3p_pose_shotgun_aim"), _ when gun.StartsWith("rifle") || gun.Contains("launcher") => ("3p_pose_rifle_idle", "3p_pose_rifle_aim"), _ => (null, null),
    };
    static float SceEvery(string gun) => gun switch { "rifle.ak" or "rifle.lr300" => 0.13f, "lmg.m249" or "smg.mp5" or "smg.2" or "t1_smg" or "smg.uzi" => 0.1f, "minigun" => 0.05f, "smg.thompson" or "hmlmg" => 0.13f, "rifle.semiauto" or "rifle.sks" or "rifle.m39" => 0.2f, "rifle.bolt" or "rifle.l96" => 1.7f, _ when gun.Contains("shotgun") => 0.8f, _ when gun.StartsWith("pistol") || gun.StartsWith("revolver") => 0.25f, _ when gun.Contains("bow") => 1.5f, _ when gun.Contains("rocket") => 3f, _ => 0.16f };
}
