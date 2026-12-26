extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using PD = RustBuild.MapIO.PathData;
using RF = wg::RustWorldGen.RiverFix;
using SN = System.Numerics;

namespace RustBuild;

// Double Check Work: faults that show only from the player's eye, the prefab check measures boxes and can't see them:
//   • open rock: the game's rocks and cliffs are shells, open at the back and the bottom. Ground lowered at their foot (a rail
//     bed, a river) shows the hollow inside, long before the rock as a whole floats. Rays from eye height around each
//     rock: the ones that come from level ground or below and meet the inside of the shell count. Cliffs only near a rail
//     line or road: generated cliffs away from them are often open too, that is how the game places them.
//   • flying river: the edge of the river mesh in the air over the ground. The game draws the mesh at the node height, it is
//     not laid on the ground
//   • dry river: no level in the water map over the bed: the river is drawn, but nobody can swim in it or drink from it
// Listed only: the rock or the ground, the river or its bed can be what has to move.
public partial class Main
{
    static readonly string[] DcOpenKinds = { "open rock", "z-fighting", "flying river", "dry river" };

    void DoubleCheckOpen()   // Hook (DoubleCheck.DcRunAsync)
    {
        if (_world == null || _heightRaw == null) return;
        var rows = new List<DcIssue>();
        try { if (GenBool("dc.openrocks")) DcOpenRocks(rows); } catch (Exception ex) { GD.PrintErr("[doublecheck] open rocks: " + ex.Message); }
        DoubleCheckMemoryMem("rocks");
        try { if (GenBool("dc.flicker")) DcFlicker(rows); } catch (Exception ex) { GD.PrintErr("[doublecheck] z-fighting: " + ex.Message); }
        try { if (GenBool("dc.rivers")) DcOpenRivers(rows); } catch (Exception ex) { GD.PrintErr("[doublecheck] rivers: " + ex.Message); }
        DoubleCheckMemoryMem("rivers");
        int at = _dcIssues.FindLastIndex(i => i.Kind is "floating" or "buried" or "moved origin" || DcPathsKinds.Contains(i.Kind)) + 1;
        _dcIssues.InsertRange(at, rows.GroupBy(r => r.Kind).SelectMany(g => g.OrderByDescending(r => r.Amount).Take(200)));
        _dcOpenRocks = rows.Count(r => r.Kind == "open rock"); _dcFlickers = rows.Count(r => r.Kind == "z-fighting"); _dcOpenRivers = rows.Count - _dcOpenRocks - _dcFlickers;
    }
    int _dcOpenRocks, _dcOpenRivers, _dcFlickers;

    string DcOpenSummary() => (_dcOpenRocks > 0 ? $"; {_dcOpenRocks} rock(s) open to view" : "") + (_dcFlickers > 0 ? $"; {_dcFlickers} flickering face(s)" : "") + (_dcOpenRivers > 0 ? $"; {_dcOpenRivers} river problem(s)" : "");

