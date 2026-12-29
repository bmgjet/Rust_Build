using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using GTransform = Godot.Transform3D;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Node = Godot.Node;
using Material = Godot.Material;
using Mesh = Godot.Mesh;
using Color = Godot.Color;
using NQ = System.Numerics.Quaternion;
using NV = System.Numerics.Vector3;

namespace RustBuild;

// Animated player avatars (play mode third person, co-op peers): the chosen hazmat suit becomes a GPU-skinned
// Skeleton3D + Skin (bindposes from the mesh), posed every frame from Rust's own humanoid player clips
// (PlayerAnimation controller on player_model.prefab, retargeted through RustPlayerAvatar: HumanoidPose.cs).
// Idle / walk / jog / sprint in 8 directions, crouch idle + 8 directions, jump + mid-air, swim, ladder, fly.
public partial class Main
{
    HumanAvatar _humAv; readonly Dictionary<string, HumanClip> _humClips = new(); bool _humTried; string _humWhy = "";
    static readonly string[] AnimDirs = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
    const float AnimWalkSpeed = 1.4f, AnimJogSpeed = 3.0f, AnimSprintSpeed = 5.5f, AnimCrouchSpeed = 1.7f;

    static IEnumerable<string> HumClipNames()
    {
        foreach (var d in AnimDirs) { yield return "3p_walk_" + d; yield return "3p_jog_" + d; yield return "3p_crouch_" + d; }
        foreach (var n in new[] { "3p_idle_unarmed", "3p_sprint", "3p_crouch_idle", "3p_jump", "3p_jump_midair", "3p_freefall", "3p_swim_N", "3p_swim_treadWater", "3p_climb_up", "3p_climb_down", "3p_climb_idle" }) yield return n;
    }

    // Avatar + clips from the client bundles, once.
    bool HumanAnimReady()
    {
        if (_humTried) return _humAv != null;
        _humTried = true;
        if (FerriteReady) return FaReady();   // FerriteAnims.cs: cooked bone clips
        if (bundles == null) { _humWhy = "no bundles"; _humTried = false; return false; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            AssetStudio.Object avObj = null, ctrl = null;
            var pm = bundles.ResolveGameObject("assets/prefabs/player/player_model.prefab");
            if (pm != null)
            {
                pm.EnsureLinks();
                var ad = pm.m_Animator?.ToType();
                if (ad != null)
                {
                    PPtrOf<AssetStudio.Object>(ad["m_Avatar"], pm.m_Animator.assetsFile)?.TryGet(out avObj);
                    PPtrOf<AssetStudio.Object>(ad["m_Controller"], pm.m_Animator.assetsFile)?.TryGet(out ctrl);
                }
            }
            if (avObj == null && bundles.FindByName(ClassIDType.Avatar, new HashSet<string> { "RustPlayerAvatar" }).TryGetValue("RustPlayerAvatar", out var ar))
                avObj = bundles.Manager.LoadObjectByPathID(ar.sf, ar.pathID);
            if (ctrl == null && bundles.FindByName(ClassIDType.AnimatorController, new HashSet<string> { "PlayerAnimation" }).TryGetValue("PlayerAnimation", out var cr))
                ctrl = bundles.Manager.LoadObjectByPathID(cr.sf, cr.pathID);
            if (avObj == null || ctrl == null) { _humWhy = $"avatar={avObj != null} controller={ctrl != null}"; GD.PrintErr("[anim] players are not animated: " + _humWhy); return false; }
            var av = HumanAvatar.Parse(avObj.ToType());
            if (!av.Bones && (av.Hips < 0 || av.AxesArr.Length == 0)) { _humWhy = "avatar has no human skeleton"; GD.PrintErr("[anim] players are not animated: " + _humWhy); return false; }
            var want = new HashSet<string>(HumClipNames());
            var seen = new HashSet<long>();
            if (ctrl.ToType()?["m_AnimationClips"] is System.Collections.IList clips)
                foreach (var c in clips)
                {
                    if (PPtrOf<AssetStudio.Object>(c, ctrl.assetsFile) is not { } pr || !pr.TryGet(out var co) || !seen.Add(co.m_PathID)) continue;
                    var nm = (co as NamedObject)?.m_Name ?? "";
                    if (!want.Contains(nm) || _humClips.ContainsKey(nm)) continue;
                    var hc = HumanClip.Parse(co.ToType());
                    if (hc != null && hc.Fits(av)) _humClips[nm] = hc;
                }
            if (!_humClips.ContainsKey("3p_idle_unarmed")) { _humWhy = "no idle clip"; GD.PrintErr("[anim] players are not animated: " + _humWhy); return false; }
            _humAv = av;
            _humWhy = $"avatar nodes={av.N} human={av.HN} clips={_humClips.Count}/{want.Count} in {sw.ElapsedMilliseconds} ms";
            GD.Print("[anim] " + _humWhy);
            return true;
        }
        catch (Exception e) { _humWhy = "EX " + e.Message; GD.PrintErr("[anim] " + e); return false; }
    }

