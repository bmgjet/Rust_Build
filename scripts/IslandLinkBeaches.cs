using Godot;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// gen45: the island link is one straight join between two beaches.
//   • Cause of "up and back down over land": a crossing was accepted wherever its ramps surfaced, up to 900 m from the
//     strait — on a steep coast the covered ramp climbed far up into the hills, and the land route then followed the
//     ground (within the slope) over any hill between that portal and the rail it joined.
//   • Now each ramp must come out on a beach or low coast: at most 200 m inland from the shoreline on the link's axis
//     and at most 15 m above the sea (lower portals win between otherwise equal crossings). More shore pairs are tried
//     (up to 48, out to the closest gap + 400 m) so a beach a little further along the coast is found.
//   • Land routes run on one straight grade from the portal to the junction (no crest, no dip): the ground may rise at
//     most 3.5 m above that line (cut) or fall 6 m under it (fill), else the route is refused with the reason; the
//     ground is fitted to the rail as before. A rail further along the coast is reached the same way when it stays on
//     that low coastal land; otherwise the result says why the islands can't be linked.
public partial class Main
{
    const float IslandLinkBeachesCut = 3.5f, IslandLinkBeachesFill = 6f;
    public static float IslandLinkBeachesIn = 200f, IslandLinkBeachesH = 15f;
    public static string IslandLinkBeachesSeen = "";   // verifier: the lowest / nearest portals of the refused crossings
    public static bool IslandLinkBeachesOn = true;   // the verifier compares with the old search
    static float IslandLinkBeachesWider(float dmin) => IslandLinkBeachesOn ? Mathf.Max(400f, dmin) : Mathf.Max(150f, dmin * 0.5f);
    static int IslandLinkBeachesPicks => IslandLinkBeachesOn ? 48 : 24;

    // shoreline index on one side of the strait centre (first land going outwards), -1 = none
    static int IslandLinkBeachesShore(NzPlan pl, int step)
    {
        int i0 = pl.Us.Length / 2;
        for (int i = i0; i >= 0 && i < pl.Us.Length; i += step) if (pl.NatC[i] >= 0.5f) return i;
        return -1;
    }

    // null = both ramps come out on a beach / low coast (penalty for higher portals in pl.Pen45); else why not
    string IslandLinkBeachesBeach(NzPlan pl)   // Hook (NzSearch, after NzProfile)
    {
        if (!IslandLinkBeachesOn) return null;
        int ia = NzIdx(pl, pl.U0), ib = NzIdx(pl, pl.U1), sa = IslandLinkBeachesShore(pl, -1), sb = IslandLinkBeachesShore(pl, 1);
        if (sa < 0 || sb < 0) return "no shore on the link's line";
        float inA = (sa - ia) * pl.Du, inB = (ib - sb) * pl.Du;
        if (IslandLinkBeachesSeen.Length < 1500) IslandLinkBeachesSeen += $"{inA:0}/{pl.NatC[ia]:0} {inB:0}/{pl.NatC[ib]:0}; ";
        if (Mathf.Max(inA, inB) > IslandLinkBeachesIn) return $"a ramp would come out more than {IslandLinkBeachesIn:0} m inland (steep coast, not a beach)";
        float hA = pl.NatC[ia], hB = pl.NatC[ib];
        if (Mathf.Max(hA, hB) > IslandLinkBeachesH) return $"a ramp would come out more than {IslandLinkBeachesH:0} m above the sea (not a beach or low coast)";
        pl.PortalPenalty = (hA + hB) * 8f + (inA + inB) * 0.5f;
        return null;
    }

    // land route heights: one straight grade from the junction's tangent node to the portal; false (+ why) when the ground
    // rises over that line or drops under it too far (the rail would go up and down again over the land)
    bool IslandLinkBeachesLevel(List<Vector2> pts, float[] ys, float g, string[] why)   // Hook (NzConnect, before the route is kept)
    {
        if (!IslandLinkBeachesOn) return true;
        int c = pts.Count;
        if (c < 4) return true;
        var cum = new float[c];
        for (int k = 2; k < c; k++) cum[k] = cum[k - 1] + pts[k].DistanceTo(pts[k - 1]);
        float L = cum[c - 1], y1 = ys[1], yP = ys[c - 1];
        if (L < 1f) return true;
        if (Mathf.Abs(yP - y1) / L > g + 0.002f) { why[0] ??= "a land route would be steeper than the slope"; return false; }
        for (int k = 2; k < c - 1; k++)
        {
            float lin = Mathf.Lerp(y1, yP, cum[k] / L), gnd = NzG(pts[k].X, pts[k].Y);
            if (gnd - lin > IslandLinkBeachesCut) { why[0] ??= $"the land between the beach and the rail rises {gnd - lin:0} m over a straight line (the rail would climb and drop again)"; return false; }
            if (lin - gnd > IslandLinkBeachesFill) { why[0] ??= $"the land between the beach and the rail dips {lin - gnd:0} m under a straight line"; return false; }
        }
        for (int k = 2; k < c - 1; k++) ys[k] = Mathf.Lerp(y1, yP, cum[k] / L);
        return true;
    }

    // verifier: the built link's portals (inland m, height) and its land routes' largest rise over / drop under their end-to-end line
    string IslandLinkBeachesInfo(out bool ok)
    {
        ok = false;
        var pl = _nzLastPlan;
        if (pl == null || !pl.Ok || _nzLastPath == null) return "no link";
        int ia = NzIdx(pl, pl.U0), ib = NzIdx(pl, pl.U1), sa = IslandLinkBeachesShore(pl, -1), sb = IslandLinkBeachesShore(pl, 1);
        float inA = (sa - ia) * pl.Du, inB = (ib - sb) * pl.Du, hA = pl.NatC[ia], hB = pl.NatC[ib];
        var r = _nzLastPath.nodes; int nA = pl.ConnA.Count, nB = pl.ConnB.Count;
        (float up, float down, float len) Bump(int from, int to)
        {
            float up = 0, down = 0, len = 0; var cum = new List<float> { 0 };
            for (int k = from + 1; k <= to; k++) { len += new Vector2(r[k].x - r[k - 1].x, r[k].z - r[k - 1].z).Length(); cum.Add(len); }
            if (len < 1f) return (0, 0, 0);
            for (int k = from; k <= to; k++)
            {
                float lin = Mathf.Lerp(r[from].y, r[to].y, cum[k - from] / len), d = r[k].y - lin;
                up = Mathf.Max(up, d); down = Mathf.Max(down, -d);
            }
            return (up, down, len);
        }
        var a = Bump(0, nA - 1); var b = Bump(r.Length - nB, r.Length - 1);
        ok = inA <= IslandLinkBeachesIn + 0.1f && inB <= IslandLinkBeachesIn + 0.1f && hA <= IslandLinkBeachesH + 0.1f && hB <= IslandLinkBeachesH + 0.1f && a.up <= 2.5f && b.up <= 2.5f && a.down <= 2.5f && b.down <= 2.5f;
        return $"trench {pl.TrenchLen:0} m straight; portal A {inA:0} m inland, {hA:0.0} m high; portal B {inB:0} m inland, {hB:0.0} m high; land route A {a.len:0} m (over its line +{a.up:0.0} / −{a.down:0.0} m), B {b.len:0} m (+{b.up:0.0} / −{b.down:0.0} m); joins '{pl.JA?.Path?.name}' and '{pl.JB?.Path?.name}'";
    }
}
