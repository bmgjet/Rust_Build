using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;
using GQuat = Godot.Quaternion;

namespace RustBuild;

// Extra terrain / water triggers along the whole road tunnel.
public partial class Main
{
    // every mesh sample point of a piece in its local Unity frame (cached per piece key)
    readonly Dictionary<string, List<Vector3>> _rttPts = new();
    List<Vector3> RttPoints(RtlPiece pc)
    {
        if (_rttPts.TryGetValue(pc.Key, out var have)) return have;
        var pts = new List<Vector3>();
        var root = ResolveDataGo(pc.Path);
        void Walk(GameObject g, Transform3D parent, int d)
        {
            if (g == null || d > 4) return;
            g.EnsureLinks();
            var t = g.m_Transform; var xf = d > 0 && t != null ? parent * CvUnityXf(t) : parent;
            if (!g.m_IsActive && d > 0) return;
            if (g.m_MeshFilter?.m_Mesh != null && g.m_MeshFilter.m_Mesh.TryGet(out ASM m) && m.m_Name.StartsWith("road_tunnel") && m.m_Vertices != null && m.m_Indices != null)
            {
                var v = m.m_Vertices; int n = m.m_VertexCount;
                Vector3 V(int i) => xf * new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
                for (int i = 0; i + 2 < m.m_Indices.Count; i += 3)
                {
                    int i0 = (int)m.m_Indices[i], i1 = (int)m.m_Indices[i + 1], i2 = (int)m.m_Indices[i + 2];
                    if (i0 >= n || i1 >= n || i2 >= n) continue;
                    var a = V(i0); var b = V(i1); var c = V(i2);
                    float len = Mathf.Max((b - a).Length(), Mathf.Max((c - a).Length(), (c - b).Length()));
                    int k = System.Math.Clamp((int)Mathf.Ceil(len / 0.8f), 1, 120);
                    for (int u = 0; u <= k; u++)
                        for (int w = 0; w <= k - u; w++) pts.Add(a + (b - a) * (u / (float)k) + (c - a) * (w / (float)k));
                }
            }
            if (t != null) foreach (var cr in t.m_Children) if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, xf, d + 1);
        }
        if (root != null) Walk(root, Transform3D.Identity, 0);
        _rttPts[pc.Key] = pts;
        return pts;
    }

    // ---- the boxes ----
    // Each piece gets oriented boxes in its local frame: one along a straight or a portal, 6 m slices pitched to the floor
    // on a slope, 14 slices along the arc of a bend. A box spans the tunnel shell across (walls at ±6.5 m, portal opening
    // ±7.5 m) plus RttSide, from RttBelow under the lowest point of the piece to RttAbove over its roof, and runs RttEnd
    // past the piece's ends (RttMouth in front of a portal's headwall). The roof is buried by at least the Minimum cover
    // (1 m or more), so the box top stays in the ground over the tunnel; only the portals' front halves stand in the open,
    // where the box ends on the concrete hump. Straight runs merge into one box. Every box is placed twice: a
    // terrain_trigger_noenv (no terrain collision inside → no "inside terrain" kick) and a water_trigger_noenv (no water
    // inside a tunnel under the sea). Both are unit boxes, so the scale is the size.
    const string RttWaterPath = "assets/bundled/prefabs/modding/volumes_and_triggers/water_trigger_noenv.prefab";
    const float RttSide = 1f, RttBelow = 1f, RttAbove = 0.5f, RttEnd = 1f, RttMouth = 0.5f;
    sealed class RttBox { public Vector3 C, Size; public GQuat Q = GQuat.Identity; public float Keep; }   // Keep: how far the top may come down (to 0.3 m over the inside ceiling)

    static GQuat RttPitch(float deg) { float k = Mathf.DegToRad(deg) * 0.5f; return new GQuat(Mathf.Sin(k), 0, 0, Mathf.Cos(k)); }

    readonly Dictionary<string, List<RttBox>> _rttLocal = new();
    List<RttBox> RttPieceBoxes(RtlPiece pc)
    {
        if (_rttLocal.TryGetValue(pc.Key, out var have)) return have;
        var pts = RttPoints(pc); var res = new List<RttBox>();
        bool exit = pc.Key == "exit"; float wLim = exit ? 7.5f : 7f;
        if (pts.Count == 0) { _rttLocal[pc.Key] = res; return res; }
        if (pc.Key == "bend")
        {
            const int n = 14; const float R = 36f; float dth = Mathf.Pi * 0.5f / n;
            var lp = pts.Select(p => (th: Mathf.Atan2(p.Z, p.X + R), lat: new Godot.Vector2(p.X + R, p.Z).Length() - R, y: p.Y)).Where(q => Mathf.Abs(q.lat) <= wLim).ToList();
            float half = lp.Max(q => Mathf.Abs(q.lat));
            for (int i = 0; i < n; i++)
            {
                float t0 = -i * dth, t1 = -(i + 1) * dth, tm = (t0 + t1) * 0.5f;
                var sl = lp.Where(q => q.th <= t0 + 1e-3f && q.th >= t1 - 1e-3f).ToList();
                if (sl.Count == 0) continue;
                float lo = sl.Min(q => q.y) - RttBelow, hi = sl.Max(q => q.y) + RttAbove;
                float ceil = sl.Where(q => Mathf.Abs(q.lat) < 3f && q.y > 3f).Select(q => q.y).DefaultIfEmpty(hi).Min();
                float len = 2f * (R + half + RttSide) * Mathf.Sin(dth * 0.5f) + 1f, shift = 0;
                if (i == 0) { len += RttEnd; shift += RttEnd * 0.5f; }   // past end A (local +z side of the box)
                if (i == n - 1) { len += RttEnd; shift -= RttEnd * 0.5f; }   // past end B
                var c = new Vector3(-R + R * Mathf.Cos(tm), (lo + hi) * 0.5f, R * Mathf.Sin(tm));
                var q = RtlYawRoll(Mathf.RadToDeg(-tm), 0);   // box +z along the arc towards end A
                res.Add(new RttBox { C = c + q * new Vector3(0, 0, shift), Size = new Vector3(2f * (half + RttSide), hi - lo, len), Q = q, Keep = Mathf.Max(0, hi - ceil - 0.3f) });
            }
        }
        else
        {
            float L = pc.Key.StartsWith("slope") ? 72f : 36f; int n = pc.Key.StartsWith("slope") ? 12 : 1;
            var lp = pts.Where(p => Mathf.Abs(p.X) <= wLim).ToList();
            float half = lp.Max(p => Mathf.Abs(p.X));
            float Floor(float s) => lp.Where(p => Mathf.Abs(-p.Z - s) < 1f && Mathf.Abs(p.X) < 4f).Select(p => p.Y).DefaultIfEmpty(0f).Min();
            for (int i = 0; i < n; i++)
            {
                float s0 = L * i / n, s1 = L * (i + 1) / n, f0 = Floor(s0), f1 = Floor(s1), run = s1 - s0;
                var sl = lp.Where(p => -p.Z >= s0 - 1e-3f && -p.Z <= s1 + 1e-3f).ToList();
                if (sl.Count == 0) continue;
                float Line(float s) => f0 + (f1 - f0) * (s - s0) / run;
                float lo = sl.Min(p => p.Y - Line(-p.Z)) - RttBelow, hi = sl.Max(p => p.Y - Line(-p.Z)) + RttAbove;
                float ceil = sl.Where(p => Mathf.Abs(p.X) < 3f && p.Y - Line(-p.Z) > 3f).Select(p => p.Y - Line(-p.Z)).DefaultIfEmpty(hi).Min();
                float pitch = Mathf.Atan2(f1 - f0, run), cs = Mathf.Cos(pitch);
                float front = i == 0 ? (exit ? RttMouth : RttEnd) : 0.5f, back = i == n - 1 ? RttEnd : 0.5f;
                float sm = (s0 + s1) * 0.5f;
                var dir = new Vector3(0, f1 - f0, -run).Normalized();   // along the piece from end A to end B
                var up = new Vector3(0, cs, Mathf.Sin(pitch));           // perpendicular to the pitched floor
                var c = new Vector3(0, Line(sm), -sm) + up * ((lo + hi) * 0.5f * cs) + dir * ((back - front) * 0.5f);
                res.Add(new RttBox { C = c, Size = new Vector3(2f * (half + RttSide), (hi - lo) * cs + 0.2f, run / cs + front + back), Q = RttPitch(Mathf.RadToDeg(pitch)), Keep = Mathf.Max(0, (hi - ceil - 0.3f) * cs) });
            }
        }
        _rttLocal[pc.Key] = res;
        return res;
    }

    // world boxes (Unity space) of placed pieces; straight runs merged
    List<RttBox> RttWorldBoxes(IEnumerable<(RtlPiece pc, Vector3 pos, GQuat q)> pieces)
    {
        var list = new List<RttBox>();
        foreach (var (pc, pos, q) in pieces)
            foreach (var b in RttPieceBoxes(pc)) list.Add(new RttBox { C = pos + q * b.C, Size = b.Size, Q = (q * b.Q).Normalized() });
        // merge: same rotation (or turned 180°) and cross-section, centres on one line along the box axis, touching
        for (bool any = true; any;)
        {
            any = false;
            for (int i = 0; i < list.Count && !any; i++)
                for (int j = i + 1; j < list.Count && !any; j++)
                {
                    var a = list[i]; var b = list[j];
                    if (Mathf.Abs(a.Q.Dot(b.Q)) < 0.99999f || Mathf.Abs(a.Size.X - b.Size.X) > 0.05f || Mathf.Abs(a.Size.Y - b.Size.Y) > 0.05f) continue;
                    var ax = a.Q * new Vector3(0, 0, 1); var d = b.C - a.C; float along = d.Dot(ax);
                    if ((d - ax * along).Length() > 0.05f || Mathf.Abs(along) > (a.Size.Z + b.Size.Z) * 0.5f + 0.05f) continue;
                    float lo = Mathf.Min(-a.Size.Z * 0.5f, along - b.Size.Z * 0.5f), hi = Mathf.Max(a.Size.Z * 0.5f, along + b.Size.Z * 0.5f);
                    list[i] = new RttBox { C = a.C + ax * ((lo + hi) * 0.5f), Size = new Vector3(a.Size.X, a.Size.Y, hi - lo), Q = a.Q, Keep = Mathf.Min(a.Keep, b.Keep) };
                    list.RemoveAt(j); any = true;
                }
        }
        foreach (var b in list) RttUnderGround(b);
        return list;
    }

    // keeps the box top RttGroundGap under the ground over it (top face sampled every ~2 m): over a thin cover or beside
    // the sloped roof edges the full box could reach out of the ground, and inside a terrain trigger there is no terrain
    // collision, so players walking there would sink through the ground. It never comes lower than Keep allows (0.3 m
    // over the inside ceiling), so the inside of the tunnel stays covered.
    const float RttGroundGap = 0.5f;
    void RttUnderGround(RttBox b)
    {
        if (_heightRaw == null || b.Keep <= 0) return;
        int nx = System.Math.Max(2, (int)Mathf.Ceil(b.Size.X / 2f)), nz = System.Math.Max(2, (int)Mathf.Ceil(b.Size.Z / 2f));
        float drop = 0;
        for (int i = 0; i <= nx; i++)
            for (int k = 0; k <= nz; k++)
            {
                var w = b.C + b.Q * new Vector3((i / (float)nx - 0.5f) * b.Size.X, b.Size.Y * 0.5f, (k / (float)nz - 0.5f) * b.Size.Z);
                float g = RtlGround(w.X, w.Z);
                if (g < -1e4f) continue;
                drop = Mathf.Max(drop, w.Y - (g - RttGroundGap));
            }
        drop = Mathf.Min(drop, b.Keep);
        if (drop <= 0.01f) return;
        b.Size.Y -= drop; b.C -= b.Q * new Vector3(0, drop * 0.5f, 0); b.Keep -= drop;
    }

    static Vector3I RttKey(Vector3 c) => new((int)Mathf.Round(c.X), 0, (int)Mathf.Round(c.Z));   // by x / z: the height follows the ground (RttUnderGround)
    List<(string path, Vector3 pos, GQuat rot, Vector3 scale)> RttItems(List<RttBox> boxes, HashSet<(string, Vector3I)> skip = null)
    {
        var r = new List<(string, Vector3, GQuat, Vector3)>();
        foreach (var b in boxes)
            foreach (var path in new[] { RtlTrigPath, RttWaterPath })
                if (skip == null || !skip.Contains((path, RttKey(b.C)))) r.Add((path, b.C, b.Q, b.Size));
        return r;
    }

    List<RttBox> RttPlanBoxes(List<RtlPlan> plans) => RttWorldBoxes(plans.SelectMany(p => p.Items).Select(it => (it.P, it.Pos, RtlYawRoll(it.Yaw, 0))));

    // ---- road tunnels already on the map ----
    static string RttKeyOf(string path)
    {
        if (path == null || !path.StartsWith(RtlRoot, System.StringComparison.OrdinalIgnoreCase)) return null;
        string f = path.Substring(RtlRoot.Length).ToLowerInvariant();
        return f.StartsWith("str_") ? "str" : f.StartsWith("slope_a") ? "slope_a" : f.StartsWith("slope_b") ? "slope_b" : f.StartsWith("bend_") ? "bend" : f.StartsWith("exit_") ? "exit" : null;
    }

    // Unity position + rotation of an instance (inverse of UnityToGodotXf)
    static (Vector3 pos, GQuat q) RttUnityXf(Node3D n)
    {
        var g = n.GlobalTransform; var gq = g.Basis.GetRotationQuaternion();
        return (new Vector3(g.Origin.X, g.Origin.Y, -g.Origin.Z), new GQuat(-gq.X, -gq.Y, gq.Z, gq.W).Normalized());
    }

    static bool RttAlive(Inst ins) => ins != null && !ins.Deleted && ins.Node != null && GodotObject.IsInstanceValid(ins.Node) && ins.Node.IsInsideTree();

    // adds the triggers to every road tunnel piece on the map (ones already there are not doubled); one undo step
    public async System.Threading.Tasks.Task<string> RttAddToMap()
    {
        if (world == null || bundles == null) return "no map";
        var pieces = new List<(RtlPiece, Vector3, GQuat)>();
        var have = new HashSet<(string, Vector3I)>();
        foreach (var ins in instances)
        {
            if (!RttAlive(ins)) continue;
            string path = InstPath(ins);
            if (path == RtlTrigPath || path == RttWaterPath) { have.Add((path, RttKey(RttUnityXf(ins.Node).pos))); continue; }
            string key = RttKeyOf(path); if (key == null) continue;
            var pc = RtlGet(key); if (pc == null) continue;
            var (pos, q) = RttUnityXf(ins.Node);
            pieces.Add((pc, pos, q));
        }
        if (pieces.Count == 0) return "no road tunnel pieces on this map";
        var items = RttItems(RttWorldBoxes(pieces), have);
        if (items.Count == 0) return $"{pieces.Count} road tunnel pieces: they already have all their triggers";
        var ops = new List<IUndoable>(); var made = new List<Inst>();
        if (!await RtlPlaceItemsQ(items, 0, null, false, ops, made) || ops.Count == 0) return "nothing placed";
        Push(new CompositeOp($"road tunnel triggers ({made.Count} prefabs)", ops));
        _rttLastMade = made;
        return $"added {made.Count(m => m.NewPath == RtlTrigPath)} terrain and {made.Count(m => m.NewPath == RttWaterPath)} water triggers to {pieces.Count} road tunnel pieces";
    }
    List<Inst> _rttLastMade = new();

    static bool RttInFront(Vector3 pos, GQuat q, Vector3 u) { var l = q.Inverse() * (u - pos); return l.Z > RtlSplitZ - RtlBlockBack - 1f && l.Z < 2f && Mathf.Abs(l.X) < 20f; }





}