    HumanClip HumClip(string n) => _humClips.TryGetValue(n, out var c) ? c : null;

    sealed class AnimAvatar
    {
        public Node3D Root; public Skeleton3D Skel; public int[] AvToBone; public string Suit; public int Skins, Bones, Mapped;
        public NV[] Lt, Ls; public NQ[] Lq; public readonly HumanPose Pose = new();
        public float Phase, IdleT, ClimbT, JumpT = 99f, AirFor, BodyYaw, CrouchW; public bool WasGrounded = true, YawInit;
        public readonly float[] StateW = { 1, 0, 0, 0, 0 };   // ground, air, swim, climb, fly
        public Vector3 SmVel; public string State = "idle";
        public readonly List<(string clip, float w)> Weights = new();
        public long Frames;
    }
    struct AnimIn { public Vector3 Vel; public float Yaw; public bool Grounded, Crouch, Swim, Ladder, Fly; public bool Look; public float LookYaw, LookPitch; }   // Look: head / eyes follow LookYaw / LookPitch (CoopLook.cs)

    // ---------------------------------------------------------------- build: suit prefab -> Skeleton3D + skinned meshes
    AnimAvatar BuildAnimAvatar(string suitPath)
    {
        var a = new AnimAvatar { Suit = suitPath };
        if (string.IsNullOrEmpty(suitPath)) suitPath = CoopSuits[0].path;
        if (FaSuitAvatar(suitPath) is { } fa) { fa.Suit = a.Suit; return fa; }   // FerriteAnims.cs
        GameObject go = null; Node3D body = null;
        try
        {
            go = bundles != null && suitPath.StartsWith("assets/prefabs/clothes/") ? bundles.ResolveGameObject(suitPath) : null;
            bool prune = _leafPruneOff; _leafPruneOff = true;   // LoadMem.cs drops empty transform nodes: the bones are exactly those
            try { if (go != null) body = PlacePrefabXf(go, suitPath, GTransform.Identity); } finally { _leafPruneOff = prune; }
            if (body != null && CountMeshes(body) == 0) { body.QueueFree(); body = null; }
        }
        catch (Exception ex) { GD.PrintErr($"[anim] suit {suitPath}: {ex.Message}"); body = null; }
        if (body == null || !HumanAnimReady()) { a.Root = body ?? CoopBuildSuit(suitPath); a.Root.Name = "Avatar"; return a; }
        try { SkinAvatar(a, go, body); }
        catch (Exception ex) { GD.PrintErr($"[anim] skinning {suitPath}: {ex}"); a.Skel = null; }
        a.Root = body; body.Name = "Avatar";
        return a;
    }

