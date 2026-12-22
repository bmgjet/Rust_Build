using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Specialized;
using GTransform = Godot.Transform3D;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Node = Godot.Node;

namespace RustBuild;

// Door entities (door.hinged.*, hatches, vents, elevator doors) carry an Animator whose "open"/"close" clips move the
// hinge bones; the game plays them through the Door entity. Clips are decoded from the muscle clip (streamed hermite +
// dense + constant curves, generic Transform bindings by CRC32 path hash) and applied to the built nodes.
public partial class Main
{
    sealed class AnimClip
    {
        public string Name; public float Start, Stop;
        public Dictionary<int, List<(float t, float a, float b, float c, float d)>> Streamed = new();
        public int DenseFrames, DenseCurves, StreamCount, DenseCount; public float DenseRate, DenseBegin; public float[] Dense, Const;
        public List<(Node3D node, int attr, int curve)> Binds = new();
        public float Eval(int ci, float t)
        {
            if (ci < StreamCount)
            {
                if (!Streamed.TryGetValue(ci, out var keys) || keys.Count == 0) return 0f;
                var k = keys[0];
                for (int i = 1; i < keys.Count && keys[i].t <= t; i++) k = keys[i];
                if (k.t < -1e30f) return k.d;
                float dt = t - k.t;
                return ((k.a * dt + k.b) * dt + k.c) * dt + k.d;
            }
            ci -= StreamCount;
            if (ci < DenseCount)
            {
                if (DenseFrames == 0) return 0f;
                float f = Mathf.Clamp((t - DenseBegin) * DenseRate, 0f, DenseFrames - 1);
                int f0 = (int)f, f1 = Math.Min(f0 + 1, DenseFrames - 1);
                return Mathf.Lerp(Dense[f0 * DenseCurves + ci], Dense[f1 * DenseCurves + ci], f - f0);
            }
            ci -= DenseCount;
            return Const != null && ci < Const.Length ? Const[ci] : 0f;
        }
    }

    sealed class AnimDoor
    {
        public Node3D Host; public GameObject Go; public bool Loaded, IsDoor; public string Why = "";
        public AnimClip OpenClip, CloseClip;
        public Dictionary<Node3D, GTransform> Rest = new();
        public List<Node3D> Blockers = new();
        public List<DoorSkin> Skins = new();
        public bool Open, Playing, Closing; public float T, Speed = 1f;
    }

    readonly List<(Node3D host, GameObject go)> _animHosts = new();
    readonly Dictionary<Node3D, AnimDoor> _animDoors = new();
    readonly List<AnimDoor> _animActive = new();
    readonly HashSet<Node3D> _blockedHosts = new();

