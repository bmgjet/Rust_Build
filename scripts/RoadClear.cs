extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using WGen = wg::RustWorldGen;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;
using GAABB = Godot.Aabb;
using Node = Godot.Node;

namespace RustBuild;

// gen28: roads and rails kept clear.
//   • RustWorldGen RoadGuard refuses every generator spawn whose footprint reaches a road / rail surface (path width / 2 + 1 m).
//   • The final pass here (end of every New Procedural Map / Rerun Generation Steps run, after the custom prefabs, caves,
//     dungeons, tunnels and bridges) checks what is left on the map: generated props (autospawn decor, resources,
//     collectables, monument maintainables such as the water treatment pipe access points, substations, bus stops, nature)
//     standing on a road or rail. Props are moved sideways off the surface (same height above the ground, not into water,
//     onto another road or a monument); natural decor (trees, bushes, rocks, logs, ores) and props with no free spot nearby
//     are removed. Monuments (they bring their own road pieces), power line pieces, train tunnel entrances, road / rail
//     structures (tunnels, bridges, road pieces), modding volumes and anything underground are left alone.
public partial class Main
{
    public string RoadClearLastClear = "";
    const float RcMargin = 0.5f, RcInset = 0.25f, RcCell = 32f;

    sealed class RcSeg { public Vector2 A, B; public float Hw; public bool Rail; public string Name; }