    void SkinAvatar(AnimAvatar a, GameObject go, Node3D body)
    {
        var pairs = new List<(GameObject go, Node3D node)>();
        AnimNodeMap(go, body, pairs);
        var skel = new Skeleton3D { Name = "Skeleton" };
        var boneOf = new Dictionary<long, int>(); var pathOf = new Dictionary<long, string>(); var boneByPath = new Dictionary<string, int>();
        var names = new HashSet<string>();
        var boneNodes = new List<Node3D>();
        foreach (var (g, n) in pairs.Skip(1))
        {
            g.EnsureLinks();
            if (g.m_Transform == null || g.m_SkinnedMeshRenderer != null || g.m_MeshRenderer != null || n is MeshInstance3D) continue;
            var fg = GoFather(g);
            int parent = fg?.m_Transform != null && boneOf.TryGetValue(fg.m_Transform.m_PathID, out var pb) ? pb : -1;
            string path = parent >= 0 && fg?.m_Transform != null ? pathOf[fg.m_Transform.m_PathID] + "/" + g.m_Name : g.m_Name;
            string nm = n.Name; if (!names.Add(nm)) { nm += "_" + skel.GetBoneCount(); names.Add(nm); }
            int bi = skel.GetBoneCount();
            skel.AddBone(nm);
            if (parent >= 0) skel.SetBoneParent(bi, parent);
            skel.SetBoneRest(bi, n.Transform);
            boneOf[g.m_Transform.m_PathID] = bi; pathOf[g.m_Transform.m_PathID] = path; boneByPath.TryAdd(path, bi);
            boneNodes.Add(n);
        }
        skel.ResetBonePoses();
        body.AddChild(skel);
        a.Skel = skel; a.Bones = skel.GetBoneCount();
        var skinned = new HashSet<MeshInstance3D>();
        foreach (var (g, n) in pairs)
        {
            var smr = g.m_SkinnedMeshRenderer;
            if (smr == null || n is not MeshInstance3D mi || smr.m_Bones == null || !smr.m_Mesh.TryGet(out var mesh) || mesh.m_Skin == null || mesh.m_BindPose == null) continue;
            var am = SkinnedArrayMesh(mesh);
            if (am == null || am.GetSurfaceCount() != (mi.Mesh?.GetSurfaceCount() ?? -1)) continue;
            var skin = new Skin();
            for (int b = 0; b < smr.m_Bones.Length; b++)
            {
                int bi = smr.m_Bones[b].TryGet(out UTransform bt) && boneOf.TryGetValue(bt.m_PathID, out var x) ? x : 0;
                var bind = Transform3D.Identity;
                if (b < mesh.m_BindPose.Length)
                {
                    var bp = mesh.m_BindPose[b];   // AssetStudio Matrix4x4 names are transposed (see SkinnedBake)
                    bind = ZFlip(new Transform3D(new Basis(new Vector3(bp.M00, bp.M01, bp.M02), new Vector3(bp.M10, bp.M11, bp.M12), new Vector3(bp.M20, bp.M21, bp.M22)), new Vector3(bp.M30, bp.M31, bp.M32)));
                }
                skin.AddBind(bi, bind);
            }
            int sc = am.GetSurfaceCount();
            var mats = new Material[sc];
            for (int s = 0; s < sc; s++) mats[s] = mi.GetSurfaceOverrideMaterial(s);
            mi.GetParent()?.RemoveChild(mi);
            foreach (var ch in mi.GetChildren()) { mi.RemoveChild(ch); ch.QueueFree(); }
            skel.AddChild(mi);
            mi.Transform = GTransform.Identity;
            mi.Mesh = am;
            for (int s = 0; s < sc; s++) mi.SetSurfaceOverrideMaterial(s, mats[s]);
            mi.Skin = skin; mi.Skeleton = new NodePath("..");
            mi.VisibilityRangeBegin = 0; mi.VisibilityRangeEnd = 0;
            mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.On;
            mi.ExtraCullMargin = 1.5f;   // the AABB is the bind pose; jumping / crouching moves outside it
            skinned.Add(mi);
        }
        a.Skins = skinned.Count;
        if (skinned.Count == 0) { skel.QueueFree(); a.Skel = null; return; }
        // drop the static bone nodes and anything left that is not skinned (LOD copies baked in the rest pose)
        foreach (var n in boneNodes) if (GodotObject.IsInstanceValid(n) && n.GetParent() == body) { body.RemoveChild(n); n.QueueFree(); }
        foreach (var gi in body.FindChildren("*", "GeometryInstance3D", true, false))
            if (gi is not MeshInstance3D m || !skinned.Contains(m)) { gi.GetParent()?.RemoveChild(gi); gi.QueueFree(); }
        a.AvToBone = new int[_humAv.N];
        for (int i = 0; i < _humAv.N; i++) { a.AvToBone[i] = i > 0 && boneByPath.TryGetValue(_humAv.Path[i], out var b) ? b : -1; if (a.AvToBone[i] >= 0) a.Mapped++; }
        a.Lt = new NV[_humAv.N]; a.Lq = new NQ[_humAv.N]; a.Ls = new NV[_humAv.N];
    }

