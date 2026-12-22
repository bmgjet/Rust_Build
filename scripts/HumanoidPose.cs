using System;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using NQ = System.Numerics.Quaternion;
using NV = System.Numerics.Vector3;

namespace RustBuild;

// Unity humanoid (Mecanim) animation without Unity: Rust's player clips are humanoid muscle clips (95 muscle curves +
// body root T/Q, a few generic twist-bone curves). The Avatar asset (RustPlayerAvatar) carries the human skeleton with
// per-bone axes (pre/post rotation, sign, limits); a bone's local rotation = PreQ * ZYRoll(halfTan(limit(muscles) * sgn))
// * conj(PostQ). Hips from the body transform: hips = RootX(pose) * inv(RootX(default)) * hips(T-pose).
// Everything here is Unity space (left-handed, as stored); no Godot types so it can be tested offline.
public sealed class HumanAvatar
{
    public struct Axes { public NQ Pre, Post; public NV Sgn, Min, Max; public int Type; }

    public int N; public int[] Parent; public string[] Path; public NV[] DefT; public NQ[] DefQ; public NV[] DefS;
    public readonly Dictionary<uint, int> ByHash = new();
    public int HN; public int[] HParent, HAxes, HToAvatar; public Axes[] AxesArr; public NV[] HT; public NQ[] HQ;
    public int[] HumanBone = new int[25]; public int[] LeftHand = new int[15], RightHand = new int[15];
    public NV RootXT; public NQ RootXQ; public float Scale = 1f;
    public int Hips = -1;   // avatar node index of the hips
    NV _hipsTT; NQ _hipsTQ;  // hips T-pose transform relative to the avatar root

    // mecanim human bone -> muscle index for its local x (twist), y, z axes (-1 = no DoF)
    static readonly int[,] BoneDoF =
    {
        { -1, -1, -1 }, { 23, 22, 21 }, { 31, 30, 29 }, { 25, -1, 24 }, { 33, -1, 32 }, { -1, 27, 26 }, { -1, 35, 34 },
        { 2, 1, 0 }, { 5, 4, 3 }, { 8, 7, 6 }, { 11, 10, 9 }, { 14, 13, 12 },
        { -1, 38, 37 }, { -1, 47, 46 }, { 41, 40, 39 }, { 50, 49, 48 }, { 43, -1, 42 }, { 52, -1, 51 }, { -1, 45, 44 }, { -1, 54, 53 },
        { -1, -1, 28 }, { -1, -1, 36 }, { -1, 16, 15 }, { -1, 18, 17 }, { -1, 20, 19 },
    };
    public const int MuscleCount = 95;

    static IList L(object o) => o as IList ?? Array.Empty<object>();
    static OrderedDictionary D(object o) => o as OrderedDictionary;
    static float F(object o) => Convert.ToSingle(o);
    static NV V3(object o) { var d = D(o); return d == null ? NV.Zero : new NV(F(d["x"]), F(d["y"]), F(d["z"])); }
    static NQ Q4(object o) { var d = D(o); return d == null ? NQ.Identity : new NQ(F(d["x"]), F(d["y"]), F(d["z"]), F(d["w"])); }
    static OrderedDictionary Data(object o) => D(D(o)?["data"]) ?? D(o);