    List<RcSeg> RcSegments()
    {
        var res = new List<RcSeg>();
        foreach (var pd in _world?.paths ?? new List<RustBuild.MapIO.PathData>())
        {
            string nm = pd?.name ?? "";
            bool road = nm.StartsWith("Road", System.StringComparison.OrdinalIgnoreCase), rail = nm.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase);
            if (pd?.nodes == null || pd.nodes.Length < 2 || !(road || rail)) continue;
            float hw = Mathf.Max(1f, pd.width * 0.5f);
            for (int k = 0; k + 1 < pd.nodes.Length; k++)
                res.Add(new RcSeg { A = new Vector2(pd.nodes[k].x, pd.nodes[k].z), B = new Vector2(pd.nodes[k + 1].x, pd.nodes[k + 1].z), Hw = hw, Rail = rail, Name = nm });
        }
        return res;
    }

    static Dictionary<(int, int), List<int>> RcGrid(List<RcSeg> segs, float pad)
    {
        var g = new Dictionary<(int, int), List<int>>();
        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i]; float r = s.Hw + pad;
            for (int x = (int)Mathf.Floor((Mathf.Min(s.A.X, s.B.X) - r) / RcCell); x <= (int)Mathf.Floor((Mathf.Max(s.A.X, s.B.X) + r) / RcCell); x++)
                for (int z = (int)Mathf.Floor((Mathf.Min(s.A.Y, s.B.Y) - r) / RcCell); z <= (int)Mathf.Floor((Mathf.Max(s.A.Y, s.B.Y) + r) / RcCell); z++)
                    (g.TryGetValue((x, z), out var l) ? l : g[(x, z)] = new List<int>()).Add(i);
        }
        return g;
    }

    static float RcSegDist(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a; float l2 = ab.LengthSquared();
        float t = l2 < 1e-6f ? 0 : Mathf.Clamp((p - a).Dot(ab) / l2, 0, 1);
        return (a + ab * t - p).Length();
    }

    // distance from a convex quad (corners in order) to a segment, 0 when they touch
    static float RcQuadDist(Vector2[] q, Vector2 a, Vector2 b)
    {
        bool In(Vector2 p)
        {
            bool pos = false, neg = false;
            for (int i = 0; i < 4; i++) { var u = q[i]; var v = q[(i + 1) & 3]; float c = (v.X - u.X) * (p.Y - u.Y) - (v.Y - u.Y) * (p.X - u.X); if (c > 0) pos = true; else if (c < 0) neg = true; }
            return !(pos && neg);
        }
        if (In(a) || In(b)) return 0f;
        float best = float.MaxValue;
        for (int i = 0; i < 4; i++)
        {
            var u = q[i]; var v = q[(i + 1) & 3];
            if (RoadClearSegCross(u, v, a, b)) return 0f;
            best = Mathf.Min(best, Mathf.Min(Mathf.Min(RcSegDist(u, a, b), RcSegDist(v, a, b)), Mathf.Min(RcSegDist(a, u, v), RcSegDist(b, u, v))));
        }
        return best;
    }

    static bool RoadClearSegCross(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        static float D(Vector2 o, Vector2 p, Vector2 q) => (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
        float d1 = D(a, b, c), d2 = D(a, b, d), d3 = D(c, d, a), d4 = D(c, d, b);
        return (d1 > 0) != (d2 > 0) && (d3 > 0) != (d4 > 0);
    }

    // which map prefabs the pass looks at: 0 = leave alone, 1 = remove when on a road, 2 = move off (remove if no spot)
    static int RcKind(string p)
    {
        if (p == null) return 0;
        string l = p.ToLowerInvariant();
        if (l.Contains("powerline") || l.Contains("train_tunnel") || l.Contains("riversound") || l.Contains("/modding/") || l.Contains("volumes_and_triggers")
            || l.Contains("bridge") || l.Contains("road_tunnel") || l.Contains("/roads/") || l.Contains("/train_tracks/")) return 0;
        if (l.Contains("/autospawn/monument/maintainables/") || l.Contains("/autospawn/power substations/") || l.Contains("/autospawn/decor/busstop/") || l.Contains("/autospawn/decor/roadside/")) return 2;
        if (l.Contains("/autospawn/monument/")) return 0;
        if (l.Contains("/autospawn/") || l.Contains("/content/nature/") || l.Contains("/foliage/") || l.Contains("bush") || l.Contains("/trees/")) return 1;
        return 0;
    }

    static bool RcNatural(string p)
    {
        string l = p.ToLowerInvariant();
        return l.Contains("/resource/") || l.Contains("/collectable/") || l.Contains("/trees/") || l.Contains("bush") || l.Contains("/foliage/") || l.Contains("clutter") || l.Contains("/nature/");
    }

    // local mesh box (Godot, relative to the instance root) per prefab path, from the first instance seen
    readonly Dictionary<string, GAABB?> _rcLocalBox = new();
    GAABB? RcLocalBox(Inst ins, string p)
    {
        if (_rcLocalBox.TryGetValue(p, out var have)) return have;
        GAABB b = default; bool any = false;
        void Walk(Node n, GTransform xf)
        {
            foreach (var ch in n.GetChildren())
            {
                if (ch is not Node3D c3) continue;
                var cxf = xf * c3.Transform; string nm = c3.Name.ToString();
                if (c3 is MeshInstance3D mi && mi.Mesh != null && c3.Visible && nm.IndexOf("LOD1") < 0 && nm.IndexOf("LOD2") < 0 && nm.IndexOf("LOD3") < 0)
                { var w = cxf * mi.Mesh.GetAabb(); b = any ? b.Merge(w) : w; any = true; }
                Walk(c3, cxf);
            }
        }
        Walk(ins.Node, GTransform.Identity);
        return _rcLocalBox[p] = any ? b : null;
    }

    /// <summary>Footprint (Unity x / z quad) the pass tests: natural decor by its trunk (pivot ± 0.8 m), props by their own
    /// mesh box turned with them (a world-axis box of a turned prop reaches far past it).</summary>
    bool RcFootprint(Inst ins, string p, out Vector2[] quad, out float bottom, out float top)
    {
        quad = null; bottom = top = 0;
        if (!InstanceAabb(ins, out var g) || g.Size.X > 400f || g.Size.Z > 400f) return false;
        bottom = g.Position.Y; top = g.End.Y;
        var o = ins.Node.GlobalPosition;
        string lp = p.ToLowerInvariant();
        if (lp.Contains("/decor/roadside/") || lp.Contains("/decor/busstop/"))   // the road's own side objects stand at its edge by design: only their pivot counts
        { quad = new[] { new Vector2(o.X - 0.01f, -o.Z - 0.01f), new Vector2(o.X + 0.01f, -o.Z - 0.01f), new Vector2(o.X + 0.01f, -o.Z + 0.01f), new Vector2(o.X - 0.01f, -o.Z + 0.01f) }; return true; }
        if (RcNatural(p)) { quad = new[] { new Vector2(o.X - 0.8f, -o.Z - 0.8f), new Vector2(o.X + 0.8f, -o.Z - 0.8f), new Vector2(o.X + 0.8f, -o.Z + 0.8f), new Vector2(o.X - 0.8f, -o.Z + 0.8f) }; return true; }
        var lb = RcLocalBox(ins, p);
        if (lb == null) { quad = new[] { new Vector2(g.Position.X, -g.End.Z), new Vector2(g.End.X, -g.End.Z), new Vector2(g.End.X, -g.Position.Z), new Vector2(g.Position.X, -g.Position.Z) }; return true; }
        var xf = ins.Node.GlobalTransform; var l = lb.Value;
        Vector2 W(float x, float z) { var w = xf * new Vector3(x, l.Position.Y, z); return new Vector2(w.X, -w.Z); }
        quad = new[] { W(l.Position.X, l.Position.Z), W(l.End.X, l.Position.Z), W(l.End.X, l.End.Z), W(l.Position.X, l.End.Z) };
        return true;
    }

    // the road / rail surface the quad reaches deepest into (or null): 'into' = how far inside the half width counts
    // (RcInset: on the surface; -RcMargin: not clear of it)
    RcSeg RcHit(List<RcSeg> segs, Dictionary<(int, int), List<int>> grid, Vector2[] q, float into, out float depth)
    {
        depth = 0; RcSeg best = null;
        float x0 = q.Min(v => v.X), x1 = q.Max(v => v.X), z0 = q.Min(v => v.Y), z1 = q.Max(v => v.Y);
        for (int x = (int)Mathf.Floor((x0 - 4) / RcCell); x <= (int)Mathf.Floor((x1 + 4) / RcCell); x++)
            for (int z = (int)Mathf.Floor((z0 - 4) / RcCell); z <= (int)Mathf.Floor((z1 + 4) / RcCell); z++)
            {
                if (!grid.TryGetValue((x, z), out var l)) continue;
                foreach (int i in l)
                {
                    var s = segs[i];
                    float m = s.Hw - into - RcQuadDist(q, s.A, s.B);
                    if (m > depth) { depth = m; best = s; }
                }
            }
        return best;
    }

    bool RcWet(float ux, float uz)
    {
        WaterSurfaceAt(ux, -uz, out bool wet);
        if (wet || HeightAt(ux, -uz) < 0.5f) return true;
        int t = DgTopoAt(new Vector3(ux, 0, uz));
        return t >= 0 && (t & (128 | 8192 | 16384 | 65536 | 1024)) != 0;   // ocean, swamp, river, lake, monument
    }

    /// <summary>The final pass: moves / removes generated props left on a road or rail surface. Adds its undo ops.</summary>
    string RcClearRoads(List<IUndoable> ops, out int moved, out int removed, out int left)
    {
        moved = removed = left = 0;
        if (_world == null || _heightRaw == null) return "";
        var segs = RcSegments();
        if (segs.Count == 0) return "";
        var grid = RcGrid(segs, 8f);
        var names = new SortedDictionary<string, int>(); var movedN = new SortedDictionary<string, int>();
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            int kind = RcKind(p);
            if (kind == 0) continue;
            if (!RcFootprint(ins, p, out var quad, out float bottom, out float top)) continue;
            var o = ins.Node.GlobalPosition;
            float ground = HeightAt(o.X, o.Z);
            if (top < ground - 0.5f || bottom > ground + 4f) continue;   // underground / high above the road
            var seg = RcHit(segs, grid, quad, RcInset, out _);
            if (seg == null) continue;
            string nm = System.IO.Path.GetFileNameWithoutExtension(p);
            if (kind == 2 && RcMoveOff(ins, segs, grid, seg, quad, ops)) { moved++; movedN[nm] = movedN.TryGetValue(nm, out int mc) ? mc + 1 : 1; continue; }
            names[nm] = names.TryGetValue(nm, out int c) ? c + 1 : 1;
            var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); removed++;
        }
        static string L(SortedDictionary<string, int> d) => string.Join(", ", d.OrderByDescending(k => k.Value).Take(5).Select(k => $"{k.Key} {k.Value}")) + (d.Count > 5 ? ", …" : "");
        string r = moved + removed == 0 ? "roads clear: nothing left on a road or rail" : $"roads clear: {moved} moved off a road / rail{(moved > 0 ? $" ({L(movedN)})" : "")}, {removed} removed{(removed > 0 ? $" ({L(names)})" : "")}";
        GD.Print("[roadclear] " + r);
        return r;
    }

    bool RcMoveOff(Inst ins, List<RcSeg> segs, Dictionary<(int, int), List<int>> grid, RcSeg seg, Vector2[] quad, List<IUndoable> ops)
    {
        var xf0 = ins.Node.GlobalTransform; var o = xf0.Origin;
        var c = new Vector2(o.X, -o.Z);
        var ab = seg.B - seg.A; float l2 = ab.LengthSquared();
        float t = l2 < 1e-6f ? 0 : Mathf.Clamp((c - seg.A).Dot(ab) / l2, 0, 1);
        var near = seg.A + ab * t; var away = c - near;
        var perp = new Vector2(-ab.Y, ab.X).Normalized();
        if (away.Length() < 0.05f) away = perp;
        away = away.Normalized();
        float lift = o.Y - HeightAt(o.X, o.Z);
        foreach (var dir in new[] { away, -away })
            for (float step = 1f; step <= 30f; step += 1f)
            {
                // push until the rectangle clears every road / rail
                var dv = near + dir * (seg.Hw + RcMargin + step) - c;
                var nq = quad.Select(v => v + dv).ToArray();
                if (RcHit(segs, grid, nq, -RcMargin, out _) != null) continue;
                var nc = c + dv;
                if (RcWet(nc.X, nc.Y) || nq.Any(v => RcWet(v.X, v.Y))) break;
                var xf1 = xf0; xf1.Origin = new Vector3(nc.X, HeightAt(nc.X, -nc.Y) + lift, -nc.Y);
                var op = new TransformOp(this, ins, xf0, xf1); op.DoRedo(); ops.Add(op);
                return true;
            }
        return false;
    }

    /// <summary>Hook (GeneratorStepsRunGenerators): the final cleanup, its own undo step (folded into the run's).</summary>
    async System.Threading.Tasks.Task<string> RoadClearAsync()
    {
        var ops = new List<IUndoable>(); string r = "";
        int mv = 0, rm = 0, lf = 0;
        await BusyRunSync("Keeping roads and rails clear", () => r = RcClearRoads(ops, out mv, out rm, out lf));
        string mon = "";
        await BusyRunSync("Keeping roads clear of monuments", () => mon = RcMonumentRoads(ops));   // RoadClearMonuments.cs
        if (mon.Length > 0) r += "; " + mon;
        if (ops.Count > 0) Push(new CompositeOp("roads kept clear", ops));
        RoadClearLastClear = r;
        string gen = WGen.RoadGuard.LastSummary;
        return (gen.Length > 0 ? "generator: " + gen + "; " : "") + r;
    }
}
