using Godot;
using System.Runtime.CompilerServices;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Player avatars look where the player looks (co-op players, your own third-person body in play mode, demo players).
// Like the game's PlayerModel: the look yaw is spread over the spine, neck and head (turn cascade head → chest → spine,
// head yaw limit 70°), a share of the pitch goes into the spine (SpineHeadLookWeightVertical 0.2), the eyes (EyeController,
// l_eye / r_eye, MaxLookDot 0.8 ≈ 37°) lead the head and take what the head cannot reach. Standing still, the body keeps
// its direction until the head passes the yaw limit, then turns to the look; moving, it faces the look.
// The look comes from the co-op presence the editors already send (camera yaw / pitch; in play mode the player's view),
// interpolated by CoopInterp.cs and smoothed here, so no protocol change was needed.
public partial class Main
{
    const float LookYawLimit = 70f * Mathf.Pi / 180f, LookYawMax = 80f * Mathf.Pi / 180f, LookUp = 55f * Mathf.Pi / 180f, LookDown = 60f * Mathf.Pi / 180f;
    const float LookEyeYaw = 32f * Mathf.Pi / 180f, LookEyeUp = 20f * Mathf.Pi / 180f, LookEyeDown = 25f * Mathf.Pi / 180f;
    // bone, share of the yaw, share of the pitch (each column sums to 1)
    static readonly (string bone, float yaw, float pitch)[] LookChain = { ("spine2", 0.10f, 0f), ("spine3", 0.12f, 0.08f), ("spine4", 0.13f, 0.12f), ("neck", 0.25f, 0.30f), ("head", 0.40f, 0.50f) };

    sealed class LookState
    {
        public Skeleton3D Skel; public int[] Chain; public int LEye = -1, REye = -1, Head = -1;
        public float Yaw, Pitch, EyeYaw, EyePitch; public bool Init, Turning;
        public Quaternion HeadDelta = Quaternion.Identity, EyeDelta = Quaternion.Identity;   // verifier: what the look added (model space)
        public float LastLookYaw, LastLookPitch;
    }
    readonly ConditionalWeakTable<AnimAvatar, LookState> _look = new();
    LookState LookOf(AnimAvatar a) => _look.GetValue(a, _ => new LookState());

    float CoopLookYaw => _playMode && _player != null && GodotObject.IsInstanceValid(_player) ? _pYaw : _yaw;
    float CoopLookPitch => _playMode && _player != null && GodotObject.IsInstanceValid(_player) ? _pPitch : _pitch;

    // AnimAvatarTick hook: body yaw. Returns false when there is no look (old behaviour: the body follows the yaw).
    bool LookBodyTurn(AnimAvatar a, AnimIn inp, float dt)
    {
        if (!inp.Look) return false;
        var L = LookOf(a);
        float d = Mathf.AngleDifference(a.BodyYaw, inp.LookYaw);
        bool moving = new Vector2(inp.Vel.X, inp.Vel.Z).Length() > 0.5f || inp.Swim || inp.Ladder;   // PlayerModel.TurnMoveThreshold 0.5
        if (moving || Mathf.Abs(d) > LookYawLimit) L.Turning = true;
        if (L.Turning)
        {
            a.BodyYaw = Mathf.LerpAngle(a.BodyYaw, inp.LookYaw, 1f - Mathf.Exp(-dt * (moving ? 12f : 6f)));
            if (!moving && Mathf.Abs(Mathf.AngleDifference(a.BodyYaw, inp.LookYaw)) < 0.06f) L.Turning = false;
        }
        return true;
    }