    public static HumanAvatar Parse(OrderedDictionary tt)
    {
        var a = new HumanAvatar();
        var av = D(tt["m_Avatar"]);
        var tos = new Dictionary<uint, string>();
        foreach (var e in L(tt["m_TOS"])) if (e is KeyValuePair<object, object> kv) tos[Convert.ToUInt32(kv.Key)] = kv.Value as string ?? "";
        var sk = Data(av["m_AvatarSkeleton"]);
        var nodes = L(sk["m_Node"]); var ids = L(sk["m_ID"]);
        a.N = nodes.Count; a.Parent = new int[a.N]; a.Path = new string[a.N];
        for (int i = 0; i < a.N; i++)
        {
            a.Parent[i] = Convert.ToInt32(D(nodes[i])["m_ParentId"]);
            uint h = Convert.ToUInt32(ids[i]); a.Path[i] = tos.TryGetValue(h, out var p) ? p : ""; a.ByHash[h] = i;
        }
        var dp = L(Data(av["m_DefaultPose"])["m_X"]);
        a.DefT = new NV[a.N]; a.DefQ = new NQ[a.N]; a.DefS = new NV[a.N];
        for (int i = 0; i < a.N; i++) { var x = D(dp[i]); a.DefT[i] = V3(x["t"]); a.DefQ[i] = NQ.Normalize(Q4(x["q"])); a.DefS[i] = V3(x["s"]); }
        var hu = Data(av["m_Human"]);
        var rx = D(hu["m_RootX"]); a.RootXT = V3(rx["t"]); a.RootXQ = NQ.Normalize(Q4(rx["q"]));
        a.Scale = F(hu["m_Scale"]);
        var hs = Data(hu["m_Skeleton"]);
        var hn = L(hs["m_Node"]); a.HN = hn.Count; a.HParent = new int[a.HN]; a.HAxes = new int[a.HN];
        for (int i = 0; i < a.HN; i++) { a.HParent[i] = Convert.ToInt32(D(hn[i])["m_ParentId"]); a.HAxes[i] = Convert.ToInt32(D(hn[i])["m_AxesId"]); }
        var ax = L(hs["m_AxesArray"]); a.AxesArr = new Axes[ax.Count];
        for (int i = 0; i < ax.Count; i++)
        {
            var d = D(ax[i]); var lim = D(d["m_Limit"]);
            a.AxesArr[i] = new Axes { Pre = Q4(d["m_PreQ"]), Post = Q4(d["m_PostQ"]), Sgn = V3(d["m_Sgn"]), Min = V3(lim["m_Min"]), Max = V3(lim["m_Max"]), Type = Convert.ToInt32(d["m_Type"]) };
        }
        var hp = L(Data(hu["m_SkeletonPose"])["m_X"]); a.HT = new NV[a.HN]; a.HQ = new NQ[a.HN];
        for (int i = 0; i < a.HN && i < hp.Count; i++) { var x = D(hp[i]); a.HT[i] = V3(x["t"]); a.HQ[i] = NQ.Normalize(Q4(x["q"])); }
        var hb = L(hu["m_HumanBoneIndex"]); for (int i = 0; i < 25; i++) a.HumanBone[i] = i < hb.Count ? Convert.ToInt32(hb[i]) : -1;
        var lh = L(Data(hu["m_LeftHand"])?["m_HandBoneIndex"]); var rh = L(Data(hu["m_RightHand"])?["m_HandBoneIndex"]);
        for (int i = 0; i < 15; i++) { a.LeftHand[i] = i < lh.Count ? Convert.ToInt32(lh[i]) : -1; a.RightHand[i] = i < rh.Count ? Convert.ToInt32(rh[i]) : -1; }
        var hsi = L(av["m_HumanSkeletonIndexArray"]); a.HToAvatar = new int[a.HN];
        for (int i = 0; i < a.HN; i++) a.HToAvatar[i] = i < hsi.Count ? Convert.ToInt32(hsi[i]) : -1;
        if (a.HN == 0 || a.AxesArr.Length == 0)   // Rust with Unity 6000.3: a generic avatar, its clips carry bone transforms
        {
            a.Bones = true; a.Upper = new();
            foreach (var kv in a.ByHash) if (a.Path[kv.Value].Contains("spine", StringComparison.Ordinal)) a.Upper.Add(kv.Key);
        }
        int hh = a.HumanBone[0];
        a.Hips = hh >= 0 ? a.HToAvatar[hh] : -1;
        // hips T-pose relative to the root: walk the human skeleton chain
        if (hh >= 0)
        {
            NV t = NV.Zero; NQ q = NQ.Identity;
            for (int n = hh; n >= 0; n = a.HParent[n]) { t = a.HT[n] + NV.Transform(t, a.HQ[n]); q = a.HQ[n] * q; }
            a._hipsTT = t; a._hipsTQ = q;
        }
        return a;
    }

    public bool Bones;   // a plain skeleton whose clips carry bone transforms (Ferrite: FerriteAnims.cs)
    public HashSet<uint> Upper;   // Bones: path hashes of the spine and everything above it