    // GetArrayMesh's surfaces (same submesh filter, so materials keep their slots) plus bone indices / weights.
    ArrayMesh SkinnedArrayMesh(ASM m)
    {
        int n = m.m_VertexCount;
        if (m.m_Vertices == null || n == 0 || m.m_Vertices.Length < n * 3 || m.m_Skin == null || m.m_Skin.Length < n) return null;
        var verts = new Vector3[n];
        for (int i = 0; i < n; i++) verts[i] = new Vector3(m.m_Vertices[i * 3], m.m_Vertices[i * 3 + 1], -m.m_Vertices[i * 3 + 2]);
        var normals = new Vector3[n];
        if (m.m_Normals != null && m.m_Normals.Length >= n)
        {
            int stride = m.m_Normals.Length / n;
            for (int i = 0; i < n; i++) { var v = new Vector3(m.m_Normals[i * stride], m.m_Normals[i * stride + 1], -m.m_Normals[i * stride + 2]); normals[i] = v.LengthSquared() > 1e-6f ? v.Normalized() : Vector3.Up; }
        }
        else Array.Fill(normals, Vector3.Up);
        var uvs = new Vector2[n];
        if (m.m_UV0 != null && m.m_UV0.Length >= n * 2) for (int i = 0; i < n; i++) uvs[i] = new Vector2(m.m_UV0[i * 2], m.m_UV0[i * 2 + 1]);
        bool hasUv1 = m.m_UV1 != null && m.m_UV1.Length >= n * 2;
        var uvs1 = hasUv1 ? new Vector2[n] : null;
        if (hasUv1) for (int i = 0; i < n; i++) uvs1[i] = new Vector2(m.m_UV1[i * 2], m.m_UV1[i * 2 + 1]);
        float[] tangents = null;
        if (m.m_Tangents != null && m.m_Tangents.Length >= n * 4)
        {
            tangents = new float[n * 4];
            for (int i = 0; i < n; i++) { tangents[i * 4] = m.m_Tangents[i * 4]; tangents[i * 4 + 1] = m.m_Tangents[i * 4 + 1]; tangents[i * 4 + 2] = -m.m_Tangents[i * 4 + 2]; tangents[i * 4 + 3] = m.m_Tangents[i * 4 + 3] < 0f ? 1f : -1f; }
        }
        var bones = new int[n * 4]; var weights = new float[n * 4];
        for (int i = 0; i < n; i++)
        {
            var sw = m.m_Skin[i];
            float sum = sw.weight[0] + sw.weight[1] + sw.weight[2] + sw.weight[3];
            bool rigid = sum <= 0f;   // 1 bone per vertex: Unity stores indices only
            for (int k = 0; k < 4; k++)
            {
                bones[i * 4 + k] = Math.Max(0, sw.boneIndex[k]);
                weights[i * 4 + k] = rigid ? (k == 0 ? 1f : 0f) : sw.weight[k] / sum;
            }
        }
        var am = new ArrayMesh { ResourceName = (m.m_Name ?? "") + "_skinned" };
        int cursor = 0;
        foreach (var sm in m.m_SubMeshes)
        {
            bool handled = sm.topology == GfxPrimitiveType.Triangles || sm.topology == GfxPrimitiveType.TriangleStrip || sm.topology == GfxPrimitiveType.Quads;
            if (!handled) continue;
            int count = (int)sm.indexCount;
            if (count < 3 || cursor + count > m.m_Indices.Count) { cursor += count; continue; }
            count -= count % 3;
            int bv = (int)sm.baseVertex;
            var idx = new int[count]; bool bad = false;
            for (int i = 0; i < count; i++) { int v = (int)m.m_Indices[cursor + i] + bv; if ((uint)v >= (uint)n) { bad = true; break; } idx[i] = v; }
            cursor += (int)sm.indexCount;
            if (bad) continue;
            // this submesh's vertices only
            var remap = new int[n]; Array.Fill(remap, -1); int c = 0;
            foreach (int v in idx) if (remap[v] < 0) remap[v] = c++;
            var v2 = new Vector3[c]; var n2 = new Vector3[c]; var u2 = new Vector2[c]; var u21 = uvs1 != null ? new Vector2[c] : null; var t2 = tangents != null ? new float[c * 4] : null; var b2 = new int[c * 4]; var w2 = new float[c * 4];
            for (int i = 0; i < n; i++)
            {
                int r = remap[i]; if (r < 0) continue;
                v2[r] = verts[i]; n2[r] = normals[i]; u2[r] = uvs[i];
                if (u21 != null) u21[r] = uvs1[i];
                if (t2 != null) Array.Copy(tangents, i * 4, t2, r * 4, 4);
                Array.Copy(bones, i * 4, b2, r * 4, 4); Array.Copy(weights, i * 4, w2, r * 4, 4);
            }
            for (int i = 0; i < idx.Length; i++) idx[i] = remap[idx[i]];
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = v2;
            arrays[(int)Mesh.ArrayType.Normal] = n2;
            if (t2 != null) arrays[(int)Mesh.ArrayType.Tangent] = t2;
            arrays[(int)Mesh.ArrayType.TexUV] = u2;
            if (u21 != null) arrays[(int)Mesh.ArrayType.TexUV2] = u21;
            arrays[(int)Mesh.ArrayType.Bones] = b2;
            arrays[(int)Mesh.ArrayType.Weights] = w2;
            arrays[(int)Mesh.ArrayType.Index] = idx;
            am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        }
        am.SetMeta("tattoo_uv2", hasUv1);
        return am;
    }

    // ---------------------------------------------------------------- animate
    static float MoveToward(float v, float to, float d) => v < to ? Math.Min(to, v + d) : Math.Max(to, v - d);

