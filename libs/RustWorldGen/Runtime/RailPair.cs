using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace RustWorldGen
{
    /// <summary>
    /// final56: rails running close beside each other at heights the ground between them cannot hold. A branch leaving a main
    /// line that climbs a hill at 30 % ran 4–9 m beside it and 8 m under it: whichever rail bed was shaped last took the
    /// other's ground (the main line flew 10 m). Two beds d metres apart can differ by no more than the 45° bank between
    /// them, (d − 2 × <see cref="RailBed.Half"/> − margins) × <see cref="RailBed.BankSlope"/>. The rail of the higher hierarchy
    /// (the branch; the later one between equals) is brought within that of the other, node by node, and the change is spread
    /// along it with the game's ¼ ½ ¼ smoothing so no kink is left. Ends that are not on another rail (monument tracks) stay.
    /// </summary>
    public static class RailPair
    {
        public static bool On = true;
        public static float Reach = 14f, Share = 0.6f, Swing = 3f;   // Share: the part of the bank between them a height difference may use (the beds' own fills / cuts take the rest)
        public static string LastLog = "";

        public sealed class Rail { public SN.Vector3[] P; public int Hierarchy; public bool Closed; public string Name; }

        /// <summary>Returns the rails whose heights changed (new node arrays) and logs where.</summary>
        public static Dictionary<int, SN.Vector3[]> Clamp(IList<Rail> rails)
        {
            var res = new Dictionary<int, SN.Vector3[]>();
            var log = new List<string>();
            if (!On || rails == null) { LastLog = ""; return res; }
            float W = RailBed.Half + RailBed.Margin;
            for (int bi = 0; bi < rails.Count; bi++)
            {
                var B = rails[bi]; if (B?.P == null || B.P.Length < 3) continue;
                var p = (SN.Vector3[])B.P.Clone(); int n = p.Length;
                bool endOn0 = OnOther(rails, bi, p[0]), endOn1 = OnOther(rails, bi, p[^1]);
                float worst = 0f; int touched = 0;
                for (int pass = 0; pass < 6; pass++)
                {
                    var want = new float[n]; var fixedAt = new bool[n]; bool any = false;
                    for (int k = 0; k < n; k++)
                    {
                        want[k] = p[k].Y;
                        if (!B.Closed && ((k == 0 && !endOn0) || (k == n - 1 && !endOn1))) continue;
                        for (int ai = 0; ai < rails.Count; ai++)
                        {
                            if (ai == bi) continue;
                            var A = rails[ai]; if (A?.P == null || A.P.Length < 2) continue;
                            if (A.Hierarchy > B.Hierarchy || (A.Hierarchy == B.Hierarchy && ai > bi)) continue;   // B gives way to A
                            float ay = Nearest(A.P, p[k], out float d);
                            if (d > Reach) continue;
                            float lim = MathF.Max(0f, d - 2f * W - Swing) * RailBed.BankSlope * Share;   // Swing: the cars' ends on a tight bend reach past the bed
                            float y = MathF.Min(MathF.Max(want[k], ay - lim), ay + lim);
                            if (MathF.Abs(y - want[k]) > 0.02f) { if (pass == 0) worst = MathF.Max(worst, MathF.Abs(y - want[k])); want[k] = y; fixedAt[k] = true; any = true; }
                        }
                    }
                    if (!any) break;
                    // the change, spread along the rail (smoothed deltas, the clamped nodes held)
                    var dlt = new float[n];
                    for (int k = 0; k < n; k++) dlt[k] = want[k] - p[k].Y;
                    for (int it = 0; it < 24; it++)
                    {
                        var nd = (float[])dlt.Clone();
                        for (int k = 1; k < n - 1; k++)
                        {
                            if (fixedAt[k]) continue;
                            nd[k] = dlt[k - 1] * 0.25f + dlt[k] * 0.5f + dlt[k + 1] * 0.25f;
                        }
                        if (!B.Closed) { if (!endOn0) nd[0] = 0f; if (!endOn1) nd[^1] = 0f; }
                        dlt = nd;
                    }
                    for (int k = 0; k < n; k++) if (MathF.Abs(dlt[k]) > 1e-3f) { p[k].Y += dlt[k]; if (MathF.Abs(dlt[k]) > 0.05f) touched++; }
                }
                if (touched > 0) { res[bi] = p; log.Add($"{B.Name}: {touched} node moves, up to {worst:0.0} m"); }
            }
            LastLog = res.Count == 0 ? "" : $"{res.Count} rail(s) brought within the bank of the rail beside them: " + string.Join(", ", log);
            return res;
        }

        static bool OnOther(IList<Rail> rails, int self, SN.Vector3 e)
        {
            for (int i = 0; i < rails.Count; i++)
            {
                if (i == self || rails[i]?.P == null) continue;
                foreach (var q in rails[i].P) if (MathF.Abs(q.X - e.X) < 0.1f && MathF.Abs(q.Z - e.Z) < 0.1f) return true;
            }
            return false;
        }

        // height of the polyline at its nearest point to q (horizontal), d = that distance
        static float Nearest(SN.Vector3[] P, SN.Vector3 q, out float d)
        {
            d = float.MaxValue; float y = q.Y;
            for (int i = 0; i + 1 < P.Length; i++)
            {
                var a = P[i]; var b = P[i + 1];
                if (MathF.Abs(a.X - q.X) > Reach + 20f && MathF.Abs(b.X - q.X) > Reach + 20f) continue;
                float abx = b.X - a.X, abz = b.Z - a.Z, l2 = abx * abx + abz * abz;
                float t = l2 < 1e-6f ? 0f : Math.Clamp(((q.X - a.X) * abx + (q.Z - a.Z) * abz) / l2, 0f, 1f);
                float px = a.X + abx * t - q.X, pz = a.Z + abz * t - q.Z, dd = MathF.Sqrt(px * px + pz * pz);
                if (dd < d) { d = dd; y = a.Y + (b.Y - a.Y) * t; }
            }
            return y;
        }
    }
}