    /// <summary>An avatar from a clip's bone tracks (attr 1 position, 2 rotation; the first frame is the default pose).</summary>
    public static HumanAvatar FromBones(IEnumerable<(string path, int attr, float[] v)> tracks, Func<string, uint> hash)
    {
        var a = new HumanAvatar { Bones = true, Upper = new(), AxesArr = Array.Empty<Axes>(), HParent = Array.Empty<int>(), HAxes = Array.Empty<int>(), HToAvatar = Array.Empty<int>(), HT = Array.Empty<NV>(), HQ = Array.Empty<NQ>(), RootXQ = NQ.Identity };
        Array.Fill(a.HumanBone, -1); Array.Fill(a.LeftHand, -1); Array.Fill(a.RightHand, -1);
        var t = tracks.ToList();
        var paths = t.Select(x => x.path).Distinct().OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal).ToList();   // parents first
        a.N = paths.Count; a.Path = paths.ToArray(); a.Parent = new int[a.N];
        a.DefT = new NV[a.N]; a.DefQ = Enumerable.Repeat(NQ.Identity, a.N).ToArray(); a.DefS = Enumerable.Repeat(NV.One, a.N).ToArray();
        var ix = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < a.N; i++)
        {
            string p = paths[i]; ix[p] = i; uint h = hash(p); a.ByHash[h] = i;
            int s = p.LastIndexOf('/'); a.Parent[i] = s > 0 && ix.TryGetValue(p[..s], out var pi) ? pi : -1;
            if (p.Contains("spine", StringComparison.Ordinal)) a.Upper.Add(h);
        }
        foreach (var (p, attr, v) in t)
            if (attr == 1) a.DefT[ix[p]] = new NV(v[0], v[1], v[2]);
            else { var q = new NQ(v[0], v[1], v[2], v[3]); if (q.LengthSquared() > 1e-8f) a.DefQ[ix[p]] = NQ.Normalize(q); }
        return a;
    }

    public int IndexOfPath(string path) { for (int i = 0; i < N; i++) if (Path[i] == path) return i; return -1; }

    static float HalfTan(float a) => MathF.Tan(0.5f * a);
    static NQ ZYRoll2Quat(NV v) => NQ.Normalize(new NQ(v.X, v.Y + v.X * v.Z, v.Z - v.X * v.Y, 1f));
    static float LimitUn(float v, float min, float max) => v < 0 ? -v * min : v * max;
    static NQ AxesUnproject(in Axes a, NV m)
    {
        var l = new NV(LimitUn(m.X, a.Min.X, a.Max.X), LimitUn(m.Y, a.Min.Y, a.Max.Y), LimitUn(m.Z, a.Min.Z, a.Max.Z)) * a.Sgn;
        var r = ZYRoll2Quat(new NV(HalfTan(l.X), HalfTan(l.Y), HalfTan(l.Z)));
        return NQ.Normalize(a.Pre * r * NQ.Conjugate(a.Post));
    }

    // Local (parent-relative) transforms of every avatar node for a human pose. lt/lq/ls must have length N.
    public void Solve(HumanPose p, NV[] lt, NQ[] lq, NV[] ls)
    {
        for (int i = 0; i < N; i++) { lt[i] = DefT[i]; lq[i] = DefQ[i]; ls[i] = DefS[i]; }
        for (int h = 0; h < HN; h++) { int ai = HToAvatar[h]; if (ai >= 0) { lt[ai] = HT[h]; lq[ai] = HQ[h]; } }
        void Bone(int h, int dx, int dy, int dz)
        {
            if (h < 0 || h >= HN || HAxes[h] < 0 || HAxes[h] >= AxesArr.Length) return;
            int ai = HToAvatar[h]; if (ai < 0) return;
            var m = new NV(dx >= 0 ? p.M[dx] : 0f, dy >= 0 ? p.M[dy] : 0f, dz >= 0 ? p.M[dz] : 0f);
            lq[ai] = AxesUnproject(AxesArr[HAxes[h]], m);
        }
        for (int b = 1; b < 25; b++) Bone(HumanBone[b], BoneDoF[b, 0], BoneDoF[b, 1], BoneDoF[b, 2]);
        for (int side = 0; side < 2; side++)
        {
            var hand = side == 0 ? LeftHand : RightHand; int off = 55 + side * 20;
            for (int i = 0; i < 15; i++)
            {
                int f = i / 3, ph = i % 3, b = off + f * 4;
                if (ph == 0) Bone(hand[i], -1, b + 1, b); else Bone(hand[i], -1, -1, b + 1 + ph);
            }
        }
        if (Hips >= 0)
        {
            // hips = RootX(pose) * inv(RootX(default)) * hipsT, the body translation normalised by the human scale
            var invQ = NQ.Conjugate(RootXQ);
            var relT = NV.Transform(_hipsTT - RootXT, invQ); var relQ = invQ * _hipsTQ;
            var gT = p.RootT * Scale + NV.Transform(relT, p.RootQ); var gQ = NQ.Normalize(p.RootQ * relQ);
            // into the hips parent's space (the root, normally identity)
            NV pt = NV.Zero; NQ pq = NQ.Identity;
            for (int n = Parent[Hips]; n >= 0; n = Parent[n]) { pt = lt[n] + NV.Transform(pt, lq[n]); pq = lq[n] * pq; }
            var ipq = NQ.Conjugate(pq);
            lt[Hips] = NV.Transform(gT - pt, ipq); lq[Hips] = NQ.Normalize(ipq * gQ);
        }
        foreach (var kv in p.Xf)
        {
            if (!ByHash.TryGetValue(kv.Key.path, out int ai)) continue;
            var v = kv.Value;
            switch (kv.Key.attr)
            {
                case 1: lt[ai] = new NV(v.X, v.Y, v.Z); break;
                case 2: { var q = new NQ(v.X, v.Y, v.Z, v.W); if (q.LengthSquared() > 1e-8f) lq[ai] = NQ.Normalize(q); break; }
                case 3: ls[ai] = new NV(v.X, v.Y, v.Z); break;
            }
        }
    }

    // Root-relative transforms from local ones (Unity space), parents first (the avatar skeleton is parent-ordered).
    public void Globals(NV[] lt, NQ[] lq, NV[] gt, NQ[] gq)
    {
        for (int i = 0; i < N; i++)
        {
            int pa = Parent[i];
            if (pa < 0) { gt[i] = lt[i]; gq[i] = lq[i]; }
            else { gt[i] = gt[pa] + NV.Transform(lt[i], gq[pa]); gq[i] = NQ.Normalize(gq[pa] * lq[i]); }
        }
    }
}

