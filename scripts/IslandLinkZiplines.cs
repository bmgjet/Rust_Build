using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Island Link zip lines: one power line platform on each shore, close to the crossing (beside the trench when there is
// one). The game picks each ZiplineLaunchPoint's cable at runtime (Ziplines.cs has the same selection), so the spots
// and turns are searched until a launch point on each platform picks a dismount target on the OTHER platform: within the
// 185 m sphere 185 m ahead, ahead (dot > 0.2), inside the target's arc, no more than 3 m climb, best score, and the cable
// (with its sag) clear of the ground.
public partial class Main
{
    sealed class NzZip { public string PathA, PathB; public Vector3 PosA, PosB; public float YawA, YawB, Span; public int AB, BA; public string Why; }

    static readonly string[] NzPlatforms = { "assets/bundled/prefabs/autospawn/decor/powerline/powerlineplatform_a.prefab", "assets/bundled/prefabs/autospawn/decor/powerline/powerlineplatform_b.prefab", "assets/bundled/prefabs/autospawn/decor/powerline/powerlineplatform_c.prefab" };
    readonly Dictionary<string, ZipDef> _nzZipDefs = new();
    List<Inst> _nzZipInsts = new();

    void NzZipPrep()
    {
        foreach (var p in NzPlatforms)
            if (!_nzZipDefs.ContainsKey(p)) { var d = ZipDefFor(p); if (d != null && d.Launches.Count > 0 && d.Targets.Count > 0) _nzZipDefs[p] = d; }
    }

    void NzZipParts(string path, Vector3 upos, float yaw, List<ZipLaunch> ls, List<ZipTarget> ts)
    {
        var def = _nzZipDefs[path];
        var w = UnityToGodotXf(upos, RtlYawRoll(yaw, 0));
        foreach (var l in def.Launches) { var lx = w * l.Launch; ls?.Add(new ZipLaunch { Depart = w * l.Depart, Fwd = GodotForward(lx.Basis), Slack = l.Slack }); }
        foreach (var t in def.Targets)
        {
            var gx = w * t.Go; var tx = w * t.Target;
            ts?.Add(new ZipTarget { Pos = gx.Origin, Fwd = GodotForward(gx.Basis), TPos = tx.Origin, TFwd = GodotForward(tx.Basis), Chain = t.Chain, DotMin = t.DotMin, DotMax = t.DotMax });
        }
    }

    // the game's pick for one launch point (no chain points here), cable over the ground; null = none
    ZipTarget NzZipPick(ZipLaunch l, List<ZipTarget> all)
    {
        var pos = l.Depart; var centre = pos + l.Fwd * ZipSearch;
        float best = float.MinValue; ZipTarget pick = null;
        foreach (var t in all)
        {
            if (t.Chain || (t.Pos - centre).Length() > ZipSearch + 1f) continue;
            var p2 = t.Pos;
            float n3 = (WithY(p2, pos.Y) - pos).Normalized().Dot(l.Fwd);
            float n4 = (pos - WithY(p2, pos.Y)).Normalized().Dot(t.Fwd);
            float n5 = (pos - p2).Length() + (p2.Y - pos.Y);
            float n6 = n5 * n3 * n4;
            if (!(n3 > 0.2f) || !ZipValidPosition(t, pos) || !(pos.Y + ZipMaxClimb > p2.Y) || !(n5 > ZipMinLen) || !(n6 > best)) continue;
            if (!NzZipGround(pos, p2, l.Slack)) continue;
            best = n6; pick = t;
        }
        return pick;
    }

    bool NzZipGround(Vector3 a, Vector3 b, float slack)
    {
        var mid = ZipSag(a, b, slack) - new Vector3(0, ZipSagDrop, 0);
        bool Seg(Vector3 s, Vector3 e)
        {
            var v = e - s; float len = v.Length(); if (len <= ZipPadding * 2f) return true;
            var dir = v / len; s += dir * ZipPadding; len -= ZipPadding * 2f;
            for (float t = 0; t <= len; t += 2f) { var p = s + dir * t; if (p.Y - ZipRadius - 0.5f < SampleTerrain(p.X, p.Z)) return false; }
            return true;
        }
        return Seg(a, b) && Seg(a, mid) && Seg(mid, b);
    }

    // spots on land near the shore of each island beside the crossing
    List<(Vector3 p, float flat)> NzZipSpots(NzPlan pl, NzSettings s, bool sideA)
    {
        var res = new List<(Vector3, float)>();
        var dir = pl.Dir; var side = new Vector2(-dir.Y, dir.X);
        int isl = sideA ? pl.A : pl.B;
        // shoreline along the axis: last water sample going out from the centre
        float sgn = sideA ? -1f : 1f, shore = 0f;
        for (float u = 0; u < 900f; u += 2f) { var c = pl.M + dir * (sgn * u); if (NzG(c.X, c.Y) >= 0.5f) { shore = u; break; } }
        float hw = s.Rail ? s.Width * 0.5f + NzWall : 0f;
        var offs = s.Rail ? new[] { hw + 30f, -(hw + 30f), hw + 60f, -(hw + 60f), hw + 100f, -(hw + 100f) } : new[] { 0f, 30f, -30f, 60f, -60f, 100f, -100f };
        foreach (float v in offs)
            foreach (float t in new[] { 12f, 25f, 40f, 60f, 90f })
            {
                // follow the shore beside the axis: first land along this offset line, then t inland
                float sh = -1;
                for (float u = 0; u < 900f; u += 2f) { var c = pl.M + dir * (sgn * u) + side * v; if (NzG(c.X, c.Y) >= 0.5f) { sh = u; break; } }
                if (sh < 0) continue;
                var p = pl.M + dir * (sgn * (sh + t)) + side * v;
                if (NzIslandAt(p.X, p.Y) != isl) continue;
                float h = NzG(p.X, p.Y);
                if (h < 2f) continue;
                float lo = h, hi = h;
                for (int k = 0; k < 8; k++) { var q = p + Vector2.FromAngle(k * Mathf.Pi / 4f) * 7f; float hq = NzG(q.X, q.Y); lo = Mathf.Min(lo, hq); hi = Mathf.Max(hi, hq); }
                if (hi - lo > 4f || lo < 1f) continue;
                bool blocked = false;
                foreach (var o in RtlObsNear(p.X - 10, p.Y - 10, p.X + 10, p.Y + 10))
                    if (!o.Decor && !o.Ins.Deleted && o.Max.X > p.X - 9 && o.Min.X < p.X + 9 && o.Max.Z > p.Y - 9 && o.Min.Z < p.Y + 9) { blocked = true; break; }
                if (blocked) continue;
                if (s.Rail && pl.Rail.Count > 1 && pl.Rail.Any(r => new Vector2(r.X - p.X, r.Z - p.Y).Length() < 14f)) continue;
                res.Add((new Vector3(p.X, lo, p.Y), hi - lo));
            }
        return res;
    }

    NzZip NzZipPlan(NzPlan pl, NzSettings s)
    {
        if (_nzZipDefs.Count == 0) return new NzZip { Why = "the power line platforms were not found in the game files" };
        var sa = NzZipSpots(pl, s, true); var sb = NzZipSpots(pl, s, false);
        if (sa.Count == 0 || sb.Count == 0) return new NzZip { Why = $"no free, level spot near the shore of island {(sa.Count == 0 ? pl.A + 1 : pl.B + 1)}" };
        var pairs = new List<(Vector3 a, Vector3 b, float score)>();
        foreach (var a in sa) foreach (var b in sb)
        {
            float span = new Vector2(a.p.X - b.p.X, a.p.Z - b.p.Z).Length();
            if (span < 30f || span > 330f) continue;
            pairs.Add((a.p, b.p, span + 6f * Mathf.Abs(a.p.Y - b.p.Y) + 3f * (a.flat + b.flat)));
        }
        if (pairs.Count == 0)
        {
            float mn = sa.Min(a => sb.Min(b => new Vector2(a.p.X - b.p.X, a.p.Z - b.p.Z).Length()));
            return new NzZip { Why = $"the strait is too wide for a zip line here ({mn:0} m between the shores; a zip line reaches about 330 m)" };
        }
        // zip targets already on the map (monuments, other pylons): a launch point may prefer one of those
        var wl = new List<ZipLaunch>(); var wt = new List<ZipTarget>();
        ZipCollect(wl, wt);
        NzZip best = null; int tried = 0;
        foreach (var (a, b, _) in pairs.OrderBy(p => p.score).Take(12))
        {
            tried++;
            float baseA = Mathf.RadToDeg(Mathf.Atan2(-(b.Z - a.Z), b.X - a.X)), baseB = baseA + 180f;
            foreach (var path in _nzZipDefs.Keys)
            {
                for (int ya = 0; ya < 360; ya += 10)
                    for (int yb = 0; yb < 360; yb += 10)
                    {
                        float yawA = baseA + ya, yawB = baseB + yb;
                        var la = new List<ZipLaunch>(); var ta = new List<ZipTarget>(); var lb = new List<ZipLaunch>(); var tb = new List<ZipTarget>();
                        NzZipParts(path, a, yawA, la, ta); NzZipParts(path, b, yawB, lb, tb);
                        var all = ta.Concat(tb).Concat(wt).ToList();
                        int ab = la.Count(l => tb.Contains(NzZipPick(l, all)));
                        if (ab == 0) continue;
                        int ba = lb.Count(l => ta.Contains(NzZipPick(l, all)));
                        if (ba == 0) continue;
                        if (best == null || System.Math.Min(ab, ba) > System.Math.Min(best.AB, best.BA) || (System.Math.Min(ab, ba) == System.Math.Min(best.AB, best.BA) && ab + ba > best.AB + best.BA))
                            best = new NzZip { PathA = path, PathB = path, PosA = a, PosB = b, YawA = Mathf.PosMod(yawA, 360f), YawB = Mathf.PosMod(yawB, 360f), Span = new Vector2(a.X - b.X, a.Z - b.Z).Length(), AB = ab, BA = ba };
                    }
                if (best != null) break;
            }
            if (best != null) break;
        }
        return best ?? new NzZip { Why = $"no turn of the platforms gives a zip line both ways ({tried} spot pairs tried)" };
    }
}
