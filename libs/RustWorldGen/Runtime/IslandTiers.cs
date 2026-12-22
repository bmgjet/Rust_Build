using System;
using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// Multi Island "monument tiers per island": the native topology generator spreads Tier0/1/2 across the whole map
    /// along the loot axis, so with several islands one island can end up all tier 0. This re-spreads the tiers inside
    /// each island's region along the same direction (taken from the generated tier map: tier 0 centre → tier 2 centre,
    /// else the loot axis angle), with the world config's tier percentages measured on that island's land.
    /// The native generator also marks only the biggest land mass as Mainland (main monuments, tunnel entrances and
    /// others need it), so every island's land gets the Mainland topology too.
    /// </summary>
    public static class IslandTiers
    {
        const int Tier0 = TerrainTopology.TIER0, Tier1 = TerrainTopology.TIER1, Tier2 = TerrainTopology.TIER2, All = Tier0 | Tier1 | Tier2;

        public static void Apply(bool tiers)
        {
            var islands = IslandMap.Islands;
            var topo = TerrainMeta.TopologyMap;
            if (islands.Count == 0 || topo == null) return;
            int[] map = topo.dst.Array ?? topo.src.Array;
            int res = topo.res;
            int mainland = 0;
            for (int z = 0; z < res; z++)
            {
                float wz = TerrainMeta.DenormalizeZ((z + 0.5f) / res);
                for (int x = 0; x < res; x++)
                {
                    int i = z * res + x;
                    if ((map[i] & TerrainTopology.MAINLAND) == 0 && IslandMap.LandAt(TerrainMeta.DenormalizeX((x + 0.5f) / res), wz) >= 0
                        && TerrainMeta.HeightMap.GetHeight((x + 0.5f) / res, (z + 0.5f) / res) > 0f) { map[i] |= TerrainTopology.MAINLAND; mainland++; }
                }
            }
            Debug.Log($"[islands] Mainland topology added on {mainland} texels of the islands");
            if (!tiers) return;
            // direction of the generated gradient
            double s0x = 0, s0z = 0, s2x = 0, s2z = 0; long n0 = 0, n2 = 0;
            for (int z = 0; z < res; z++)
                for (int x = 0; x < res; x++)
                {
                    int t = map[z * res + x];
                    if ((t & Tier0) != 0) { s0x += x; s0z += z; n0++; }
                    else if ((t & Tier2) != 0) { s2x += x; s2z += z; n2++; }
                }
            float dx, dz;
            if (n0 > 0 && n2 > 0 && Math.Abs(s2x / n2 - s0x / n0) + Math.Abs(s2z / n2 - s0z / n0) > 1)
            { dx = (float)(s2x / n2 - s0x / n0); dz = (float)(s2z / n2 - s0z / n0); }
            else { float a = TerrainMeta.LootAxisAngle * Mathf.Deg2Rad; dx = Mathf.Cos(a); dz = Mathf.Sin(a); }
            float len = Mathf.Sqrt(dx * dx + dz * dz); dx /= len; dz /= len;
            float p0 = Mathf.Max(0f, World.Config.PercentageTier0), p1 = Mathf.Max(0f, World.Config.PercentageTier1), p2 = Mathf.Max(0f, World.Config.PercentageTier2);
            float sum = p0 + p1 + p2; if (sum <= 0f) { p0 = p1 = p2 = 1f; sum = 3f; }
            p0 /= sum; p1 /= sum;

            var owner = new short[res * res];
            var proj = new float[res * res];
            var landProj = new List<float>[islands.Count];
            for (int k = 0; k < islands.Count; k++) landProj[k] = new List<float>();
            for (int z = 0; z < res; z++)
            {
                float wz = TerrainMeta.DenormalizeZ((z + 0.5f) / res);
                for (int x = 0; x < res; x++)
                {
                    float wx = TerrainMeta.DenormalizeX((x + 0.5f) / res);
                    int i = z * res + x, k = IslandMap.OwnerAt(wx, wz);
                    owner[i] = (short)k;
                    if (k < 0) continue;
                    proj[i] = (wx - islands[k].CenterX) * dx + (wz - islands[k].CenterZ) * dz;
                    if (IslandMap.LandAt(wx, wz) == k) landProj[k].Add(proj[i]);
                }
            }
            var q0 = new float[islands.Count]; var q1 = new float[islands.Count];
            for (int k = 0; k < islands.Count; k++)
            {
                var l = landProj[k];
                if (l.Count == 0) { q0[k] = q1[k] = float.MaxValue; continue; }
                l.Sort();
                q0[k] = l[Mathf.Clamp((int)(p0 * l.Count), 0, l.Count - 1)];
                q1[k] = l[Mathf.Clamp((int)((p0 + p1) * l.Count), 0, l.Count - 1)];
                if (p0 <= 0f) q0[k] = float.MinValue;
                if (p0 + p1 >= 1f) q1[k] = float.MaxValue;
            }
            for (int i = 0; i < map.Length; i++)
            {
                int k = owner[i];
                if (k < 0) continue;
                float t = proj[i];
                map[i] = (map[i] & ~All) | (t < q0[k] ? Tier0 : t < q1[k] ? Tier1 : Tier2);
            }
            Debug.Log($"[islands] tiers re-spread per island along ({dx:F2}, {dz:F2}), {p0:P0}/{p1:P0}/{1 - p0 - p1:P0}");
        }
    }
}