    static uint[] _crcTable;
    static uint Crc32(string s)
    {
        if (_crcTable == null)
        {
            _crcTable = new uint[256];
            for (uint i = 0; i < 256; i++) { uint c = i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; _crcTable[i] = c; }
        }
        uint crc = 0xFFFFFFFFu;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(s)) crc = _crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    static IEnumerable<GameObject> GoChildren(GameObject g)
    {
        if (g != null && g.m_Transform == null) g.EnsureLinks();   // the Ferrite shim's objects are linked on use
        if (g?.m_Transform == null) yield break;
        foreach (var cr in g.m_Transform.m_Children)
            if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg))
            {
                if (cg.m_Transform == null) cg.EnsureLinks();
                yield return cg;
            }
    }

    static GameObject GoFather(GameObject g)
        => g?.m_Transform?.m_Father != null && g.m_Transform.m_Father.TryGet(out AssetStudio.Transform ft) && ft.m_GameObject.TryGet<GameObject>(out var fg) ? fg : null;

    static bool GoHasScript(GameObject g, string cls)
    {
        if (g == null) return false;
        g.EnsureLinks();
        foreach (var cp in g.m_Components)
            if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == cls) return true;
        return false;
    }

    // path hash (relative to the animator GameObject) -> built node, walking GameObjects and nodes in parallel
    static Dictionary<uint, Node3D> AnimNodeMap(GameObject root, Node3D rootNode, List<(GameObject go, Node3D node)> pairs = null)
    {
        var map = new Dictionary<uint, Node3D> { [Crc32("")] = rootNode };
        var paths = new List<KeyValuePair<string, Node3D>>();
        pairs?.Add((root, rootNode));
        void Walk(GameObject g, Node3D n, string path)
        {
            var used = new HashSet<Node>();
            foreach (var cg in GoChildren(g))
            {
                var nm = (cg.m_Name ?? "").ValidateNodeName();
                Node3D cn = null;
                foreach (var ch in n.GetChildren()) if (ch is Node3D c3 && !used.Contains(c3) && c3.Name == nm) { cn = c3; break; }
                if (cn == null) continue;
                used.Add(cn);
                var p = path.Length == 0 ? cg.m_Name : path + "/" + cg.m_Name;
                map.TryAdd(Crc32(p), cn);
                paths.Add(new(p, cn));
                pairs?.Add((cg, cn));
                Walk(cg, cn, p);
            }
        }
        Walk(root, rootNode, "");
        // clips authored on a slightly different hierarchy (elevator doors): also accept path suffixes
        foreach (var kv in paths)
        {
            var parts = kv.Key.Split('/');
            for (int i = 1; i < parts.Length; i++) map.TryAdd(Crc32(string.Join("/", parts, i, parts.Length - i)), kv.Value);
        }
        return map;
    }

    static float[] FloatList(object o) => o is System.Collections.IList l ? l.Cast<object>().Select(Convert.ToSingle).ToArray() : Array.Empty<float>();

    static AnimClip ReadAnimClip(OrderedDictionary k, Dictionary<uint, Node3D> nodes)
    {
        var clip = new AnimClip { Name = k["m_Name"] as string ?? "" };
        if (k["m_MuscleClip"] is not OrderedDictionary mc) return null;
        clip.Start = Convert.ToSingle(mc["m_StartTime"]); clip.Stop = Convert.ToSingle(mc["m_StopTime"]);
        var data = ((mc["m_Clip"] as OrderedDictionary)?["data"]) as OrderedDictionary;
        if (data == null) return null;
        if (data["m_StreamedClip"] is OrderedDictionary sc)
        {
            clip.StreamCount = Convert.ToInt32(sc["curveCount"]);
            var words = (sc["data"] as System.Collections.IList)?.Cast<object>().Select(Convert.ToUInt32).ToArray() ?? Array.Empty<uint>();
            var bytes = new byte[words.Length * 4];
            Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length);
            int pos = 0;
            while (pos + 8 <= bytes.Length)
            {
                float time = BitConverter.ToSingle(bytes, pos); int nk = BitConverter.ToInt32(bytes, pos + 4); pos += 8;
                for (int i = 0; i < nk && pos + 20 <= bytes.Length; i++, pos += 20)
                {
                    int ci = BitConverter.ToInt32(bytes, pos);
                    if (!clip.Streamed.TryGetValue(ci, out var lst)) clip.Streamed[ci] = lst = new();
                    lst.Add((time, BitConverter.ToSingle(bytes, pos + 4), BitConverter.ToSingle(bytes, pos + 8), BitConverter.ToSingle(bytes, pos + 12), BitConverter.ToSingle(bytes, pos + 16)));
                }
            }
        }
        if (data["m_DenseClip"] is OrderedDictionary dc)
        {
            clip.DenseFrames = Convert.ToInt32(dc["m_FrameCount"]); clip.DenseCurves = clip.DenseCount = Convert.ToInt32(dc["m_CurveCount"]);
            clip.DenseRate = Convert.ToSingle(dc["m_SampleRate"]); clip.DenseBegin = Convert.ToSingle(dc["m_BeginTime"]);
            clip.Dense = FloatList(dc["m_SampleArray"]);
            if (clip.Dense.Length < clip.DenseFrames * clip.DenseCurves) clip.DenseFrames = clip.DenseCurves == 0 ? 0 : clip.Dense.Length / clip.DenseCurves;
        }
        if (data["m_ConstantClip"] is OrderedDictionary cc) clip.Const = FloatList(cc["data"]);
        if ((k["m_ClipBindingConstant"] as OrderedDictionary)?["genericBindings"] is System.Collections.IList gbs)
        {
            int curve = 0;
            foreach (OrderedDictionary b in gbs)
            {
                int type = Convert.ToInt32(b["typeID"]); int attr = Convert.ToInt32(b["attribute"]);
                int n = type == 4 ? (attr == 2 ? 4 : attr is 1 or 3 or 4 ? 3 : 1) : 1;
                if (type == 4 && attr >= 1 && attr <= 4 && nodes.TryGetValue(Convert.ToUInt32(b["path"]), out var node)) clip.Binds.Add((node, attr, curve));
                curve += n;
            }
        }
        return clip;
    }

    void LoadAnimDoor(AnimDoor d)
    {
        d.Loaded = true;
        try
        {
            var go = d.Go;
            var father = GoFather(go);
            d.IsDoor = GoHasScript(go, "Door") || GoHasScript(father, "Door") || GoHasScript(GoFather(father), "Door");
            if (!d.IsDoor) { d.Why = "no Door"; return; }
            var ad = go.m_Animator.ToType();
            if (ad?["m_Controller"] is not OrderedDictionary cp) { d.Why = "no controller"; return; }
            var cref = new PPtr<AssetStudio.Object>(Convert.ToInt32(cp["m_FileID"]), Convert.ToInt64(cp["m_PathID"]), go.m_Animator.assetsFile);
            AssetStudio.Object ctrl = null;
            bool shim = _fShimFile != null && go.assetsFile == _fShimFile;
            if (!shim && !cref.TryGet(out ctrl)) { d.Why = "controller unresolved"; return; }
            var pairs = new List<(GameObject go, Node3D node)>();
            var nodes = AnimNodeMap(go, d.Host, pairs);
            void Take(AnimClip clip)
            {
                if (clip == null || clip.Binds.Count == 0) return;
                var nm = clip.Name.ToLowerInvariant();
                if (nm.Contains("close")) d.CloseClip ??= clip;
                else if (nm.Contains("open") && !nm.Contains("reverse")) d.OpenClip ??= clip;
            }
            var seen = new HashSet<long>();
            if (shim) foreach (var c in FerriteControllerClips(cref.m_PathID, nodes)) Take(c);   // FerritePlay.cs
            else if (ctrl.ToType()?["m_AnimationClips"] is System.Collections.IList clips)
                foreach (OrderedDictionary c in clips)
                {
                    var pr = new PPtr<AssetStudio.Object>(Convert.ToInt32(c["m_FileID"]), Convert.ToInt64(c["m_PathID"]), ctrl.assetsFile);
                    if (!pr.TryGet(out var co) || !seen.Add(co.m_PathID)) continue;
                    Take(ReadAnimClip(co.ToType(), nodes));
                }
            if (d.OpenClip == null) { d.Why = "no open clip"; return; }
            foreach (var b in d.OpenClip.Binds.Concat(d.CloseClip?.Binds ?? new())) d.Rest.TryAdd(b.node, b.node.Transform);
            // closed-only blockers next to the door (door.hinged.NMS_hatch_blocker): off while the door is open
            if (d.Host.GetParent() is Node par)
            {
                string dn = d.Host.Name.ToString().ToLowerInvariant();
                string pre = dn.Substring(0, Math.Min(dn.Length, 12));
                foreach (var ch in par.GetChildren())
                    if (ch is Node3D s3 && s3 != d.Host && s3.Name.ToString().ToLowerInvariant() is var sn && sn.Contains("blocker") && sn.StartsWith(pre)) d.Blockers.Add(s3);
            }
            BuildDoorSkins(d, pairs);
            d.Speed = Mathf.Max(1f, (d.OpenClip.Stop - d.OpenClip.Start) / 4f);   // long security-door clips (19 s) sped up to ~4 s
            d.Why = $"open={d.OpenClip.Name}({d.OpenClip.Stop - d.OpenClip.Start:F1}s, {d.OpenClip.Binds.Count} binds) close={d.CloseClip?.Name ?? "-"} blockers={d.Blockers.Count} skins={d.Skins.Count}";
        }
        catch (Exception e) { d.Why = "EX " + e.Message; d.OpenClip = null; }
    }

    static void ApplyAnimPose(AnimClip clip, float t, Dictionary<Node3D, GTransform> rest)
    {
        var pose = new Dictionary<Node3D, (Vector3 p, Godot.Quaternion q, Vector3 s)>();
        foreach (var b in clip.Binds)
        {
            if (!GodotObject.IsInstanceValid(b.node)) continue;
            if (!pose.TryGetValue(b.node, out var cur))
            {
                var r = rest.TryGetValue(b.node, out var rt) ? rt : b.node.Transform;
                cur = (r.Origin, r.Basis.GetRotationQuaternion(), r.Basis.Scale);
            }
            float E(int i) => clip.Eval(b.curve + i, t);
            switch (b.attr)
            {
                case 1: cur.p = new Vector3(E(0), E(1), -E(2)); break;
                case 2: { var q = new Godot.Quaternion(-E(0), -E(1), E(2), E(3)); if (q.LengthSquared() > 1e-8f) cur.q = q.Normalized(); break; }
                case 3: cur.s = new Vector3(E(0), E(1), E(2)); break;
                case 4:
                {
                    // Unity euler (degrees, applied Z, X, Y) -> Unity quaternion -> Godot
                    var uq = new Godot.Quaternion(Vector3.Up, Mathf.DegToRad(E(1))) * new Godot.Quaternion(Vector3.Right, Mathf.DegToRad(E(0))) * new Godot.Quaternion(Vector3.Back, Mathf.DegToRad(E(2)));
                    cur.q = new Godot.Quaternion(-uq.X, -uq.Y, uq.Z, uq.W).Normalized(); break;
                }
            }
            pose[b.node] = cur;
        }
        foreach (var kv in pose)
        {
            var basis = new Basis(kv.Value.q);
            if (!kv.Value.s.IsEqualApprox(Vector3.One)) basis = basis.ScaledLocal(kv.Value.s);
            kv.Key.Transform = new GTransform(basis, kv.Value.p);
        }
    }

    AnimDoor FindAnimDoor(Node from)
    {
        for (Node n = from; n != null && n != world; n = n.GetParent())
            if (n is Node3D n3)
            {
                if (!_animDoors.TryGetValue(n3, out var d))
                {
                    int ix = _animHosts.FindIndex(h => h.host == n3);
                    if (ix < 0) continue;
                    _animDoors[n3] = d = new AnimDoor { Host = n3, Go = _animHosts[ix].go };
                }
                if (!d.Loaded) LoadAnimDoor(d);
                if (d.IsDoor && d.OpenClip != null) return d;
            }
        return null;
    }

    // E without a collider hit on a door: the animated door whose meshes lie closest to the view ray
    AnimDoor NearestAnimDoor(Vector3 from, Vector3 dir, float maxDist)
    {
        AnimDoor best = null; float bestD = maxDist;
        foreach (var (host, go) in _animHosts)
        {
            if (!GodotObject.IsInstanceValid(host) || !host.IsInsideTree() || host.GlobalPosition.DistanceTo(from) > maxDist + 6f) continue;
            foreach (var mi in host.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(host as MeshInstance3D))
            {
                if (mi == null) continue;
                var c = mi.GlobalTransform * mi.GetAabb().GetCenter();
                var to = c - from; float along = to.Dot(dir);
                if (along <= 0 || along >= bestD || (to - dir * along).Length() > 1.2f) continue;
                var d = FindAnimDoor(host);
                if (d != null && d.Host == host) { bestD = along; best = d; }
            }
        }
        return best;
    }

    // PlayInteract hook: true when an animated door was toggled.
    bool TryToggleAnimDoor(Godot.Collections.Dictionary hit, Vector3 from, Vector3 dir)
    {
        AnimDoor d = null;
        if (hit.Count > 0 && hit["collider"].AsGodotObject() is Node col && col.HasMeta("hostPath"))
            d = FindAnimDoor(GetNodeOrNull<Node3D>(col.GetMeta("hostPath").AsNodePath()));
        d ??= NearestAnimDoor(from, dir, 3.5f);
        if (d == null) return false;
        if (LockGate(d.Host)) return true;   // DoorLocks.cs: locked door
        ToggleAnimDoor(d);
        if (d.Playing && !d.Closing) TpDoorOpened(d.Host, d);   // TeleportDoors.cs: a linked door teleports the player
        return true;
    }

    static AnimClip CurClip(AnimDoor d) => d.Closing && d.CloseClip != null ? d.CloseClip : d.OpenClip;

    void ToggleAnimDoor(AnimDoor d)
    {
        foreach (var kv in d.Rest) _doorClosed.TryAdd(kv.Key, kv.Value);   // ExitPlayMode restores the closed pose
        bool opening = !(d.Open || (d.Playing && !d.Closing));
        float frac = 0f;
        if (d.Playing) { var oc = CurClip(d); frac = Mathf.Clamp((d.T - oc.Start) / Mathf.Max(1e-3f, oc.Stop - oc.Start), 0f, 1f); }
        bool wasReverse = d.Playing && d.Closing && d.CloseClip == null;
        d.Closing = !opening;
        var nc = CurClip(d);
        bool reverse = d.Closing && d.CloseClip == null;
        if (!d.Playing) d.T = reverse ? nc.Stop : nc.Start;
        else
        {
            // reversing mid-way: same open fraction when the same clip runs backwards, mirrored when switching clips
            float f = (reverse || wasReverse) ? frac : 1f - frac;
            d.T = nc.Start + f * (nc.Stop - nc.Start);
        }
        d.Playing = true;
        if (!_animActive.Contains(d)) _animActive.Add(d);
        if (opening) foreach (var b in d.Blockers) _blockedHosts.Add(b); else foreach (var b in d.Blockers) _blockedHosts.Remove(b);
        PlayEnforceBlockers();
        GD.Print($"[play] door '{d.Host.Name}' {(opening ? "opening" : "closing")} ({d.Why})");
    }

    void DoorAnimTick(float dt)
    {
        for (int i = _animActive.Count - 1; i >= 0; i--)
        {
            var d = _animActive[i];
            if (!GodotObject.IsInstanceValid(d.Host)) { _animActive.RemoveAt(i); continue; }
            var clip = CurClip(d);
            bool reverse = d.Closing && d.CloseClip == null;
            d.T += (reverse ? -dt : dt) * d.Speed;
            bool done = reverse ? d.T <= clip.Start : d.T >= clip.Stop;
            d.T = Mathf.Clamp(d.T, clip.Start, clip.Stop);
            ApplyAnimPose(clip, d.T, d.Rest);
            if (done)
            {
                d.Playing = false; d.Open = !d.Closing;
                if (!d.Open) foreach (var kv in d.Rest) if (GodotObject.IsInstanceValid(kv.Key)) kv.Key.Transform = kv.Value;
                _animActive.RemoveAt(i);
            }
            ReskinDoor(d, done);
            SyncBodiesUnder(d.Host);
        }
    }

    void PlayEnforceBlockers()
    {
        foreach (var kv in _playBodies)
        {
            var b = kv.Value; if (b == null || !GodotObject.IsInstanceValid(b) || !GodotObject.IsInstanceValid(kv.Key.Host)) continue;
            bool off = false;
            foreach (var h in _blockedHosts) if (GodotObject.IsInstanceValid(h) && (h == kv.Key.Host || h.IsAncestorOf(kv.Key.Host))) { off = true; break; }
            b.CollisionLayer = off ? 0u : 1u;
        }
    }



}