    // AnimAvatarTick hook, after the pose is on the skeleton.
    void LookApply(AnimAvatar a, AnimIn inp, float dt)
    {
        if (!inp.Look || a.Skel == null || !GodotObject.IsInstanceValid(a.Skel) || a.State == "dead") return;
        var L = LookOf(a); var sk = a.Skel;
        if (L.Skel != sk)
        {
            L.Skel = sk; L.Chain = new int[LookChain.Length];
            for (int i = 0; i < LookChain.Length; i++) L.Chain[i] = sk.FindBone(LookChain[i].bone);
            L.Head = sk.FindBone("head"); L.LEye = sk.FindBone("l_eye"); L.REye = sk.FindBone("r_eye");
            L.Init = false;
        }
        float want = Mathf.AngleDifference(a.BodyYaw, inp.LookYaw);   // + = to the left
        float ty = Mathf.Clamp(want, -LookYawMax, LookYawMax), tp = Mathf.Clamp(inp.LookPitch, -LookDown, LookUp);
        float k = 1f - Mathf.Exp(-Mathf.Clamp(dt, 0f, 0.1f) * 10f), ke = 1f - Mathf.Exp(-Mathf.Clamp(dt, 0f, 0.1f) * 28f);
        if (!L.Init) { L.Yaw = ty; L.Pitch = tp; L.Init = true; }
        L.Yaw = Mathf.Lerp(L.Yaw, ty, k); L.Pitch = Mathf.Lerp(L.Pitch, tp, k);
        // eyes: straight to the look, within their range of the head
        float ey = Mathf.Clamp(want - L.Yaw, -LookEyeYaw, LookEyeYaw), ep = Mathf.Clamp(Mathf.Clamp(inp.LookPitch, -1.5f, 1.5f) - L.Pitch, -LookEyeDown, LookEyeUp);
        L.EyeYaw = Mathf.Lerp(L.EyeYaw, ey, ke); L.EyePitch = Mathf.Lerp(L.EyePitch, ep, ke);
        L.LastLookYaw = inp.LookYaw; L.LastLookPitch = inp.LookPitch;
        // model space: forward −Z, up +Y; yaw about up, pitch about the turned right axis (+ = up)
        var sx = sk.GetParent() == a.Root ? sk.Transform.Basis.GetRotationQuaternion() : Quaternion.Identity;
        float wy = 0f, wp = 0f, cum = 0f;
        for (int i = 0; i < LookChain.Length; i++) if (L.Chain[i] >= 0) { wy += LookChain[i].yaw; wp += LookChain[i].pitch; }
        if (wy <= 0f) return;
        var total = Quaternion.Identity;
        for (int i = 0; i < LookChain.Length; i++)
        {
            int b = L.Chain[i]; if (b < 0) continue;
            float y = L.Yaw * LookChain[i].yaw / wy; cum += y;
            float p = wp > 0f ? L.Pitch * LookChain[i].pitch / wp : 0f;
            var r = new Quaternion(new Vector3(Mathf.Cos(cum), 0f, -Mathf.Sin(cum)), p) * new Quaternion(Vector3.Up, y);
            LookRotateBone(sk, b, r, sx);
            total = r * total;
        }
        L.HeadDelta = total;
        if (L.LEye >= 0 || L.REye >= 0)
        {
            float yy = cum + L.EyeYaw;
            var r = new Quaternion(new Vector3(Mathf.Cos(yy), 0f, -Mathf.Sin(yy)), L.EyePitch) * new Quaternion(Vector3.Up, L.EyeYaw);
            if (L.LEye >= 0) LookRotateBone(sk, L.LEye, r, sx);
            if (L.REye >= 0) LookRotateBone(sk, L.REye, r, sx);
            L.EyeDelta = r * total;
        }
    }

    // Rotate bone b by r (model space) about its own pivot: local' = (P⁻¹ r P) · local, P = the parent's global rotation.
    static void LookRotateBone(Skeleton3D sk, int b, Quaternion r, Quaternion sx)
    {
        if (sx != Quaternion.Identity) r = sx.Inverse() * r * sx;
        int par = sk.GetBoneParent(b);
        var qp = par >= 0 ? sk.GetBoneGlobalPose(par).Basis.GetRotationQuaternion() : Quaternion.Identity;
        sk.SetBonePoseRotation(b, (qp.Inverse() * r * qp * sk.GetBonePoseRotation(b)).Normalized());
    }
}