// A blended human pose: muscles, body root and the generic transform curves (twist bones, props).
public sealed class HumanPose
{
    public readonly float[] M = new float[HumanAvatar.MuscleCount];
    public NV RootT; public NQ RootQ = NQ.Identity;
    public readonly Dictionary<(uint path, int attr), System.Numerics.Vector4> Xf = new();
    float _w; System.Numerics.Vector4 _rq;
    readonly Dictionary<(uint, int), float> _xw = new();

    public void Begin() { Array.Clear(M); RootT = NV.Zero; _rq = default; _w = 0; Xf.Clear(); _xw.Clear(); }
    public void Add(HumanClip c, float t, float w)
    {
        if (w <= 1e-4f || c == null) return;
        c.Sample(t, out var rt, out var rq, _tmpM, _tmpX);
        for (int i = 0; i < M.Length; i++) M[i] += _tmpM[i] * w;
        RootT += rt * w;
        var q4 = new System.Numerics.Vector4(rq.X, rq.Y, rq.Z, rq.W);
        if (_w > 0 && System.Numerics.Vector4.Dot(q4, _rq) < 0) q4 = -q4;
        _rq += q4 * w; _w += w;
        foreach (var kv in _tmpX)
        {
            var v = kv.Value;
            if (Xf.TryGetValue(kv.Key, out var cur))
            {
                if (kv.Key.Item2 == 2 && System.Numerics.Vector4.Dot(cur, v) < 0) v = -v;
                Xf[kv.Key] = cur + v * w; _xw[kv.Key] += w;
            }
            else { Xf[kv.Key] = v * w; _xw[kv.Key] = w; }
        }
    }
    public void End()
    {
        if (_w <= 1e-6f) { RootQ = NQ.Identity; return; }
        float inv = 1f / _w;
        for (int i = 0; i < M.Length; i++) M[i] *= inv;
        RootT *= inv;
        RootQ = _rq.LengthSquared() > 1e-10f ? NQ.Normalize(new NQ(_rq.X, _rq.Y, _rq.Z, _rq.W)) : NQ.Identity;
        foreach (var k in Xf.Keys.ToList())
        {
            var v = Xf[k] / _xw[k];
            if (k.Item2 == 2 && v.LengthSquared() > 1e-10f) v = System.Numerics.Vector4.Normalize(v);
            Xf[k] = v;
        }
    }
    /// <summary>Bone clips: blend another pose's bones in by <paramref name="w"/> (all bones, or the hashes in <paramref name="only"/>).</summary>
    public void BlendBones(HumanPose o, float w, HashSet<uint> only)
    {
        foreach (var kv in o.Xf)
        {
            if (only != null && !only.Contains(kv.Key.path)) continue;
            var v = kv.Value;
            if (!Xf.TryGetValue(kv.Key, out var cur)) { Xf[kv.Key] = v; continue; }
            if (kv.Key.attr == 2 && System.Numerics.Vector4.Dot(cur, v) < 0) v = -v;
            v = cur + (v - cur) * w;
            Xf[kv.Key] = kv.Key.attr == 2 && v.LengthSquared() > 1e-10f ? System.Numerics.Vector4.Normalize(v) : v;
        }
    }
    readonly float[] _tmpM = new float[HumanAvatar.MuscleCount];
    readonly Dictionary<(uint, int), System.Numerics.Vector4> _tmpX = new();
}