    void DcOpenRocks(List<DcIssue> rows)
    {
        float half = _heightSize * 0.5f;
        const float cell = 16f;   // cells with a rail line or road in them or next to them
        var ways = new HashSet<(int, int)>();
        if (_world.paths != null)
            foreach (var w in _world.paths)
            {
                string nm = w?.name ?? "";
                if (w?.nodes == null || w.nodes.Length < 2 || !(nm.StartsWith("Rail", StringComparison.OrdinalIgnoreCase) || nm.StartsWith("Road", StringComparison.OrdinalIgnoreCase))) continue;
                var pts = BrPts(w); var cum = BrCum(pts);
                for (float s = 0f; s <= cum[^1]; s += cell * 0.5f)
                {
                    var g = DcPathsGd(BrAt(pts, cum, s)); int cx = (int)Mathf.Floor(g.X / cell), cz = (int)Mathf.Floor(g.Z / cell);
                    for (int a = -1; a <= 1; a++) for (int b = -1; b <= 1; b++) ways.Add((cx + a, cz + b));
                }
            }
        var open = new Dictionary<Inst, (int seen, float up, Vector3 at)>();
        bool Near(float x, float z) => ways.Contains(((int)Mathf.Floor(x / cell), (int)Mathf.Floor(z / cell)));
        static bool Shell(string q) => DcIsRock(q) && !q.Contains("rock_splash", StringComparison.OrdinalIgnoreCase)
            && (q.StartsWith("assets/bundled/prefabs/autospawn/decor/", StringComparison.OrdinalIgnoreCase) || q.StartsWith("assets/content/nature/", StringComparison.OrdinalIgnoreCase));
        ReadOnlySpan<float> depth = stackalloc float[] { 0.85f, 0.65f, 0.4f, 0.15f }, lift = stackalloc float[] { 0.1f, 0.6f, 1.2f };
        foreach (var ins in instances)
        {
            string p = InstPath(ins) ?? "";
            if (!Shell(p) || !InstAlive(ins) || !ins.Node.IsInsideTree() || !DcWorldAabb(ins, out var box)) continue;
            var c = box.GetCenter(); float hx = box.Size.X * 0.5f, hz = box.Size.Z * 0.5f;
            if (Mathf.Abs(c.X) > half - 20f || Mathf.Abs(c.Z) > half - 20f) continue;
            bool cliff = p.Contains("cliff", StringComparison.OrdinalIgnoreCase);
            if (cliff)
            {
                bool near = false;
                for (float x = box.Position.X; !near; x = Mathf.Min(x + cell, box.End.X)) { for (float z = box.Position.Z; !near; z = Mathf.Min(z + cell, box.End.Z)) { near = Near(x, z); if (z >= box.End.Z) break; } if (x >= box.End.X) break; }
                if (!near) continue;
            }
            if (!cliff) DcHollowRock(ins, box, open);   // DoubleCheckHollow.cs: its open bottom, from beside and under it
            float gc = HeightAt(c.X, c.Z);
            int dirs = cliff ? 12 : 8;
            for (int k = 0; k < dirs; k++)
            {
                float a = k * Mathf.Tau / dirs, cos = Mathf.Cos(a), sin = Mathf.Sin(a);
                float ex = c.X + cos * (hx + 2f), ez = c.Z + sin * (hz + 2f), eg = HeightAt(ex, ez);
                if (eg < -1f || (cliff && !Near(ex, ez))) continue;
                if (!cliff && eg > gc + 0.3f) continue;
                var eye = new Vector3(ex, eg + 1.5f, ez);
                bool looked = false;
                // at a cliff every other depth and height, at the many loose rocks three of them; no further than a player looks into a gap
                for (int m = 0; m < depth.Length * lift.Length; m += cliff ? 2 : 5)
                {
                    float t = depth[m / lift.Length], tx = c.X + cos * hx * t, tz = c.Z + sin * hz * t;
                    var d = new Vector3(tx, HeightAt(tx, tz) + lift[m % lift.Length], tz) - eye; float len = d.Length(); d /= len;
                    if (!McpRayAt(eye, d, Mathf.Min(len + 6f, 40f), null, true, out float hit, out _, out var who, out bool back) || !back || who == null) continue;
                    // the rock the ray met, not always the one looked at: cliffs stand side by side and in each other
                    string wp = InstPath(who) ?? "";
                    if (who != ins && (!Shell(wp) || !DcWorldAabb(who, out var wb) || HeightAt(wb.GetCenter().X, wb.GetCenter().Z) + 0.3f < eg)) continue;
                    if (who == ins && eg > gc + 0.3f) continue;   // from uphill the back of a cliff shows on every generated map
                    var q = eye + d * hit; float up = q.Y - HeightAt(q.X, q.Z);
                    if (up < 0.1f || (wp.Contains("cliff", StringComparison.OrdinalIgnoreCase) && !Near(q.X, q.Z))) continue;
                    if (!looked && McpRayAt(eye, Vector3.Up, 60f, null, false, out _, out _, out _, out bool under) && under) break;   // the eye is inside or under another rock
                    looked = true;
                    var o = open.GetValueOrDefault(who);
                    open[who] = (o.seen + 1, Mathf.Max(o.up, up), up > o.up ? q : o.at);
                }
            }
        }
        foreach (var (who, o) in open)
            if (o.seen >= 2) rows.Add(new DcIssue { Kind = "open rock", Ins = who, Amount = o.up, At = o.at, Name = $"{System.IO.Path.GetFileNameWithoutExtension(InstPath(who))}: its hollow inside shows from the ground, lower it or raise the ground at its foot" });
    }

