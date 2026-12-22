using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// gen28: roads and rails kept clear. Every prefab World.AddPrefab spawns after the roads / rails exist is refused when
    /// its footprint (KeepOut's: monument bounds, terrain placements / modifiers / checks / anchors, solid colliders; at
    /// least the pivot) comes within Margin of a road or rail surface (path width / 2). The game itself only tests the pivot's
    /// topology for roadside props (e.g. the water treatment pipe access points stood on a crossing road). Monuments (they
    /// bring their own road pieces), power line pieces (their wires), train tunnel entrances (on the rails), sound emitters
    /// and underground pieces are left alone. Counts per prefab are in <see cref="LastSummary"/>.
    /// </summary>
    public static class RoadGuard
    {
        public static bool Enabled = true;
        public static float Margin = 1f;
        public static string LastSummary = "";
        public static int LastRefused;

        static readonly object gate = new();
        static readonly SortedDictionary<string, int> names = new(StringComparer.Ordinal);
        static int refused;
        static bool active;
        // segment grid (Unity x / z), rebuilt when the road / rail lists change
        const float Cell = 32f;
        static (Vector2 a, Vector2 b, float hw, string owner)[] segs = Array.Empty<(Vector2, Vector2, float, string)>();
        static Dictionary<long, List<int>> grid = new();
        static long stamp = -1;

        internal static void Begin() { lock (gate) { rects.Clear(); names.Clear(); refused = 0; active = true; stamp = -1; segs = Array.Empty<(Vector2, Vector2, float, string)>(); grid = new(); } }

        internal static void End()
        {
            lock (gate)
            {
                if (!active) return;
                active = false;
                LastRefused = refused;
                LastSummary = refused == 0 ? "" : $"{refused} prefab{(refused == 1 ? "" : "s")} kept off roads / rails (" + string.Join(", ", names.OrderByDescending(k => k.Value).Take(6).Select(k => $"{k.Key} {k.Value}")) + (names.Count > 6 ? ", …" : "") + ")";
                if (refused > 0) Debug.Log("[roadguard] " + LastSummary);
            }
        }

        static bool Exempt(string category, string name)
        {
            string n = name ?? "";
            if (category == "Monument" && n.IndexOf("/monument/maintainables/", StringComparison.OrdinalIgnoreCase) < 0) return true;
            if (category != null && category.StartsWith("Powerline", StringComparison.OrdinalIgnoreCase)) return true;
            if (category != null && category.StartsWith("River", StringComparison.OrdinalIgnoreCase)) return true;
            return n.IndexOf("powerline", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("train_tunnel", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("riversound", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("/clutter/", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("/dungeon", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // the prefab's solid footprint in its own space: monument bounds and solid colliders (not the terrain modifiers'
        // blend radius, which reaches far past a rock); at least the pivot ± 0.75 m
        static readonly Dictionary<uint, float[]> rects = new();
        static float[] SolidRect(Prefab prefab)
        {
            if (rects.TryGetValue(prefab.ID, out var have)) return have;
            float x0 = -0.75f, z0 = -0.75f, x1 = 0.75f, z1 = 0.75f;
            void Add(float x, float z) { x0 = Mathf.Min(x0, x); z0 = Mathf.Min(z0, z); x1 = Mathf.Max(x1, x); z1 = Mathf.Max(z1, z); }
            try
            {
                var go = prefab.Object;
                if (go != null)
                {
                    var mi = go.GetComponent<MonumentInfo>();
                    if (mi != null && mi.Bounds.extents.sqrMagnitude > 0f) { var c = mi.Bounds.center; var e = mi.Bounds.extents; Add(c.x - e.x, c.z - e.z); Add(c.x + e.x, c.z + e.z); }
                    Vector3 root = go.transform.position;
                    foreach (var rd in go.GetComponentsInChildren<Renderer>(false))
                    {
                        if (rd == null || !rd.enabled) continue;
                        var b = rd.bounds;
                        if (b.extents.sqrMagnitude <= 0f || b.extents.x > 500f || b.extents.z > 500f) continue;
                        Add(b.min.x - root.x, b.min.z - root.z); Add(b.max.x - root.x, b.max.z - root.z);
                    }
                    foreach (var col in go.GetComponentsInChildren<Collider>(false))
                    {
                        if (col == null || col.isTrigger || !col.enabled || col is TerrainCollider) continue;
                        var b = col.bounds;
                        if (b.extents.sqrMagnitude <= 0f || b.extents.x > 500f || b.extents.z > 500f) continue;
                        Add(b.min.x - root.x, b.min.z - root.z); Add(b.max.x - root.x, b.max.z - root.z);
                    }
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[roadguard] footprint of {prefab.Name}: {ex.Message}"); }
            return rects[prefab.ID] = new[] { x0, z0, x1, z1 };
        }

        static void Rebuild()
        {
            var tp = TerrainMeta.Path;
            long st = 0;
            if (tp != null)
            {
                foreach (var r in tp.Roads) st = st * 31 + (r?.Path?.Points?.Length ?? 0) + 7;
                foreach (var r in tp.Rails) st = st * 37 + (r?.Path?.Points?.Length ?? 0) + 11;
            }
            if (st == stamp) return;
            stamp = st;
            var list = new List<(Vector2, Vector2, float, string)>();
            if (tp != null)
                foreach (var p in tp.Roads.Concat(tp.Rails))
                {
                    var pts = p?.Path?.Points;
                    if (pts == null || pts.Length < 2) continue;
                    float hw = Mathf.Max(1f, p.Width * 0.5f);
                    for (int i = 0; i + 1 < pts.Length; i++) list.Add((new Vector2(pts[i].x, pts[i].z), new Vector2(pts[i + 1].x, pts[i + 1].z), hw, p.Name));
                }
            segs = list.ToArray();
            var g = new Dictionary<long, List<int>>();
            for (int i = 0; i < segs.Length; i++)
            {
                var (a, b, hw, _) = segs[i];
                float r = hw + Margin + 2f;
                int x0 = (int)Mathf.Floor((Mathf.Min(a.x, b.x) - r) / Cell), x1 = (int)Mathf.Floor((Mathf.Max(a.x, b.x) + r) / Cell);
                int z0 = (int)Mathf.Floor((Mathf.Min(a.y, b.y) - r) / Cell), z1 = (int)Mathf.Floor((Mathf.Max(a.y, b.y) + r) / Cell);
                for (int x = x0; x <= x1; x++) for (int z = z0; z <= z1; z++) { long k = ((long)x << 32) ^ (uint)z; if (!g.TryGetValue(k, out var l)) g[k] = l = new List<int>(); l.Add(i); }
            }
            grid = g;
        }

        static float SegDist(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a; float l2 = ab.sqrMagnitude;
            float t = l2 < 1e-6f ? 0f : Mathf.Clamp01(Vector2.Dot(p - a, ab) / l2);
            return (a + ab * t - p).magnitude;
        }

        static bool Cross(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
        {
            float D(Vector2 o, Vector2 p, Vector2 q) => (p.x - o.x) * (q.y - o.y) - (p.y - o.y) * (q.x - o.x);
            float d1 = D(a, b, c), d2 = D(a, b, d), d3 = D(c, d, a), d4 = D(c, d, b);
            return (d1 > 0) != (d2 > 0) && (d3 > 0) != (d4 > 0);
        }

        /// <summary>Distance from a convex quad (corners in order) to a segment; 0 when they touch.</summary>
        static float QuadDist(Vector2[] q, Vector2 a, Vector2 b)
        {
            bool Inside(Vector2 p)
            {
                bool pos = false, neg = false;
                for (int i = 0; i < 4; i++) { var u = q[i]; var v = q[(i + 1) & 3]; float c = (v.x - u.x) * (p.y - u.y) - (v.y - u.y) * (p.x - u.x); if (c > 0) pos = true; else if (c < 0) neg = true; }
                return !(pos && neg);
            }
            if (Inside(a) || Inside(b)) return 0f;
            float best = float.MaxValue;
            for (int i = 0; i < 4; i++)
            {
                var u = q[i]; var v = q[(i + 1) & 3];
                if (Cross(u, v, a, b)) return 0f;
                best = Mathf.Min(best, Mathf.Min(Mathf.Min(SegDist(u, a, b), SegDist(v, a, b)), Mathf.Min(SegDist(a, u, v), SegDist(b, u, v))));
            }
            return best;
        }

        /// <summary>True (and counted) when this spawn would stand on a road or rail.</summary>
        public static bool Blocks(string category, Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale)
        {
            if (!Enabled || !active || prefab == null || Exempt(category, prefab.Name)) return false;
            var tp = TerrainMeta.Path;
            if (tp == null || (tp.Roads.Count == 0 && tp.Rails.Count == 0)) return false;
            var hm = TerrainMeta.HeightMap;
            if (hm != null && pos.y < hm.GetHeight(pos) - 6f) return false;   // underground
            lock (gate)
            {
                Rebuild();
                if (segs.Length == 0) return false;
                float[] r = SolidRect(prefab);
                float sx = Mathf.Abs(scale.x), sz = Mathf.Abs(scale.z);
                var q = new Vector2[4];
                for (int k = 0; k < 4; k++)
                {
                    var p = pos + rot * new Vector3(((k == 0 || k == 3) ? r[0] : r[2]) * sx, 0f, (k < 2 ? r[1] : r[3]) * sz);
                    q[k] = new Vector2(p.x, p.z);
                }
                float reach = 0f; var c = new Vector2(pos.x, pos.z);
                foreach (var v in q) reach = Mathf.Max(reach, (v - c).magnitude);
                int x0 = (int)Mathf.Floor((c.x - reach) / Cell), x1 = (int)Mathf.Floor((c.x + reach) / Cell);
                int z0 = (int)Mathf.Floor((c.y - reach) / Cell), z1 = (int)Mathf.Floor((c.y + reach) / Cell);
                for (int x = x0; x <= x1; x++)
                    for (int z = z0; z <= z1; z++)
                    {
                        if (!grid.TryGetValue(((long)x << 32) ^ (uint)z, out var l)) continue;
                        foreach (int i in l)
                        {
                            var (a, b, hw, owner) = segs[i];
                            if (owner == category) continue;   // a road's own objects (bus stops, signs) stand beside it by design
                            if (SegDist(c, a, b) > hw + Margin + reach) continue;
                            if (QuadDist(q, a, b) >= hw + Margin) continue;
                            refused++;
                            string n = System.IO.Path.GetFileNameWithoutExtension(prefab.Name ?? "?");
                            names[n] = names.TryGetValue(n, out int cnt) ? cnt + 1 : 1;
                            return true;
                        }
                    }
            }
            return false;
        }
    }
}
