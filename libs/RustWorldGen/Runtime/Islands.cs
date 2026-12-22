using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>A land mass found by <see cref="IslandMap"/>. World (Unity) coordinates.</summary>
    public sealed class Island
    {
        public int Index;                       // 0 = biggest
        public float CenterX, CenterZ;          // land centroid
        public float MinX, MinZ, MaxX, MaxZ;    // land bounds
        public float RegionMinX, RegionMinZ, RegionMaxX, RegionMaxZ;   // bounds of everything closest to this island (incl. sea)
        public double AreaKm2;
        public float ExtentX => MaxX - MinX;
        public float ExtentZ => MaxZ - MinZ;
        public override string ToString() => $"island {Index}: centre ({CenterX:F0}, {CenterZ:F0}), {ExtentX:F0}×{ExtentZ:F0} m, {AreaKm2:F2} km²";
    }

    /// <summary>
    /// Multi Island mode: finds the islands (connected land above the island sea level, biggest first, at least the
    /// minimum area, at most the max count) on the current height map and splits the whole map into regions (every
    /// cell belongs to the nearest island, so harbours, lighthouses and other coastal or offshore spots near an island
    /// belong to it). Steps that assume one centred island run once per island with <see cref="Current"/> set.
    /// Also tracks the monuments already placed (Don't double up monuments).
    /// </summary>
    public static class IslandMap
    {
        public static bool Enabled => Tune.B("island.multi");
        public static bool NoDouble => Tune.B("mon.nodouble");
        /// <summary>Island the running step is working on (null = whole map, the game's behaviour).</summary>
        public static Island Current { get; private set; }

        static List<Island> islands;
        static int res;
        static float x0, z0, cell;
        static short[] land, owner;   // land: island index of land cells (-1 = sea / ignored land); owner: nearest island
        static readonly HashSet<string> placedExact = new(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> placedVariant = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Islands of the last generation / step run (for reports).</summary>
        public static List<Island> Last { get; private set; } = new();

        public static void Reset()
        {
            islands = null; land = owner = null; Current = null;
            placedExact.Clear(); placedVariant.Clear(); uniqueCache.Clear();
            Last = new List<Island>();
        }

        public static IReadOnlyList<Island> Islands
        {
            get { if (islands == null) Detect(); return islands; }
        }

        /// <summary>Runs <paramref name="body"/> once per island with <see cref="Current"/> set (or once for the whole map when Multi Island is off or no island qualifies).</summary>
        public static void ForEach(Action<Island, int> body)
        {
            if (!Enabled || Islands.Count == 0) { body(null, 0); return; }
            var prev = Current;
            try
            {
                for (int i = 0; i < islands.Count; i++) { Current = islands[i]; body(islands[i], i); }
            }
            finally { Current = prev; }
        }

        public static void With(Island isl, Action body)
        {
            var prev = Current;
            Current = isl;
            try { body(); } finally { Current = prev; }
        }

        static void Detect()
        {
            islands = new List<Island>();
            if (TerrainMeta.HeightMap == null) return;
            float size = TerrainMeta.Size.x;
            res = Mathf.Clamp(Mathf.RoundToInt(size / 4f), 128, 1024);
            cell = size / res; x0 = TerrainMeta.Position.x; z0 = TerrainMeta.Position.z;
            float sea = Tune.F("island.sealevel");
            int n = res * res;
            var isLand = new bool[n];
            var hm = TerrainMeta.HeightMap;
            for (int z = 0; z < res; z++)
                for (int x = 0; x < res; x++)
                    isLand[z * res + x] = hm.GetHeight((x + 0.5f) / res, (z + 0.5f) / res) > sea;
            // connected components (4-neighbour)
            var comp = new int[n]; Array.Fill(comp, -1);
            var sizes = new List<int>();
            var queue = new int[n];
            for (int s = 0; s < n; s++)
            {
                if (!isLand[s] || comp[s] >= 0) continue;
                int id = sizes.Count, qh = 0, qt = 0, count = 0;
                comp[s] = id; queue[qt++] = s;
                while (qh < qt)
                {
                    int c = queue[qh++]; count++;
                    int cx = c % res, cz = c / res;
                    if (cx > 0) Visit(c - 1); if (cx < res - 1) Visit(c + 1);
                    if (cz > 0) Visit(c - res); if (cz < res - 1) Visit(c + res);
                    void Visit(int o) { if (isLand[o] && comp[o] < 0) { comp[o] = id; queue[qt++] = o; } }
                }
                sizes.Add(count);
            }
            double cellKm2 = (double)cell * cell / 1e6;
            double minArea = Tune.D("island.minarea");
            int maxIslands = Tune.I("island.max");
            var chosen = Enumerable.Range(0, sizes.Count).Where(i => sizes[i] * cellKm2 >= minArea && sizes[i] > 0)
                .OrderByDescending(i => sizes[i]).ThenBy(i => i).Take(maxIslands).ToArray();
            var map = new short[sizes.Count]; Array.Fill(map, (short)-1);
            for (int k = 0; k < chosen.Length; k++) map[chosen[k]] = (short)k;
            land = new short[n]; owner = new short[n];
            Array.Fill(owner, (short)-1);
            var sx = new double[chosen.Length]; var sz = new double[chosen.Length];
            var bb = new int[chosen.Length, 4];
            for (int k = 0; k < chosen.Length; k++) { bb[k, 0] = bb[k, 1] = int.MaxValue; bb[k, 2] = bb[k, 3] = int.MinValue; }
            int qt2 = 0;
            for (int c = 0; c < n; c++)
            {
                short k = comp[c] >= 0 ? map[comp[c]] : (short)-1;
                land[c] = k;
                if (k < 0) continue;
                owner[c] = k; queue[qt2++] = c;
                int cx = c % res, cz = c / res;
                sx[k] += cx; sz[k] += cz;
                if (cx < bb[k, 0]) bb[k, 0] = cx; if (cz < bb[k, 1]) bb[k, 1] = cz;
                if (cx > bb[k, 2]) bb[k, 2] = cx; if (cz > bb[k, 3]) bb[k, 3] = cz;
            }
            // regions: multi-source BFS (8-neighbour) from the islands' land
            for (int qh = 0; qh < qt2; qh++)
            {
                int c = queue[qh]; short k = owner[c];
                int cx = c % res, cz = c / res;
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = cx + dx, nz = cz + dz;
                        if ((dx | dz) == 0 || nx < 0 || nz < 0 || nx >= res || nz >= res) continue;
                        int o = nz * res + nx;
                        if (owner[o] < 0) { owner[o] = k; queue[qt2++] = o; }
                    }
            }
            var rb = new int[chosen.Length, 4];
            for (int k = 0; k < chosen.Length; k++) { rb[k, 0] = rb[k, 1] = int.MaxValue; rb[k, 2] = rb[k, 3] = int.MinValue; }
            for (int c = 0; c < n; c++)
            {
                short k = owner[c]; if (k < 0) continue;
                int cx = c % res, cz = c / res;
                if (cx < rb[k, 0]) rb[k, 0] = cx; if (cz < rb[k, 1]) rb[k, 1] = cz;
                if (cx > rb[k, 2]) rb[k, 2] = cx; if (cz > rb[k, 3]) rb[k, 3] = cz;
            }
            for (int k = 0; k < chosen.Length; k++)
            {
                int cnt = sizes[chosen[k]];
                islands.Add(new Island
                {
                    Index = k, AreaKm2 = cnt * cellKm2,
                    CenterX = x0 + ((float)(sx[k] / cnt) + 0.5f) * cell, CenterZ = z0 + ((float)(sz[k] / cnt) + 0.5f) * cell,
                    MinX = x0 + bb[k, 0] * cell, MinZ = z0 + bb[k, 1] * cell, MaxX = x0 + (bb[k, 2] + 1) * cell, MaxZ = z0 + (bb[k, 3] + 1) * cell,
                    RegionMinX = x0 + rb[k, 0] * cell, RegionMinZ = z0 + rb[k, 1] * cell, RegionMaxX = x0 + (rb[k, 2] + 1) * cell, RegionMaxZ = z0 + (rb[k, 3] + 1) * cell,
                });
            }
            Last = new List<Island>(islands);
            Debug.Log($"[islands] {islands.Count} island(s) (of {sizes.Count} land masses, min {minArea} km², sea level {sea} m): " + string.Join("; ", islands));
        }

        static int Cell(float x, float z)
        {
            int cx = Mathf.Clamp((int)((x - x0) / cell), 0, res - 1), cz = Mathf.Clamp((int)((z - z0) / cell), 0, res - 1);
            return cz * res + cx;
        }
        /// <summary>Nearest island (region) at a world position, -1 when there are no islands.</summary>
        public static int OwnerAt(float x, float z) { if (islands == null) Detect(); return owner == null || res == 0 ? -1 : owner[Cell(x, z)]; }
        /// <summary>Island whose land is at a world position, -1 for sea or ignored small land.</summary>
        public static int LandAt(float x, float z) { if (islands == null) Detect(); return land == null || res == 0 ? -1 : land[Cell(x, z)]; }
        /// <summary>Multi Island: the position belongs to an island past the N largest that get rails ("island.rails").</summary>
        public static bool SkipRails(Vector3 pos) => Enabled && Islands.Count > 0 && OwnerAt(pos.x, pos.z) >= Tune.I("island.rails");
        /// <summary>True when no island is being worked on, or the position is in the current island's region.</summary>
        public static bool InCurrent(float x, float z) => Current == null || OwnerAt(x, z) == Current.Index;

        /// <summary>Blocks (int.MaxValue) every path-finding cell outside the current island's region. Returns a copy.</summary>
        public static int[,] MaskCostmap(int[,] costmap)
        {
            if (Current == null) return costmap;
            int len = costmap.GetLength(0);
            var c = (int[,])costmap.Clone();
            for (int i = 0; i < len; i++)
            {
                float z = TerrainMeta.DenormalizeZ((i + 0.5f) / len);
                for (int j = 0; j < len; j++)
                    if (OwnerAt(TerrainMeta.DenormalizeX((j + 0.5f) / len), z) != Current.Index) c[j, i] = int.MaxValue;
            }
            return c;
        }

        // ---- Don't double up monuments
        static string Variant(string name)
        {
            int n = name.Length;
            return n > 2 && name[n - 2] == '_' && char.IsLetter(name[n - 1]) ? name.Substring(0, n - 2) : name;
        }
        static string Name(string path) => System.IO.Path.GetFileNameWithoutExtension(path ?? "").ToLowerInvariant();
        public static void NoteMonument(string path)
        {
            string n = Name(path);
            if (n.Length == 0) return;
            placedExact.Add(n); placedVariant.Add(Variant(n));
        }
        public static bool IsPlaced(string path)
        {
            string n = Name(path);
            return Tune.B("mon.nodouble.variants") ? placedVariant.Contains(Variant(n)) : placedExact.Contains(n);
        }
        /// <summary>Key used to tell monuments apart (its no-duplicate group, else the prefab name, without the layout letter when that option is on).</summary>
        public static string Key(string path) => UniqueGroup(path) ?? (Tune.B("mon.nodouble.variants") ? Variant(Name(path)) : Name(path));

        // ---- Multi Island: monuments that are never placed twice (WorldGenConfig.UniqueMonuments)
        public static readonly string[] DefaultUnique = { "compound", "bandit_town", "harbor", "ferry_terminal", "apartments_complex" };
        /// <summary>Entry matching a prefab name: the name itself or the name plus a _suffix (harbor → harbor_1, harbor_2).</summary>
        public static bool UniqueMatch(string entry, string name) =>
            entry.Length > 0 && (name.Equals(entry, StringComparison.OrdinalIgnoreCase) || name.Length > entry.Length + 1 && name[entry.Length] == '_' && name.StartsWith(entry, StringComparison.OrdinalIgnoreCase));
        /// <summary>No-duplicate group of a monument in Multi Island mode (the list entry), null when it may repeat.</summary>
        public static string UniqueGroup(string path)
        {
            var list = WorldGenContext.Config?.UniqueMonuments;
            if (!Enabled || list == null || list.Count == 0 || path == null) return null;
            return uniqueCache.GetOrAdd(path, p =>
            {
                string n = Name(p);
                foreach (var e in list) { string k = e?.Trim().ToLowerInvariant() ?? ""; if (UniqueMatch(k, n)) return "unique:" + k; }
                return null;
            });
        }
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> uniqueCache = new(StringComparer.Ordinal);
        /// <summary>True when a monument of the same no-duplicate group is already on the map.</summary>
        public static bool IsUniquePlaced(string path)
        {
            string g = UniqueGroup(path);
            if (g == null) return false;
            string k = g.Substring(7);
            foreach (var n in placedExact) if (UniqueMatch(k, n)) return true;
            return false;
        }
    }
}