    void AnimAvatarTick(AnimAvatar a, AnimIn inp, float dt)
    {
        if (a == null) return;
        dt = Mathf.Clamp(dt, 0f, 0.1f);
        if (!a.YawInit) { a.BodyYaw = inp.Yaw; a.YawInit = true; }
        a.SmVel = a.SmVel.Lerp(inp.Vel, 1f - Mathf.Exp(-dt * 10f));
        if (!LookBodyTurn(a, inp, dt)) a.BodyYaw = Mathf.LerpAngle(a.BodyYaw, inp.Yaw, 1f - Mathf.Exp(-dt * 12f));   // CoopLook.cs: the body turns when the head reaches its limit
        if (a.Skel == null || !GodotObject.IsInstanceValid(a.Skel) || _humAv == null) return;
        var v = a.SmVel;
        float sy = Mathf.Sin(a.BodyYaw), cy = Mathf.Cos(a.BodyYaw);
        float f = v.X * -sy + v.Z * -cy, r = v.X * cy + v.Z * -sy;   // forward = -Z, right = +X (rotated by the body yaw)
        float speed = Mathf.Sqrt(f * f + r * r);
        if (inp.Grounded || inp.Swim || inp.Ladder || inp.Fly) a.AirFor = 0f; else a.AirFor += dt;
        if (a.WasGrounded && !inp.Grounded && inp.Vel.Y > 2f && !inp.Swim && !inp.Ladder && !inp.Fly) a.JumpT = 0f;
        a.WasGrounded = inp.Grounded;
        if (a.JumpT < 99f) a.JumpT += dt;
        int st = inp.Fly ? 4 : inp.Ladder ? 3 : inp.Swim ? 2 : (!inp.Grounded && (a.AirFor > 0.2f || a.JumpT < 0.4f)) ? 1 : 0;
        for (int k = 0; k < 5; k++) a.StateW[k] = MoveToward(a.StateW[k], k == st ? 1f : 0f, dt * 6f);
        a.CrouchW = MoveToward(a.CrouchW, inp.Crouch && st == 0 ? 1f : 0f, dt * 5f);
        a.IdleT += dt;
        a.Pose.Begin(); a.Weights.Clear();
        void Add(string clip, float t, float w)
        {
            if (w < 1e-3f) return;
            var c = HumClip(clip); if (c == null) return;
            a.Pose.Add(c, t, w); a.Weights.Add((clip, w));
        }
        // 8-way direction pair
        float ang = Mathf.Atan2(r, f);
        float di = Mathf.PosMod(ang / (Mathf.Pi / 4f), 8f); int d0 = (int)di % 8, d1 = (d0 + 1) % 8; float df = di - Mathf.Floor(di);
        string state = "idle";
        // ground: standing (idle / walk / jog / sprint) and crouching (idle / move), phase-synced by stride length
        float wg = a.StateW[0];
        if (wg > 0f)
        {
            float wi = 0, ww = 0, wj = 0, wsp = 0;
            if (speed <= 0.15f) wi = 1;
            else if (speed < AnimWalkSpeed) { float t = speed / AnimWalkSpeed; wi = 1 - t; ww = t; }
            else if (speed < AnimJogSpeed) { float t = (speed - AnimWalkSpeed) / (AnimJogSpeed - AnimWalkSpeed); ww = 1 - t; wj = t; }
            else { float t = Mathf.Clamp((speed - AnimJogSpeed) / (AnimSprintSpeed - AnimJogSpeed), 0f, 1f); wj = 1 - t; wsp = t; }
            float fwdness = speed > 0.01f ? Mathf.Clamp(f / speed, 0f, 1f) : 0f;
            if (wsp > 0) { float keep = wsp * fwdness * fwdness; wj += wsp - keep; wsp = keep; }   // sprint is forward only
            float cw = a.CrouchW, cm = Mathf.Clamp(speed / 0.6f, 0f, 1f);
            // stride (m per cycle) of the moving mix -> phase rate
            float L(string n, float spd) => (HumClip(n)?.Length ?? 1f) * spd;
            float sMove = (1 - cw) * (ww + wj + wsp) + cw * cm;
            if (sMove > 1e-3f)
            {
                float stride = ((1 - cw) * (ww * L("3p_walk_N", AnimWalkSpeed) + wj * L("3p_jog_N", AnimJogSpeed) + wsp * L("3p_sprint", AnimSprintSpeed)) + cw * cm * L("3p_crouch_N", AnimCrouchSpeed)) / sMove;
                a.Phase = Mathf.PosMod(a.Phase + speed * dt / Mathf.Max(0.3f, stride), 1f);
            }
            float Ph(string n) => a.Phase * (HumClip(n)?.Length ?? 1f);
            float stand = wg * (1 - cw);
            Add("3p_idle_unarmed", a.IdleT, stand * wi);
            foreach (var (set, w) in new[] { ("3p_walk_", ww), ("3p_jog_", wj) })
            {
                if (w <= 0) continue;
                Add(set + AnimDirs[d0], Ph(set + AnimDirs[d0]), stand * w * (1 - df));
                Add(set + AnimDirs[d1], Ph(set + AnimDirs[d1]), stand * w * df);
            }
            Add("3p_sprint", Ph("3p_sprint"), stand * wsp);
            float crouch = wg * cw;
            Add("3p_crouch_idle", a.IdleT, crouch * (1 - cm));
            Add("3p_crouch_" + AnimDirs[d0], Ph("3p_crouch_" + AnimDirs[d0]), crouch * cm * (1 - df));
            Add("3p_crouch_" + AnimDirs[d1], Ph("3p_crouch_" + AnimDirs[d1]), crouch * cm * df);
            state = cw > 0.5f ? (cm > 0.5f ? "crouch-walk" : "crouch") : wi > 0.5f ? "idle" : wsp > 0.5f ? "sprint" : wj >= ww ? "run" : "walk";
        }
        // air: take-off clip after a jump, then the mid-air loop
        float wa = a.StateW[1];
        if (wa > 0f)
        {
            var jc = HumClip("3p_jump");
            float jl = jc?.Length ?? 0.6f, jt = jl * 0.25f + a.JumpT;
            float k = a.JumpT < 90f ? Mathf.Clamp((jt - jl * 0.75f) / (jl * 0.25f), 0f, 1f) : 1f;
            Add("3p_jump", jt, wa * (1 - k));
            Add("3p_jump_midair", a.AirFor, wa * k);
            if (wa > 0.5f) state = a.JumpT < 90f ? "jump" : "fall";
        }
        float wsw = a.StateW[2];
        if (wsw > 0f)
        {
            float k = Mathf.Clamp((speed - 0.4f) / 1f, 0f, 1f);
            Add("3p_swim_treadWater", a.IdleT, wsw * (1 - k));
            Add("3p_swim_N", a.IdleT * Mathf.Clamp(speed / 2.6f, 0.6f, 1.4f), wsw * k);
            if (wsw > 0.5f) state = "swim";
        }
        float wc = a.StateW[3];
        if (wc > 0f)
        {
            float vy = inp.Vel.Y;
            a.ClimbT += dt * Mathf.Clamp(Mathf.Abs(vy) / 1.5f, 0.5f, 1.5f);
            Add(vy > 0.3f ? "3p_climb_up" : vy < -0.3f ? "3p_climb_down" : "3p_climb_idle", a.ClimbT, wc);
            if (wc > 0.5f) state = "climb";
        }
        float wf = a.StateW[4];
        if (wf > 0f)
        {
            float k = Mathf.Clamp((speed - 2f) / 6f, 0f, 1f);
            Add("3p_idle_unarmed", a.IdleT, wf * (1 - k));
            Add("3p_freefall", a.IdleT, wf * k);
            if (wf > 0.5f) state = k > 0.5f ? "fly" : "hover";
        }
        a.Pose.End();
        a.State = state; a.Frames++;
        PvpPoseOverlay(a, dt);   // CoopPvp.cs: attack / hit / death clips
        ScePoseOverlay(a);   // SceneActors.cs: what somebody of a cut scene does
        ApplyAvatarPose(a);
        LookApply(a, inp, dt);   // CoopLook.cs: spine / neck / head / eyes towards the look direction
    }