// A humanoid AnimationClip decoded from its TypeTree (streamed hermite + dense + constant curves).
public sealed class HumanClip
{
    public string Name = ""; public float Start, Stop; public bool Loop;
    public float Length => Math.Max(1e-3f, Stop - Start);
    int _streamCount, _denseCount, _denseFrames, _denseCurves; float _denseRate, _denseBegin; float[] _dense, _const;
    float[][] _kt; float[][] _kc;   // streamed keys per curve: times, coefficients (a,b,c,d)
    readonly int[] _muscle = Enumerable.Repeat(-1, HumanAvatar.MuscleCount).ToArray();
    readonly int[] _root = Enumerable.Repeat(-1, 7).ToArray();   // RootT xyz, RootQ xyzw
    readonly List<(uint path, int attr, int curve)> _xf = new();
    List<(uint path, int attr, float[] v)> _bones;   // Ferrite: sampled bone tracks, evenly spread over the clip

    /// <summary>A clip of sampled bone tracks. Every clip gives all rotations and the moving bones' positions; a position
    /// that stays at the avatar's default is left out.</summary>
    public static HumanClip FromBones(string name, float length, bool loop, List<(string path, int attr, float[] v)> tracks, HumanAvatar av, Func<string, uint> hash)
    {
        var c = new HumanClip { Name = name, Start = 0f, Stop = length, Loop = loop, _kt = Array.Empty<float[]>(), _kc = Array.Empty<float[]>(), _dense = Array.Empty<float>(), _const = Array.Empty<float>(), _bones = new() };
        foreach (var (p, attr, v) in tracks)
        {
            uint h = hash(p);
            if (!av.ByHash.TryGetValue(h, out int bi)) continue;
            // the pelvis carries the body's height, the props the held item; other bones keep the skeleton's lengths
            if (attr == 1 && av.Parent[bi] >= 0 && !p.EndsWith("_prop", StringComparison.Ordinal)) continue;
            c._bones.Add((h, attr, v));
        }
        return c;
    }

    void SampleBones(float ph, Dictionary<(uint, int), System.Numerics.Vector4> xf)
    {
        foreach (var (path, attr, v) in _bones)
        {
            int ch = attr == 2 ? 4 : 3, n = v.Length / ch;
            float f = n > 1 ? Math.Clamp(ph / Length, 0f, 1f) * (n - 1) : 0f;
            int i0 = Math.Min((int)f, n - 1), i1 = Math.Min(i0 + 1, n - 1); float k = f - i0;
            var a = new System.Numerics.Vector4(v[i0 * ch], v[i0 * ch + 1], v[i0 * ch + 2], ch == 4 ? v[i0 * ch + 3] : 0f);
            if (k > 0f && i1 != i0)
            {
                var b = new System.Numerics.Vector4(v[i1 * ch], v[i1 * ch + 1], v[i1 * ch + 2], ch == 4 ? v[i1 * ch + 3] : 0f);
                if (ch == 4 && System.Numerics.Vector4.Dot(a, b) < 0) b = -b;
                a += (b - a) * k;
                if (ch == 4 && a.LengthSquared() > 1e-10f) a = System.Numerics.Vector4.Normalize(a);
            }
            xf[(path, attr)] = a;
        }
    }