    void DcOpenRivers(List<DcIssue> rows)
    {
        if (_world.paths == null) return;
        float tol = GenF("dc.riverabove", 0.5f), half = _heightSize * 0.5f; const float step = 2f;
        var wb = PftWaterBlob()?.data; int res = wb == null ? 0 : (int)Math.Round(Math.Sqrt(wb.Length / 2.0));
        bool water = res > 1 && res * res * 2 == wb.Length; float mps = water ? _heightSize / (res - 1f) : 1f;
        float Level(float x, float z)   // water map, bilinear like the game (Unity x / z, rows from the south)
        {
            if (!water) return float.MinValue;
            float fj = Mathf.Clamp((x + half) / mps, 0f, res - 1.001f), fi = Mathf.Clamp((z + half) / mps, 0f, res - 1.001f); int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
            float W(int a, int b) => YOff + BitConverter.ToInt16(wb, (a * res + b) * 2) / 32766f * MaxH;
            return Mathf.Lerp(Mathf.Lerp(W(i, j), W(i, j + 1), u), Mathf.Lerp(W(i + 1, j), W(i + 1, j + 1), u), v);
        }
        foreach (var w in _world.paths)
        {
            if (w?.nodes == null || w.nodes.Length < 2 || w.width <= 0f || !(w.name ?? "").StartsWith("River", StringComparison.OrdinalIgnoreCase)) continue;
            var path = new RF.Curve(PathDrawNodes(w).Select(n => new SN.Vector3(n.x, n.y, n.z)).ToArray());
            if (path.Length < 10f) continue;
            float air = 0f, dry = 0f, worst = 0f, most = 0f, land = 0f; Vector3 airAt = default, dryAt = default;
            for (float d = 0f; d <= path.Length; d += step)
            {
                var p = path.Hermite(d); var t = path.Tangent(d); float level = p.Y + w.meshOffset, tl = MathF.Sqrt(t.X * t.X + t.Z * t.Z);
                if (level < RF.SeaLevel || tl < 1e-4f || Mathf.Abs(p.X) > half - 5f || Mathf.Abs(p.Z) > half - 5f) continue;   // the mouth lies in the sea
                land += step;
                float r = RF.Radius(d, path.Length, w.width * 0.5f, w.randomScale), nx = t.Z / tl * r, nz = -t.X / tl * r, gap = 0f; Vector3 at = default;
                for (int s = -1; s <= 1; s += 2)
                {
                    float x = p.X + nx * s, z = p.Z + nz * s, g = level - HeightAt(x, -z);
                    if (g > gap) { gap = g; at = new Vector3(x, level, -z); }
                }
                if (gap > tol) { air += step; if (gap > worst) { worst = gap; airAt = at; } }
                float bed = HeightAt(p.X, -p.Z), lack = level - Mathf.Max(bed, Level(p.X, p.Z));
                if (level > bed + 0.1f && Level(p.X, p.Z) < bed + 0.1f) { dry += step; if (lack >= most) { most = lack; dryAt = new Vector3(p.X, level, -p.Z); } }
            }
            // a few metres at a waterfall or a mouth are normal, a tenth of the river is not
            if (air >= Mathf.Max(20f, land * 0.1f)) rows.Add(new DcIssue { Kind = "flying river", Amount = worst, At = airAt, Name = $"{w.name}: the edge of its water hangs over the ground along {air:0} m of {land:0} m" });
            if (dry >= Mathf.Max(20f, land * 0.1f)) rows.Add(new DcIssue { Kind = "dry river", Amount = most, At = dryAt, Name = $"{w.name}: no water map along {dry:0} m of {land:0} m, players can't swim or drink there" });
        }
    }
}