    void ApplyAvatarPose(AnimAvatar a)
    {
        _humAv.Solve(a.Pose, a.Lt, a.Lq, a.Ls);
        var sk = a.Skel;
        for (int i = 0; i < a.AvToBone.Length; i++)
        {
            int bi = a.AvToBone[i]; if (bi < 0) continue;
            var t = a.Lt[i]; var q = a.Lq[i]; var s = a.Ls[i];
            sk.SetBonePosePosition(bi, new Vector3(t.X, t.Y, -t.Z));
            sk.SetBonePoseRotation(bi, new Godot.Quaternion(-q.X, -q.Y, q.Z, q.W).Normalized());
            sk.SetBonePoseScale(bi, new Vector3(s.X, s.Y, s.Z));
        }
    }

    // ---------------------------------------------------------------- play mode: own avatar, third person (V)
    AnimAvatar _playAvatar; bool _playThird, _playInWater; float _playThirdDist = 3.2f, _playThirdYawOff; Label _playAnimHint;

    void PlayToggleThirdPerson() { _playThird = !_playThird; GD.Print($"[play] third person={_playThird}"); }

    AnimIn PlayAnimInput() => new AnimIn
    {
        Vel = _player.Velocity, Yaw = _pYaw, Grounded = _player.IsOnFloor(), Crouch = _playCrouch,
        Swim = _playInWater && !_playNoclip, Ladder = _playLadder != null && !_playNoclip, Fly = _playNoclip, Look = true, LookYaw = _pYaw, LookPitch = _pPitch,
    };