    public int MuscleCurves => _muscle.Count(m => m >= 0);
    public bool IsHumanoid => _root[3] >= 0 || MuscleCurves > 0;
    public bool Fits(HumanAvatar av) => av?.Bones == true ? _bones != null || _xf.Count(x => x.attr == 2) >= 10 : IsHumanoid;
    public float Travel => (_driftEnd - _driftStart).Length() / Length;   // body travel per second (normalised human units)
    NV _driftStart, _driftEnd;   // root XZ over the clip, removed so loops stay in place

    public float Eval(int ci, float t)
    {
        if (ci < 0) return 0f;
        if (ci < _streamCount)
        {
            var kt = _kt[ci]; if (kt == null || kt.Length == 0) return 0f;
            int lo = 0, hi = kt.Length - 1;
            while (lo < hi) { int mid = (lo + hi + 1) >> 1; if (kt[mid] <= t) lo = mid; else hi = mid - 1; }
            var kc = _kc[ci]; int o = lo * 4;
            if (kt[lo] < -1e30f) return kc[o + 3];
            float dt = t - kt[lo];
            return ((kc[o] * dt + kc[o + 1]) * dt + kc[o + 2]) * dt + kc[o + 3];
        }
        ci -= _streamCount;
        if (ci < _denseCount)
        {
            if (_denseFrames == 0) return 0f;
            float f = Math.Clamp((t - _denseBegin) * _denseRate, 0f, _denseFrames - 1);
            int f0 = (int)f, f1 = Math.Min(f0 + 1, _denseFrames - 1);
            float a = _dense[f0 * _denseCurves + ci], b = _dense[f1 * _denseCurves + ci];
            return a + (b - a) * (f - f0);
        }
        ci -= _denseCount;
        return _const != null && ci < _const.Length ? _const[ci] : 0f;
    }

    static float[] Floats(object o) => o is IList l ? l.Cast<object>().Select(Convert.ToSingle).ToArray() : Array.Empty<float>();

