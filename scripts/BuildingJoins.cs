using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Quaternion = Godot.Quaternion;

namespace RustBuild;

// Building planner, part 3: neighbour-aware skins. A block's conditional models (foundation side trims, wall corner caps,
// roof joins / ridge lines, ramp ends, spiral stair tops) depend on its EntityLinks in the game. Links are rebuilt here
// from the same socket CanConnect the planner uses, and the ModelConditionTest_* classes are ported (Outside/Inside,
// wallpaper and variants keep the isolated answers). Skins are rebuilt for a placed block and its linked neighbours,
// on undo/redo of planner placements, and for every block with the panel's "Refresh joins" button.
public partial class Main
{
    sealed class BpConn { public Inst Ins; public BpDef Def; public BpSock Sock; public int Grade; public Quaternion Rot; }
    sealed class BpLinks
    {
        public Inst Ins; public BpDef Def; public int Grade; public Quaternion Rot; public string SkinName;
        public readonly Dictionary<string, List<BpConn>> ByName = new();
        public List<BpConn> Find(params string[] names) { foreach (var n in names) if (ByName.TryGetValue(n, out var l)) return l; return null; }
    }
    BpLinks _bpCondCtx;

    BpLinks BpComputeLinks(Inst ins)
    {
        var def = BpDefFor(InstPath(ins));
        if (def == null || !InstAlive(ins) || !ins.Node.IsInsideTree()) return null;
        var (p, q) = BpU(ins.Node.GlobalTransform);
        var L = new BpLinks { Ins = ins, Def = def, Grade = BlockGrade(ins), Rot = q };
        var near = BpNear(p, 14f).Where(i => i != ins).Select(i => (i, d: BpDefFor(InstPath(i)), t: BpU(i.Node.GlobalTransform))).ToList();
        foreach (var s in def.Socks)
        {
            var list = new List<BpConn>();
            foreach (var (oi, od, (op, oq)) in near)
                foreach (var os in od.Socks)
                    if (BpCanConnect(s, p, q, os, op, oq) || BpCanConnect(os, op, oq, s, p, q))
                        list.Add(new BpConn { Ins = oi, Def = od, Sock = os, Grade = BlockGrade(oi), Rot = oq });
            L.ByName.TryAdd(s.Name, list);
        }
        return L;
    }

    IEnumerable<Inst> BpLinkedBlocks(Inst ins) => BpComputeLinks(ins)?.ByName.Values.SelectMany(l => l).Select(c => c.Ins).Distinct() ?? Enumerable.Empty<Inst>();

    // Rebuild the skins of these blocks with their current links (undo-free: skins are derived state).
    void BpRefreshSkins(IEnumerable<Inst> blocks)
    {
        foreach (var ins in blocks.Distinct().ToList())
        {
            var L = BpComputeLinks(ins);
            if (L == null) continue;
            var bi = BlockInfoFor(null, L.Def.Path);
            if (bi == null) continue;
            string sp = BuildingSkinsSkinPath(ins.Node, bi, L.Def.Path, L.Grade) ?? BlockSkinPath(bi, L.Def.Path, L.Grade);   // BuildingSkins.cs
            if (sp == null) continue;
            L.SkinName = sp;
            _skinScan.Remove(sp);
            _bpCondCtx = L;
            try { ApplyBlockGrade(ins, L.Grade); }
            finally { _bpCondCtx = null; _skinScan.Remove(sp); }
        }
    }

    static float BpSignedAngle(Vector3 a, Vector3 b, Vector3 axis) { float ang = BpAngle(a, b); return a.Cross(b).Dot(axis) < 0f ? -ang : ang; }

    // Root-space rotation of a test's GameObject (PrefabAttribute.worldRotation).
    static Quaternion BpWorldRot(MonoBehaviour mb)
    {
        var q = Quaternion.Identity;
        if (!mb.m_GameObject.TryGet(out var go)) return q;
        go.EnsureLinks();
        var t = go.m_Transform;
        for (int guard = 0; t != null && guard < 32; guard++)
        {
            if (!t.m_Father.TryGet(out Transform parent)) break;   // the root's own transform is not part of worldRotation
            var lr = t.m_LocalRotation;
            q = new Quaternion(lr.X, lr.Y, lr.Z, lr.W) * q;
            t = parent;
        }
        return q.Normalized();
    }

