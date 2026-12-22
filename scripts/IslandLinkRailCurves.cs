using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// link42: the island link rail rounded in its vertical transitions so the above-ground train (locomotive + wagons) fits.
// Cause: the profile was straight lines with sharp kinks (ramp foot, ramp top at the portal, every grade change of the
// land routes that follow the ground). A rigid car on a kink dips its overhangs into the floor in a sag and its middle
// into the ground over a crest: the Train Test found "terrain over the track" at the foot of the ramp and on a land route.
//   • Whole rail (land route A, trench, land route B) smoothed in horizontal arc length with an 80 m running mean: the
//     grade limit is kept (a mean of a function within the slope stays within it) and every grade change becomes a
//     vertical curve of radius ≥ 80 m / Δgrade (≥ 160 m for the worst 25 % → −25 % change; the locomotive's 13.5 m
//     wheelbase and 3.4 m overhangs then sit within 0.15 m of the rail, under its 0.25 m bogie gap).
//   • Ends: the two nodes at each junction keep their place (game junction rule); the smoothing is faded in from them.
//   • Under the sea the floor never rises above the roof limit (≥ 8 m of water over the roof, or what was there): where the
//     mean would lift it, the floor is lowered there first and smoothed again.
//   • The trench profile, the trench terrain and the land routes' ground all take the smoothed heights.
public partial class Main
{
    const float IslandLinkRailCurvesWindow = 80f, IslandLinkRailCurvesCapMargin = 0.3f;

    // floor limit under the sea at profile sample i (roof top ≤ max(seabed, −8 m)), +∞ elsewhere
    static float IslandLinkRailCurvesCap(NzPlan pl, int i) => pl.NatMin[i] < 0f ? Mathf.Max(pl.NatMin[i], -NzShip) - NzClear - NzRoof - IslandLinkRailCurvesCapMargin : float.PositiveInfinity;