    public static HumanClip Parse(OrderedDictionary k)
    {
        var c = new HumanClip { Name = k["m_Name"] as string ?? "" };
        if (k["m_MuscleClip"] is not OrderedDictionary mc) return null;
        c.Start = Convert.ToSingle(mc["m_StartTime"]); c.Stop = Convert.ToSingle(mc["m_StopTime"]);
        c.Loop = mc.Contains("m_LoopTime") && Convert.ToBoolean(mc["m_LoopTime"]);
        var data = (mc["m_Clip"] as OrderedDictionary)?["data"] as OrderedDictionary;
        if (data == null) return null;
        if (data["m_StreamedClip"] is OrderedDictionary sc)
        {
            c._streamCount = Convert.ToInt32(sc["curveCount"]);
            var words = (sc["data"] as IList)?.Cast<object>().Select(Convert.ToUInt32).ToArray() ?? Array.Empty<uint>();
            var bytes = new byte[words.Length * 4];
            Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length);
            var kt = new List<float>[c._streamCount]; var kc = new List<float>[c._streamCount];
            int pos = 0;
            while (pos + 8 <= bytes.Length)
            {
                float time = BitConverter.ToSingle(bytes, pos); int nk = BitConverter.ToInt32(bytes, pos + 4); pos += 8;
                for (int i = 0; i < nk && pos + 20 <= bytes.Length; i++, pos += 20)
                {
                    int ci = BitConverter.ToInt32(bytes, pos);
                    if ((uint)ci >= (uint)c._streamCount) continue;
                    (kt[ci] ??= new()).Add(time);
                    var l = kc[ci] ??= new();
                    for (int j = 0; j < 4; j++) l.Add(BitConverter.ToSingle(bytes, pos + 4 + j * 4));
                }
            }
            c._kt = kt.Select(l => l?.ToArray()).ToArray(); c._kc = kc.Select(l => l?.ToArray()).ToArray();
        }
        else { c._kt = Array.Empty<float[]>(); c._kc = Array.Empty<float[]>(); }
        if (data["m_DenseClip"] is OrderedDictionary dc)
        {
            c._denseFrames = Convert.ToInt32(dc["m_FrameCount"]); c._denseCurves = c._denseCount = Convert.ToInt32(dc["m_CurveCount"]);
            c._denseRate = Convert.ToSingle(dc["m_SampleRate"]); c._denseBegin = Convert.ToSingle(dc["m_BeginTime"]);
            c._dense = Floats(dc["m_SampleArray"]);
            if (c._dense.Length < c._denseFrames * c._denseCurves) c._denseFrames = c._denseCurves == 0 ? 0 : c._dense.Length / c._denseCurves;
        }
        if (data["m_ConstantClip"] is OrderedDictionary cc) c._const = Floats(cc["data"]);
        if ((k["m_ClipBindingConstant"] as OrderedDictionary)?["genericBindings"] is IList gbs)
        {
            int curve = 0;
            foreach (OrderedDictionary b in gbs)
            {
                int type = Convert.ToInt32(b["typeID"]), attr = unchecked((int)Convert.ToUInt32(b["attribute"])), custom = Convert.ToInt32(b["customType"]);
                int n = type == 4 ? (attr == 2 ? 4 : attr is 1 or 3 or 4 ? 3 : 1) : 1;
                if (type == 4 && attr is >= 1 and <= 3) c._xf.Add((Convert.ToUInt32(b["path"]), attr, curve));
                else if (type == 95 && custom == 8)
                {
                    // Animator curves: 0-6 motion T/Q, 7-13 root T/Q, 14-41 IK goals, 42-136 muscles
                    if (attr >= 7 && attr <= 13) c._root[attr - 7] = curve;
                    else if (attr >= 42 && attr < 42 + HumanAvatar.MuscleCount) c._muscle[attr - 42] = curve;
                }
                curve += n;
            }
        }
        c._driftStart = new NV(c.Eval(c._root[0], c.Start), 0, c.Eval(c._root[2], c.Start));
        c._driftEnd = new NV(c.Eval(c._root[0], c.Stop), 0, c.Eval(c._root[2], c.Stop));
        return c;
    }

    // t in clip seconds from Start (wrapped when looping, clamped otherwise).
    public void Sample(float t, out NV rootT, out NQ rootQ, float[] muscles, Dictionary<(uint, int), System.Numerics.Vector4> xf)
    {
        float len = Length;
        float ph = Loop ? ((t % len) + len) % len : Math.Clamp(t, 0f, len);
        if (_bones != null) { rootT = NV.Zero; rootQ = NQ.Identity; Array.Clear(muscles); xf.Clear(); SampleBones(ph, xf); return; }
        float tt = Start + ph;
        for (int i = 0; i < muscles.Length; i++) muscles[i] = Eval(_muscle[i], tt);
        rootT = new NV(Eval(_root[0], tt), Eval(_root[1], tt), Eval(_root[2], tt));
        // locomotion clips carry their forward travel in the body position: keep the sway, drop the travel
        var drift = _driftStart + (_driftEnd - _driftStart) * (ph / len);
        rootT -= drift;
        rootQ = _root[3] >= 0 ? new NQ(Eval(_root[3], tt), Eval(_root[4], tt), Eval(_root[5], tt), Eval(_root[6], tt)) : NQ.Identity;
        rootQ = rootQ.LengthSquared() > 1e-8f ? NQ.Normalize(rootQ) : NQ.Identity;
        xf.Clear();
        foreach (var (path, attr, curve) in _xf)
            xf[(path, attr)] = attr == 2 ? new System.Numerics.Vector4(Eval(curve, tt), Eval(curve + 1, tt), Eval(curve + 2, tt), Eval(curve + 3, tt))
                                          : new System.Numerics.Vector4(Eval(curve, tt), Eval(curve + 1, tt), Eval(curve + 2, tt), 0);
    }
}