    // Neighbour-aware ModelConditionTest_*; null = not modelled (caller uses the isolated answer).
    bool? BpCondTest(string cls, System.Collections.IDictionary t, MonoBehaviour mb)
    {
        var L = _bpCondCtx;
        if (L == null) return null;
        var fwd = L.Rot * BpFwd;
        bool Occupied(string n) { var l = L.Find(n); return l != null && l.Count > 0; }
        int F(string f, int d) { try { return t != null && t.Contains(f) && t[f] != null ? System.Convert.ToInt32(t[f]) : d; } catch { return d; } }
        bool WallTri(bool left)
        {
            foreach (var n in new[] { "wall/sockets/wall-female", "wall/sockets/floor-female/1", "wall/sockets/floor-female/2", "wall/sockets/floor-female/3", "wall/sockets/floor-female/4", left ? "wall/sockets/stability/1" : "wall/sockets/stability/2" })
                if (Occupied(n)) return false;
            var nb = L.Find("wall/sockets/neighbour/1");
            if (nb == null) return false;
            foreach (var c in nb)
            {
                var of = c.Rot * BpFwd; if (!left) of = -of;
                if (c.Def.Token == "roof" && BpAngle(fwd, of) < 10f) return true;
                if (c.Def.Token == "roof_triangle" && BpAngle(fwd, of) < 40f) return true;
            }
            return false;
        }
        bool WallCorner(bool left)
        {
            string tail = left ? "sockets/stability/2" : "sockets/stability/1";
            var l = L.Find("wall/" + tail, "wall.half/" + tail, "wall.low/" + tail, "wall.doorway/" + tail, "wall.window/" + tail);
            if (l == null) return false;
            bool res = false;
            foreach (var c in l)
            {
                float num = BpSignedAngle(fwd, c.Rot * BpFwd, Vector3.Up);
                if (c.Sock.Name.EndsWith(tail))
                {
                    if (left ? (num > -10f || num < -100f) : (num < 10f || num > 100f)) return false;
                    continue;
                }
                if (num < 10f && num > -10f) return false;
                if (left ? num < -10f : num > 10f) return false;
                if (c.Grade == L.Grade) res = true;
            }
            return res;
        }
        bool RoofEdge(bool top)
        {
            string a = top ? "5" : "3", b = top ? "6" : "4", ea = top ? "sockets/neighbour/3" : "sockets/neighbour/5", eb = top ? "sockets/neighbour/4" : "sockets/neighbour/6";
            var l1 = L.Find("roof/sockets/neighbour/" + a, "roof.triangle/sockets/neighbour/" + a);
            if (l1 == null) return false;
            bool f1 = l1.Any(c => c.Sock.Name.EndsWith(ea));
            var l2 = L.Find("roof/sockets/neighbour/" + b, "roof.triangle/sockets/neighbour/" + b);
            if (l2 == null) return false;
            bool f2 = l2.Any(c => c.Sock.Name.EndsWith(eb));
            return !(f1 && f2);
        }
        bool RoofSide(bool left)
        {
            int angle = F("angle", -1), shape = F("shape", -1);
            string mine = left ? "4" : "3", other = left ? "sockets/neighbour/3" : "sockets/neighbour/4";
            var l = L.Find("roof/sockets/neighbour/" + mine, "roof.triangle/sockets/neighbour/" + mine);
            if (l == null) return false;
            if (angle == -1) return !l.Any(c => c.Sock.Name.EndsWith(other));
            if (l.Count == 0) return false;
            bool res = false, convex = angle > 10;
            foreach (var c in l)
            {
                if (!c.Sock.Name.EndsWith(other) || (shape == 0 && !c.Sock.Name.StartsWith("roof/")) || (shape == 1 && !c.Sock.Name.StartsWith("roof.triangle/"))) continue;
                if (c.Grade != L.Grade) continue;
                float n2 = BpSignedAngle(fwd, c.Rot * BpFwd, Vector3.Up);
                if (!left) n2 = -n2;
                if (n2 < angle - 10 || n2 > angle + 10) { if (convex) return false; }
                else res = true;
            }
            return res;
        }
        string FoundationSocket(string kind)   // FoundationSide / Corner*: socket picked from the test's own orientation
        {
            var v = BpWorldRot(mb) * Vector3.Right;
            string s = "";
            bool tri = (L.SkinName ?? "").Contains("foundation.triangle");
            string pre = tri ? "foundation.triangle/sockets/" : "foundation/sockets/";
            string N(int i) => kind == "side" ? $"{pre}foundation-top/{i}" : $"{pre}corner/{i}-{kind}";
            if (tri)
            {
                if (v.Z < -0.9f) s = N(1);
                if (v.X < -0.1f) s = N(2);
                if (v.X > 0.1f) s = N(3);
                return s;
            }
            if (v.Z < -0.9f) s = N(1);
            if (v.Z > 0.9f) s = N(3);
            if (v.X < -0.9f) s = N(2);
            if (v.X > 0.9f) s = N(4);
            return s;
        }
        switch (cls.Substring("ModelConditionTest_".Length))
        {
            case "Wall": return !WallTri(true) && !WallTri(false);
            case "WallTriangleLeft": return WallTri(true);
            case "WallTriangleRight": return WallTri(false);
            case "WallCornerLeft": return WallCorner(true);
            case "WallCornerRight": return WallCorner(false);
            case "RoofTop": return RoofEdge(true);
            case "RoofBottom": return RoofEdge(false);
            case "RoofLeft": return RoofSide(true);
            case "RoofRight": return RoofSide(false);
            case "RoofTriangle": { var l = L.Find("roof/sockets/wall-female"); return l == null || l.Count == 0; }
            case "RampHigh": { var l = L.Find("ramp/sockets/block-male/1"); return l != null && l.Count == 0; }
            case "RampLow": { var l = L.Find("ramp/sockets/block-male/1"); return l != null && l.Count > 0; }
            case "FoundationSide":
            {
                var l = L.Find(FoundationSocket("side"));
                if (l == null) return false;
                return !l.Any(c => c.Def.Token != "foundation_steps" && c.Grade >= 2);
            }
            case "FoundationCornerLeft":
            case "FoundationCornerRight":
            {
                var l = L.Find(FoundationSocket(cls.EndsWith("Left") ? "l" : "r"));
                if (l == null) return false;
                return !l.Any(c => c.Def.Token == "foundation" || c.Def.Token == "foundation_triangle");
            }
            case "SpiralStairs":
            {
                var l = L.Find("block.stair.spiral/sockets/stairs-female/1", "block.stair.spiral.triangle/sockets/stairs-female/1");
                if (l == null) return false;
                if (l.Any(c => c.Grade == L.Grade)) return false;
                var f = L.Find("block.stair.spiral/sockets/floor-female/1", "block.stair.spiral.triangle/sockets/floor-female/1");
                return f == null || f.Count == 0;
            }
        }
        return null;
    }

    // Planner placement as one undo step that also re-joins the neighbours' skins on undo/redo.
    sealed class BpPlaceOp : IUndoable
    {
        readonly Main m; readonly IUndoable inner; readonly Inst ins; readonly List<Inst> nb;
        public string Label => "build " + System.IO.Path.GetFileNameWithoutExtension(ins.NewPath ?? "");
        public BpPlaceOp(Main m, IUndoable inner, Inst ins, List<Inst> nb) { this.m = m; this.inner = inner; this.ins = ins; this.nb = nb; }
        public void DoUndo() { inner.DoUndo(); m._bpBlocksStamp = -1; m.BpRefreshSkins(nb); }
        public void DoRedo() { inner.DoRedo(); m._bpBlocksStamp = -1; m.BpRefreshSkins(nb.Append(ins)); }
    }

}

public partial class Main
{
}
