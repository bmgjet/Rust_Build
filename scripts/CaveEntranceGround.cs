using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// gen28: cave entrances only on dry, open ground. Each sinkhole spot (every lead length the entrance tries) is checked
// in a disc of its mouth radius + margin: no sea / shore (ground < 1 m), no water surface (sea, lake, river water layer,
// pools), no Ocean / Lake / River / Swamp / Beach / Offshore topology (+ 12 m), no River paths (half width + 15 m), no
// road / rail surface or roadside / railside topology (+ 8 m), no monument ground / bounds (+ 20 m), no steep ground
// (rim ring rising more than 35° on average). A layout with an entrance that finds no good spot is replaced by the next
// seed (up to 16); if none works the cave is not built and the reasons are given.
public partial class Main
{
    const int CvSeedTries = 16;
    string _cvSeedNote = "";
    List<(Vector3 c, Vector3 e, Basis inv)> _caveEntranceGroundMons; int _caveEntranceGroundMonsStamp = -1;

    sealed class CavePathSegments { public List<(Vector2 a, Vector2 b, float hw, int kind)> Segs = new(); }   // kind 0 road, 1 rail, 2 river
    CavePathSegments _caveEntranceGroundPaths; int _caveEntranceGroundPathsStamp = -1;

    CavePathSegments CaveEntranceGroundPathSegs()
    {
        int st = _world?.paths?.Sum(p => (p?.nodes?.Length ?? 0) * 7 + (p?.name?.Length ?? 0)) ?? 0;
        if (_caveEntranceGroundPaths != null && st == _caveEntranceGroundPathsStamp) return _caveEntranceGroundPaths;
        var r = new CavePathSegments();
        foreach (var pd in _world?.paths ?? new List<RustBuild.MapIO.PathData>())
        {
            string nm = pd?.name ?? "";
            int kind = nm.StartsWith("Road", System.StringComparison.OrdinalIgnoreCase) ? 0 : nm.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase) ? 1 : nm.StartsWith("River", System.StringComparison.OrdinalIgnoreCase) ? 2 : -1;
            if (kind < 0 || pd.nodes == null) continue;
            for (int k = 0; k + 1 < pd.nodes.Length; k++) r.Segs.Add((new Vector2(pd.nodes[k].x, pd.nodes[k].z), new Vector2(pd.nodes[k + 1].x, pd.nodes[k + 1].z), Mathf.Max(1f, pd.width * 0.5f), kind));
        }
        _caveEntranceGroundPathsStamp = st;
        return _caveEntranceGroundPaths = r;
    }

    // monument bounds (Godot space: centre, extents, inverse basis) of the map's monuments
    List<(Vector3 c, Vector3 e, Basis inv)> CaveEntranceGroundMonuments()
    {
        int st = instances.Count;
        if (_caveEntranceGroundMons != null && st == _caveEntranceGroundMonsStamp) return _caveEntranceGroundMons;
        var res = new List<(Vector3, Vector3, Basis)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins);
            if (p == null || p.IndexOf("/monument/", System.StringComparison.OrdinalIgnoreCase) < 0 || p.IndexOf("/maintainables/", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (BsMonBounds(p) is not { } bb) continue;
            var xf = ins.Node.GlobalTransform;
            var sc = new Vector3(xf.Basis.X.Length(), xf.Basis.Y.Length(), xf.Basis.Z.Length());
            res.Add((xf * bb.c, bb.e * sc, xf.Basis.Orthonormalized().Inverse()));
        }
        _caveEntranceGroundMonsStamp = st;
        return _caveEntranceGroundMons = res;
    }

    /// <summary>Why a spot (Unity x / z, radius r) is no place for a cave entrance, or null when it is fine.</summary>
    string CaveEntranceGroundEntranceSiteBad(Vector3 u, float r, float extra = 0f)
    {
        if (_heightRaw == null) return null;
        float R = r + 12f + extra;
        // water / shore / topology in the disc
        for (float dx = -R; dx <= R; dx += 2f)
            for (float dz = -R; dz <= R; dz += 2f)
            {
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                if (d > R) continue;
                float x = u.X + dx, z = u.Z + dz;
                if (HeightAt(x, -z) < 1f) return "too close to the sea";
                WaterSurfaceAt(x, -z, out bool wet);
                if (wet) return "in or next to water";
                int t = DgTopoAt(new Vector3(x, 0, z));
                if (t < 0) continue;
                if ((t & (128 | 262144)) != 0) return "on the coast";
                if ((t & 16384) != 0) return "in or next to a river";
                if ((t & 65536) != 0) return "in or next to a lake";
                if ((t & 8192) != 0) return "in a swamp";
                if ((t & 16) != 0 && d <= r + 4f) return "on a beach";
                if (d > r + 8f) continue;
                if ((t & (2048 | 4096)) != 0) return "on or next to a road";
                if ((t & (524288 | 1048576)) != 0) return "on or next to a rail line";
                if ((t & (1024 | 2097152)) != 0) return "on monument ground";
            }
        var c = new Vector2(u.X, u.Z);
        foreach (var (a, b, hw, kind) in CaveEntranceGroundPathSegs().Segs)
        {
            float d = RcSegDist(c, a, b);
            if (kind == 2 && d < hw + r + 15f) return "next to a river";
            if (kind == 0 && d < hw + r + 8f) return "on or next to a road";
            if (kind == 1 && d < hw + r + 8f) return "on or next to a rail line";
        }
        var g = new Vector3(u.X, u.Y, -u.Z);
        foreach (var (mc, me, inv) in CaveEntranceGroundMonuments())
        {
            var l = inv * (g - mc);
            float ox = Mathf.Max(0, Mathf.Abs(l.X) - me.X), oz = Mathf.Max(0, Mathf.Abs(l.Z) - me.Z);
            if (Mathf.Sqrt(ox * ox + oz * oz) < r + 20f) return "next to a monument";
        }
        // steepness: the ring just outside the rim
        float rr = r + 6f, lo = float.MaxValue, hi = float.MinValue;
        for (int k = 0; k < 16; k++)
        {
            float a = k * Mathf.Tau / 16f, h = HeightAt(u.X + Mathf.Cos(a) * rr, -(u.Z + Mathf.Sin(a) * rr));
            lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h);
        }
        if (hi - lo > 2f * rr * Mathf.Tan(Mathf.DegToRad(35f))) return "on steep ground";
        return null;
    }

    /// <summary>Hook (CvMakePlan): the last placed piece is the entrance; null when its sinkhole spot is fine.</summary>
    string CvEntranceSiteBad(CvPiece pcE, CvPlaced last, float extra = 0f)
    {
        if (pcE?.Mouth == null || last == null || _generatorFixesNoSiteCheck) return null;
        var mouth = last.It.Pos + DgRotY(pcE.Mouth.C, last.K);
        var pts = pcE.Mouth.Loop ?? pcE.Mouth.Pts;
        float r = 4f;
        if (pts != null) foreach (var p in pts) { var w = last.It.Pos + DgRotY(p, last.K); r = Mathf.Max(r, new Vector2(w.X - mouth.X, w.Z - mouth.Z).Length()); }
        return CaveEntranceGroundEntranceSiteBad(mouth, r, extra) ?? ManholeClearanceCaveSiteWhy(mouth, r);   // clear50: structures, power lines
    }

    /// <summary>Hook (CvBuild): a layout with an entrance in a bad spot is replaced by the next seed; returns an error to stop the build.</summary>
    string CvRetrySafe(ref CvSettings s, ref CvLayout C, ref CvPlan plan)
    {
        _cvSeedNote = "";
        if (plan.BadSites.Count == 0) return null;
        var why = new List<string>(plan.BadSites);
        for (int k = 1; k <= CvSeedTries; k++)
        {
            var s2 = s.Clone(); s2.Seed = (int)((s.Seed + 7919L * k) % 999999L);
            var C2 = CvGenerate(s2); var p2 = CvMakePlan(s2, C2);
            if (p2.BadSites.Count == 0 && p2.Items.Count > 0)
            {
                _cvSeedNote = $" (seed {s2.Seed}: seed {s.Seed} put an entrance {why[0]})";
                GD.Print($"[cave] seed {s.Seed} → {s2.Seed}: {string.Join("; ", why.Distinct())}");
                s = s2; C = C2; plan = p2;
                return null;
            }
            why.AddRange(p2.BadSites);
        }
        var top = why.GroupBy(w => w).OrderByDescending(g => g.Count()).Take(3).Select(g => g.Key);
        return $"not built: no safe spot for every entrance and part here ({string.Join(", ", top)}). Move the cave, make it smaller, or use fewer entrances";
    }

    string CvSeedNote() => _cvSeedNote;

    /// <summary>Hook (GeneratorStepsBlocked): water layer or water topology at a Unity x / z point.</summary>
    bool CaveEntranceGroundWetCell(float x, float z)
    {
        int t = DgTopoAt(new Vector3(x, 0, z));
        if (t >= 0 && (t & (128 | 8192 | 16384 | 65536)) != 0) return true;
        WaterSurfaceAt(x, -z, out bool wet);
        return wet;
    }
}