    void IslandLinkRailCurvesSmooth(NzPlan pl, NzSettings s)   // Hook (NzFinish, after the rail nodes)
    {
        var r = pl.Rail; int n = r.Count;
        if (n < 6) return;
        float g = s.Slope / 100f;
        var sN = new float[n];
        for (int k = 1; k < n; k++) sN[k] = sN[k - 1] + new Vector2(r[k].X - r[k - 1].X, r[k].Z - r[k - 1].Z).Length();
        float L = sN[n - 1];
        if (L < 20f) return;
        // trench part in arc length: [sA, sA + TrenchLen] (straight, u = U0 + s − sA)
        float sA = sN[pl.ConnA.Count - 1];
        const float ds = 1f;
        int pad = (int)(IslandLinkRailCurvesWindow / ds), M = Mathf.CeilToInt(L / ds) + 1, T = M + 2 * pad;
        float S(int j) => (j - pad) * ds;   // arc length of sample j (padded both sides)
        float Node(float sv)
        {
            if (sv <= sN[1]) return r[0].Y + (r[1].Y - r[0].Y) * sv / Mathf.Max(1e-3f, sN[1]);
            if (sv >= sN[n - 2]) return r[n - 2].Y + (r[n - 1].Y - r[n - 2].Y) * (sv - sN[n - 2]) / Mathf.Max(1e-3f, sN[n - 1] - sN[n - 2]);
            int k = System.Array.BinarySearch(sN, sv); if (k < 0) k = ~k; k = System.Math.Clamp(k, 1, n - 1);
            return Mathf.Lerp(r[k - 1].Y, r[k].Y, (sv - sN[k - 1]) / Mathf.Max(1e-3f, sN[k] - sN[k - 1]));
        }
        var y = new float[T]; var cap = new float[T]; var fixd = new bool[T];
        for (int j = 0; j < T; j++)
        {
            float sv = S(j); y[j] = Node(sv); cap[j] = float.PositiveInfinity;
            fixd[j] = sv <= sN[1] || sv >= sN[n - 2];   // junction end nodes and the padding along their tangents
            float u = pl.U0 + sv - sA;
            if (sv >= sA && sv <= sA + pl.TrenchLen) cap[j] = IslandLinkRailCurvesCap(pl, NzIdx(pl, u));
        }
        int hw = (int)(IslandLinkRailCurvesWindow * 0.5f / ds);
        float[] Mean(float[] a)
        {
            var o = (float[])a.Clone(); var pre = new double[T + 1];
            for (int j = 0; j < T; j++) pre[j + 1] = pre[j] + a[j];
            for (int j = hw; j < T - hw; j++) o[j] = (float)((pre[j + hw + 1] - pre[j - hw]) / (2 * hw + 1));
            return o;
        }
        float[] sm = y;
        for (int it = 0; it < 10; it++)
        {
            sm = Mean(y);
            float worst = 0f; var ex = new float[T];
            for (int j = 0; j < T; j++) { ex[j] = sm[j] - cap[j]; if (ex[j] > worst) worst = ex[j]; }
            if (worst <= 0.01f) break;
            // lower the input around every point the mean lifts over the cap, keep the grade limit, smooth again
            var low = new float[T];
            for (int j = 0; j < T; j++) if (ex[j] > 0f) for (int q = System.Math.Max(0, j - hw); q <= System.Math.Min(T - 1, j + hw); q++) low[q] = Mathf.Max(low[q], ex[j] + 0.05f);
            for (int j = 0; j < T; j++) if (!fixd[j]) y[j] -= low[j];
            for (int j = 1; j < T; j++) if (!fixd[j]) y[j] = Mathf.Min(y[j], y[j - 1] + g * ds);
            for (int j = T - 2; j >= 0; j--) if (!fixd[j]) y[j] = Mathf.Min(y[j], y[j + 1] + g * ds);
            for (int j = 0; j < T; j++) if (!fixd[j]) y[j] = Mathf.Min(y[j], cap[j]);
        }
        // fade the change out of the two fixed nodes at each end
        float Corr(float sv)
        {
            float Lin(float s0, float d0, float s1, float d1, float x) => d0 + (d1 - d0) * (x - s0) / Mathf.Max(1e-3f, s1 - s0);
            float Get(float x) { float f = (x + pad * ds) / ds; int j = System.Math.Clamp((int)f, 0, T - 2); return Mathf.Lerp(sm[j], sm[j + 1], f - j); }
            float c = 0f;
            float a0 = Get(sN[0]) - r[0].Y, a1 = Get(sN[1]) - r[1].Y;
            float b0 = Get(sN[n - 2]) - r[n - 2].Y, b1 = Get(sN[n - 1]) - r[n - 1].Y;
            if (sv <= sN[1]) c += Lin(sN[0], a0, sN[1], a1, sv);
            else c += a1 * (1f - Mathf.SmoothStep(0f, 1f, (sv - sN[1]) / IslandLinkRailCurvesWindow));
            if (sv >= sN[n - 2]) c += Lin(sN[n - 2], b0, sN[n - 1], b1, sv);
            else c += b0 * (1f - Mathf.SmoothStep(0f, 1f, (sN[n - 2] - sv) / IslandLinkRailCurvesWindow));
            return c;
        }
        float Out(float sv)
        {
            float f = (sv + pad * ds) / ds; int j = System.Math.Clamp((int)f, 0, T - 2);
            float v = Mathf.Lerp(sm[j], sm[j + 1], f - j) - Corr(sv);
            float u = pl.U0 + sv - sA;
            if (sv >= sA && sv <= sA + pl.TrenchLen) v = Mathf.Min(v, IslandLinkRailCurvesCap(pl, NzIdx(pl, u)) + IslandLinkRailCurvesCapMargin);
            return v;
        }
        for (int k = 2; k < n - 2; k++) r[k] = new Vector3(r[k].X, Out(sN[k]), r[k].Z);
        // the plan follows: land routes and the trench profile
        for (int k = 0; k < pl.ConnA.Count && k < n; k++) pl.ConnA[k] = r[k];
        for (int k = 0; k < pl.ConnB.Count; k++) { int ri = n - 1 - k; if (ri >= 0) pl.ConnB[k] = r[ri]; }
        for (int i = 0; i < pl.Us.Length; i++)
            if (pl.Us[i] >= pl.U0 && pl.Us[i] <= pl.U1) pl.Ys[i] = Out(sA + pl.Us[i] - pl.U0);
        pl.MinWater = float.MaxValue;
        for (int i = NzIdx(pl, pl.U0); i <= NzIdx(pl, pl.U1); i++) if (pl.NatMin[i] < 0f) pl.MinWater = Mathf.Min(pl.MinWater, -NzRoofTop(pl, i));
    }

    // smallest vertical curve radius (m) of a rail polyline over ≥ 6 m chords, for the verifier
    static float IslandLinkRailCurvesMinVRadius(IList<Vector3> r)
    {
        float best = float.MaxValue;
        for (int k = 1; k + 1 < r.Count; k++)
        {
            float d0 = new Vector2(r[k].X - r[k - 1].X, r[k].Z - r[k - 1].Z).Length(), d1 = new Vector2(r[k + 1].X - r[k].X, r[k + 1].Z - r[k].Z).Length();
            if (d0 < 3f || d1 < 3f) continue;
            float g0 = (r[k].Y - r[k - 1].Y) / d0, g1 = (r[k + 1].Y - r[k].Y) / d1, dg = Mathf.Abs(g1 - g0);
            if (dg > 1e-4f) best = Mathf.Min(best, (d0 + d1) * 0.5f / dg);
        }
        return best;
    }
}