    // PlayProcess hook, after the first-person camera is placed.
    void PlayAvatarTick(float dt, bool inWater)
    {
        if (_player == null || !GodotObject.IsInstanceValid(_player) || _playRoot == null) return;
        _playInWater = inWater;
        PvpPlayTick(dt);   // CoopPvp.cs: held item, dead view, revolver, jump height
        NpPlayTick(dt);   // NpcPatrolsPlay.cs: patrolling scientists
        if (_playHud != null && (_playAnimHint == null || !GodotObject.IsInstanceValid(_playAnimHint)))
        {
            _playAnimHint = new Label { Position = new Vector2(16, 52), Modulate = new Color(1, 1, 1, 0.85f) };
            _playAnimHint.AddThemeFontSizeOverride("font_size", 14);
            _playAnimHint.AddThemeConstantOverride("outline_size", 4);
            _playAnimHint.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.8f));
            _playHud.AddChild(_playAnimHint);
        }
        if (_playAnimHint != null) _playAnimHint.Text = _playThird ? $"V first person   (third person · {_playAvatar?.State ?? ""})" : "V third person";
        if (!_playThird)
        {
            if (_playAvatar?.Root != null && GodotObject.IsInstanceValid(_playAvatar.Root)) _playAvatar.Root.Visible = false;
            return;
        }
        if (_playAvatar == null || _playAvatar.Root == null || !GodotObject.IsInstanceValid(_playAvatar.Root) || _playAvatar.Suit != _coopAvatar)
        {
            if (_playAvatar?.Root != null && GodotObject.IsInstanceValid(_playAvatar.Root)) _playAvatar.Root.QueueFree();
            _playAvatar = BuildPlayerAvatar(_coopAvatar);   // Outfit.cs
            _playAvatar.Root.Name = "PlayAvatar";
            _playRoot.AddChild(_playAvatar.Root);
        }
        var av = _playAvatar;
        av.Root.Visible = true;
        AnimAvatarTick(av, PlayAnimInput(), dt);
        av.Root.GlobalTransform = new GTransform(new Basis(Vector3.Up, av.BodyYaw), _player.GlobalPosition);
        // orbit camera behind the player, pulled in when something is in the way
        float eye = _playCrouch ? PlayCrouchEye : PlayEye;
        var pivot = _player.GlobalPosition + new Vector3(0, eye + 0.1f, 0);
        var rot = new Vector3(_pPitch, _pYaw + _playThirdYawOff, 0f);
        var back = Basis.FromEuler(rot).Z;
        var want = pivot + back * _playThirdDist;
        var q = PhysicsRayQueryParameters3D.Create(pivot, want + back * 0.3f);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        if (hit.Count > 0) { float d = Mathf.Max(0.4f, pivot.DistanceTo((Vector3)hit["position"]) - 0.3f); want = pivot + back * Mathf.Min(d, _playThirdDist); }
        _cam.GlobalPosition = want;
        _cam.GlobalRotation = rot;
    }

    // ---------------------------------------------------------------- co-op: movement state in the presence stream
    sealed class CoopPeerAnim { public byte Mode, Flags; public Vector3 Feet, SmFeet, Vel; public float Yaw; public bool Has; public AnimAvatar Av; }
    readonly Dictionary<int, CoopPeerAnim> _coopAnim = new();
    Vector3 _coopAnimLastPos, _coopAnimVel; double _coopAnimLastT;

    // presence payload tail: [mode 0 editor / 1 play][flags][feet or camera xyz][velocity xyz][body yaw]
    void CoopWriteAnim(BinaryWriter w)
    {
        bool play = _playMode && _player != null && GodotObject.IsInstanceValid(_player);
        double now = Time.GetTicksMsec() / 1000.0;
        Vector3 pos = play ? _player.GlobalPosition : _cam.GlobalPosition, vel;
        if (play) vel = _player.Velocity;
        else
        {
            // editor camera: velocity between presence sends, smoothed so a send landing between two camera steps does not read 0
            var inst = _coopAnimLastT > 0 && now - _coopAnimLastT > 0.01 && now - _coopAnimLastT < 1.0 ? (pos - _coopAnimLastPos) / (float)(now - _coopAnimLastT) : Vector3.Zero;
            _coopAnimVel = _coopAnimVel.Lerp(inst, 0.5f); if (_coopAnimVel.LengthSquared() < 0.0025f) _coopAnimVel = Vector3.Zero; vel = _coopAnimVel;   // exact 0 at rest: presence stops repeating (CoopProtocol.cs)
        }
        _coopAnimLastPos = pos; _coopAnimLastT = now;
        byte flags = 0;
        if (play)
        {
            var ai = PlayAnimInput();
            flags = (byte)((ai.Grounded ? 1 : 0) | (ai.Crouch ? 2 : 0) | (ai.Swim ? 4 : 0) | (ai.Ladder ? 8 : 0) | (ai.Fly ? 16 : 0));
        }
        w.Write((byte)(play ? 1 : 0)); w.Write(flags); CoopWV(w, pos); CoopWV(w, vel); w.Write(play ? _pYaw : _yaw);
    }

    void CoopReadAnim(BinaryReader r, int id)
    {
        if (!_coopAnim.TryGetValue(id, out var s)) _coopAnim[id] = s = new CoopPeerAnim();
        if (r.BaseStream.Length - r.BaseStream.Position < 30) return;
        s.Mode = r.ReadByte(); s.Flags = r.ReadByte(); s.Feet = CoopRV(r); s.Vel = CoopRV(r); s.Yaw = r.ReadSingle();
        if (!s.Has || s.SmFeet.DistanceSquaredTo(s.Feet) > 2500f) s.SmFeet = s.Feet;
        s.Has = true;
    }

    // CoopBuildBody hook: the peer's suit as an animated avatar (static suit when the clips are unavailable).
    Node3D CoopBuildAnimBody(int id, string path)
    {
        var av = BuildPlayerAvatar(path);   // Outfit.cs
        if (!_coopAnim.TryGetValue(id, out var s)) _coopAnim[id] = s = new CoopPeerAnim();
        s.Av = av;
        if (av.Skel == null) foreach (var mi in av.Root.FindChildren("*", "GeometryInstance3D", true, false)) ((GeometryInstance3D)mi).CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        return av.Root;
    }

    // CoopVisualsTick hook, per peer per frame: place (play mode: at the feet) and animate the avatar.
    void CoopAnimTick(int id, CoopPeerViz v, float dt)
    {
        if (!_coopAnim.TryGetValue(id, out var s) || s.Av?.Root == null || !GodotObject.IsInstanceValid(s.Av.Root) || s.Av.Root != v.Body) return;
        var av = s.Av;
        bool play = s.Has && s.Mode == 1;
        if (s.Has && !CoopInterpFeet(id, ref s.SmFeet)) s.SmFeet = s.SmFeet.Lerp(s.Feet + s.Vel * 0.05f, 1f - Mathf.Exp(-dt * 12f));   // CoopInterp.cs
        var inp = new AnimIn { Vel = s.Has ? s.Vel : Vector3.Zero, Yaw = play ? s.Yaw : v.Yaw, Grounded = play && (s.Flags & 1) != 0, Crouch = play && (s.Flags & 2) != 0,
            Swim = play && (s.Flags & 4) != 0, Ladder = play && (s.Flags & 8) != 0, Fly = !play || (s.Flags & 16) != 0, Look = true, LookYaw = v.Yaw, LookPitch = v.Pitch };
        AnimAvatarTick(av, inp, dt);
        av.Root.TopLevel = true;
        var at = play ? s.SmFeet : v.Pos - new Vector3(0, CoopEye - 0.7f * av.StateW[4] * Mathf.Clamp((new Vector2(av.SmVel.X, av.SmVel.Z).Length() - 2f) / 6f, 0f, 1f), 0);   // flying body level with the camera
        av.Root.GlobalTransform = new GTransform(new Basis(Vector3.Up, av.BodyYaw), at);
        if (play && CoopPeerDown(id) && !PvpDeathAnimated(av)) av.Root.GlobalTransform = new GTransform(new Basis(Vector3.Up, av.BodyYaw) * new Basis(Vector3.Right, -Mathf.Pi * 0.5f), at + Vector3.Up * 0.25f);   // CoopPlay.cs: knocked down, lies on its back
        if (v.Look != null) v.Look.Visible = !play && (v.Dist > 25f || av.Skel == null);   // CoopLook.cs: up close the head and eyes show where they look
        if (play && v.Root != null) v.Root.GlobalPosition = s.SmFeet + new Vector3(0, (s.Flags & 2) != 0 ? 1.2f : 1.75f, 0);   // name label over the head
    }


}
