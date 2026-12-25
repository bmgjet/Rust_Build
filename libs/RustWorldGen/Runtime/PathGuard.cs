// gen63: a road's or rail's terrain fade (16 m for roads, up to 32 m for rails) no longer runs over the carriageway of another
// road or rail. Where two paths pass close at different heights (a road below a rail line or a road on the hill above it,
// bugs8 at 233,507: a rail 20 m higher and 30 m away buried the road under its embankment fade, after the road had already
// been levelled) the fade of the upper one is shrunk so it stops at the edge of the other path, rising from nothing at that
// edge to full strength Margin metres away. Its own core (the road surface and padding) is never touched.
using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    public static class PathGuard
    {
        public static float Margin = 6f;
        struct Cell { public int Id; public float Along, Edge; }
        static Dictionary<int, Cell> _cells;
        static Dictionary<PathList, int> _ids;
        static int _res;

        public static bool Active => _cells != null;
        /// <summary>Paths a run leaves alone (WorldGenConfig.OnlyPaths): no fade over them either.</summary>
        internal static readonly List<PathList> Kept = new();

        /// <summary>The carriageways of these paths (their points as they are now), each cell keeping the nearest one.</summary>
        public static void Build(IEnumerable<PathList> paths)
        {
            var hm = TerrainMeta.HeightMap; if (hm == null) { Clear(); return; }
            _res = hm.res; _cells = new Dictionary<int, Cell>(); _ids = new Dictionary<PathList, int>();
            var all = new List<PathList>(paths); all.AddRange(Kept);
            foreach (var pl in all)
            {
                if (pl?.Path == null || _ids.ContainsKey(pl)) continue;
                int id = _ids.Count; _ids[pl] = id;
                float len = pl.Path.Length, half = pl.Width * 0.5f;
                for (float d = 0f; d <= len; d += 1f)
                {
                    var p = pl.Path.GetPoint(d);
                    float core = PathList.GetRadius(d, len, half, pl.RandomScale, false) + pl.OuterPadding, reach = core + Margin;
                    hm.ForEach(p, reach, (x, z) =>
                    {
                        if (x < 0 || z < 0 || x >= _res || z >= _res) return;
                        var w = TerrainMeta.Denormalize(new Vector3(hm.Coordinate(x), 0f, hm.Coordinate(z)));
                        float e = new Vector2(w.x - p.x, w.z - p.z).magnitude - core;
                        if (e > Margin) return;
                        int k = z * _res + x;
                        if (!_cells.TryGetValue(k, out var c) || e < c.Edge) _cells[k] = new Cell { Id = id, Along = d, Edge = e };
                    });
                }
            }
        }

        public static void Clear() { _cells = null; _ids = null; }

        /// <summary>How much of path <paramref name="pl"/>'s fade (at distance <paramref name="d"/> along it) may reach cell x, z: 0 on
        /// another path's carriageway (or a far-off stretch of its own), rising to 1 at Margin past its edge.</summary>
        public static float Fade(PathList pl, float d, int x, int z, float span)
        {
            if (_cells == null || !_cells.TryGetValue(z * _res + x, out var c)) return 1f;
            if (_ids.TryGetValue(pl, out int id) && id == c.Id)
            {
                float dd = Mathf.Abs(c.Along - d);
                if (pl.Path.Circular) dd = Mathf.Min(dd, pl.Path.Length - dd);
                if (dd <= span) return 1f;
            }
            return Mathf.Clamp01(c.Edge / Margin);
        }
    }
}
