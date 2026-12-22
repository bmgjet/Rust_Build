using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>An area procedural prefabs and paths must keep out of (a fixed-position custom prefab of the editor).
    /// Corners = the measured footprint (convex quad, Unity world x / z, in order); Margin = extra clear ground around it.</summary>
    public sealed class KeepOutArea
    {
        public string Name = "";
        public float[] X = new float[4], Z = new float[4];
        public float Margin = 20f;
    }

    /// <summary>
    /// procmon24: keep-out areas of the running generation. Every prefab spawn that runs the terrain filters (monuments of all
    /// kinds, cliffs, rocks, decor) is rejected when its footprint (monument bounds, terrain placements / modifiers / checks /
    /// anchors, colliders) comes within Margin of an area; the road / rail / power line cost maps make the area impassable
    /// (the path finders detour); rivers stop before it; the placement map reports it as blocked. What was kept out is listed
    /// in <see cref="Summary"/>.
    /// </summary>
    public static class KeepOut
    {
        sealed class Area
        {
            public KeepOutArea Src;
            public Vector2[] P = new Vector2[4];
            public Vector2 C; public float R;   // bounding circle of the corners
            public int Monuments, Others, Cells, Rivers, Dropped;
            public readonly SortedDictionary<string, int> Names = new(StringComparer.Ordinal), DroppedNames = new(StringComparer.Ordinal);
        }

        static Area[] areas = Array.Empty<Area>();
        static readonly object gate = new();
        static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, float[]> rects = new();   // prefab id -> local footprint (minX, minZ, maxX, maxZ)
        public static bool Any => areas.Length > 0;

        internal static void Begin(WorldGenConfig cfg)
        {
            RoadGuard.Begin();   // gen28
            lock (gate) rects.Clear();
            var list = new List<Area>();
            foreach (var k in cfg?.KeepOuts ?? new List<KeepOutArea>())
            {
                if (k?.X == null || k.Z == null || k.X.Length < 3 || k.X.Length != k.Z.Length) continue;
                var a = new Area { Src = k, P = new Vector2[k.X.Length] };
                for (int i = 0; i < k.X.Length; i++) { a.P[i] = new Vector2(k.X[i], k.Z[i]); a.C += a.P[i]; }
                a.C /= k.X.Length;
                foreach (var p in a.P) a.R = Mathf.Max(a.R, (p - a.C).magnitude);
                list.Add(a);
            }
            areas = list.ToArray();
            if (areas.Length > 0) Debug.Log($"[keepout] {areas.Length} area(s): " + string.Join(", ", areas.Select(a => $"{a.Src.Name} at ({a.C.x:F0}, {a.C.y:F0}) r {a.R:F0} m + {a.Src.Margin:F0} m")));
        }

        internal static void End() { RoadGuard.End(); areas = Array.Empty<Area>(); lock (gate) rects.Clear(); }

        /// <summary>One line per area: what it kept out.</summary>
        public static List<string> Summary()
        {
            var r = new List<string>();
            foreach (var a in areas)
            {
                var parts = new List<string>();
                if (a.Names.Count > 0) parts.Add($"monuments kept out: {string.Join(", ", a.Names.OrderByDescending(n => n.Value).Take(8).Select(n => n.Key))}{(a.Names.Count > 8 ? $" +{a.Names.Count - 8} more" : "")}");
                if (a.Others > 0) parts.Add($"{a.Others} rock / cliff / decor tries refused");
                if (a.Cells > 0) parts.Add($"roads, rails and power lines routed around ({a.Cells} blocked cells)");
                if (a.Rivers > 0) parts.Add($"{a.Rivers} river tries stopped");
                if (a.Dropped > 0) parts.Add($"{a.Dropped} leftover prefab(s) removed ({string.Join(", ", a.DroppedNames.Select(n => $"{n.Key} ×{n.Value}"))})");
                r.Add($"{a.Src.Name}: " + (parts.Count == 0 ? "nothing came near" : string.Join("; ", parts)));
            }
            return r;
        }

        // ---------------------------------------------------------------- geometry
        // separating axis test of convex polygons with a gap: true when they are closer than gap on every axis of both
        static bool Near(Vector2[] a, Vector2[] b, float gap)
        {
            return !Separated(a, b, a, gap) && !Separated(a, b, b, gap);
        }
        static bool Separated(Vector2[] a, Vector2[] b, Vector2[] edges, float gap)
        {
            for (int i = 0; i < edges.Length; i++)
            {
                Vector2 e = edges[(i + 1) % edges.Length] - edges[i];
                Vector2 n = new Vector2(-e.y, e.x);
                float len = n.magnitude; if (len < 1e-6f) continue;
                n /= len;
                float a0 = float.MaxValue, a1 = float.MinValue, b0 = float.MaxValue, b1 = float.MinValue;
                foreach (var p in a) { float d = Vector2.Dot(p, n); a0 = Mathf.Min(a0, d); a1 = Mathf.Max(a1, d); }
                foreach (var p in b) { float d = Vector2.Dot(p, n); b0 = Mathf.Min(b0, d); b1 = Mathf.Max(b1, d); }
                if (a1 + gap <= b0 || b1 + gap <= a0) return true;
            }
            return false;
        }
        // point / circle against an area grown by gap (along the area's own edge normals)
        static bool PointNear(Area a, float x, float z, float gap)
        {
            var q = new Vector2(x, z);
            if ((q - a.C).sqrMagnitude > (a.R + gap) * (a.R + gap) * 2.01f) return false;
            var P = a.P;
            for (int i = 0; i < P.Length; i++)
            {
                Vector2 e = P[(i + 1) % P.Length] - P[i];
                Vector2 n = new Vector2(-e.y, e.x);
                float len = n.magnitude; if (len < 1e-6f) continue;
                n /= len;
                float a0 = float.MaxValue, a1 = float.MinValue;
                foreach (var p in P) { float d = Vector2.Dot(p, n); a0 = Mathf.Min(a0, d); a1 = Mathf.Max(a1, d); }
                float dq = Vector2.Dot(q, n);
                if (dq <= a0 - gap || dq >= a1 + gap) return false;
            }
            return true;
        }

        /// <summary>Index of the first area whose footprint + margin + extra comes within reach of the circle, or -1.</summary>
        public static int HitCircle(float x, float z, float radius, float extra = 0f)
        {
            var A = areas;
            for (int i = 0; i < A.Length; i++) if (PointNear(A[i], x, z, A[i].Src.Margin + extra + radius)) return i;
            return -1;
        }

        // the prefab's footprint in its own space: monument bounds, terrain placements, modifiers, checks, anchors, solid colliders
        internal static float[] LocalRect(Prefab prefab)
        {
            if (rects.TryGetValue(prefab.ID, out var have)) return have;
            lock (gate)
            {
                if (rects.TryGetValue(prefab.ID, out have)) return have;
                float x0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, z1 = float.MinValue;
                void Add(float x, float z, float r) { x0 = Mathf.Min(x0, x - r); z0 = Mathf.Min(z0, z - r); x1 = Mathf.Max(x1, x + r); z1 = Mathf.Max(z1, z + r); }
                void Box(Vector3 c, Vector3 e, Quaternion q, Vector3 at)
                {
                    for (int k = 0; k < 4; k++) { var p = at + q * (c + new Vector3((k & 1) == 0 ? -e.x : e.x, 0f, (k & 2) == 0 ? -e.z : e.z)); Add(p.x, p.z, 0f); }
                }
                var go = prefab.Object;
                try
                {
                    if (go != null)
                    {
                        var mi = go.GetComponent<MonumentInfo>();
                        if (mi != null && mi.Bounds.extents.sqrMagnitude > 0f) Box(mi.Bounds.center, mi.Bounds.extents, Quaternion.identity, Vector3.zero);
                        var lib = prefab.Attribute ?? PrefabAttribute.server;
                        foreach (var tp in lib.FindAll<TerrainPlacement>(prefab.ID)) Box(tp.offset, tp.extents, tp.worldRotation, tp.worldPosition);
                        foreach (var m in lib.FindAll<TerrainModifier>(prefab.ID)) if (m is not TerrainPlacementBlocked) Add(m.worldPosition.x, m.worldPosition.z, m.Radius);
                        foreach (var c in lib.FindAll<TerrainCheck>(prefab.ID)) Add(c.worldPosition.x, c.worldPosition.z, c.Extents);
                        foreach (var c in lib.FindAll<TerrainAnchor>(prefab.ID)) Add(c.worldPosition.x, c.worldPosition.z, c.Extents);
                        Vector3 root = go.transform.position;
                        foreach (var col in go.GetComponentsInChildren<Collider>(false))
                        {
                            if (col == null || col.isTrigger || !col.enabled || col is TerrainCollider) continue;
                            var b = col.bounds;
                            if (b.extents.sqrMagnitude <= 0f || b.extents.x > 2000f || b.extents.z > 2000f) continue;
                            Add(b.center.x - root.x, b.center.z - root.z, 0f); Add(b.min.x - root.x, b.min.z - root.z, 0f); Add(b.max.x - root.x, b.max.z - root.z, 0f);
                        }
                    }
                }
                catch (Exception ex) { Debug.LogWarning($"[keepout] footprint of {prefab.Name}: {ex.Message}"); }
                Add(0f, 0f, 1f);
                return rects[prefab.ID] = new[] { x0, z0, x1, z1 };
            }
        }

        /// <summary>True (and counted) when the prefab at this spot would reach into a keep-out area.</summary>
        public static bool Blocks(Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale)
        {
            var A = areas;
            if (A.Length == 0 || prefab == null) return false;
            float[] r = LocalRect(prefab);
            float sx = Mathf.Abs(scale.x), sz = Mathf.Abs(scale.z);
            float reach = Mathf.Sqrt(Mathf.Max(r[0] * r[0], r[2] * r[2]) * sx * sx + Mathf.Max(r[1] * r[1], r[3] * r[3]) * sz * sz);
            Vector2[] poly = null;
            for (int i = 0; i < A.Length; i++)
            {
                var a = A[i];
                float d = (new Vector2(pos.x, pos.z) - a.C).magnitude;
                if (d > a.R + reach + a.Src.Margin + 1f) continue;
                if (poly == null)
                {
                    poly = new Vector2[4];
                    for (int k = 0; k < 4; k++)
                    {
                        var p = pos + rot * new Vector3(((k == 0 || k == 3) ? r[0] : r[2]) * sx, 0f, (k < 2 ? r[1] : r[3]) * sz);
                        poly[k] = new Vector2(p.x, p.z);
                    }
                }
                if (!Near(poly, a.P, a.Src.Margin)) continue;
                bool mon = prefab.Name != null && prefab.Name.IndexOf("/monument/", StringComparison.OrdinalIgnoreCase) >= 0;
                lock (gate)
                {
                    if (mon) { a.Monuments++; string n = System.IO.Path.GetFileNameWithoutExtension(prefab.Name); a.Names[n] = a.Names.TryGetValue(n, out int c) ? c + 1 : 1; }
                    else a.Others++;
                }
                return true;
            }
            return false;
        }

        /// <summary>Cost map cells (j = x, i = z, centres) within the areas' margin + pad become impassable.</summary>
        public static void BlockCostmap(int[,] map, float pad)
        {
            var A = areas;
            if (A.Length == 0 || map == null) return;
            int n = map.GetLength(0);
            float cell = TerrainMeta.Size.x / n;
            foreach (var a in A)
            {
                float g = a.Src.Margin + pad, reach = a.R + g + cell;
                int j0 = Mathf.Max(0, (int)((a.C.x - reach - TerrainMeta.Position.x) / cell)), j1 = Mathf.Min(n - 1, (int)((a.C.x + reach - TerrainMeta.Position.x) / cell));
                int i0 = Mathf.Max(0, (int)((a.C.y - reach - TerrainMeta.Position.z) / cell)), i1 = Mathf.Min(n - 1, (int)((a.C.y + reach - TerrainMeta.Position.z) / cell));
                int cnt = 0;
                for (int i = i0; i <= i1; i++)
                    for (int j = j0; j <= j1; j++)
                    {
                        float x = TerrainMeta.Position.x + (j + 0.5f) * cell, z = TerrainMeta.Position.z + (i + 0.5f) * cell;
                        if (!PointNear(a, x, z, g + cell * 0.71f)) continue;
                        if (map[j, i] != int.MaxValue) cnt++;
                        map[j, i] = int.MaxValue;
                    }
                lock (gate) a.Cells += cnt;
            }
        }

        /// <summary>A river point: true (counted once per call site) when the river must stop here.</summary>
        public static bool StopsRiver(Vector3 p, float radius)
        {
            int i = HitCircle(p.x, p.z, radius);
            if (i < 0) return false;
            lock (gate) areas[i].Rivers++;
            return true;
        }

        /// <summary>Marks the areas (+ margin) in the placement map's keep-out layer (not cleared by its Reset).</summary>
        internal static void Rasterize(TerrainPlacementMap map)
        {
            if (map == null) return;
            if (areas.Length == 0 || map.res <= 0) { map.keep = null; return; }
            int res = map.res;
            var keep = new bool[res * res];
            float cell = TerrainMeta.Size.x / res;
            foreach (var a in areas)
            {
                float reach = a.R + a.Src.Margin + cell;
                int j0 = Mathf.Max(0, (int)((a.C.x - reach - TerrainMeta.Position.x) / cell)), j1 = Mathf.Min(res - 1, (int)((a.C.x + reach - TerrainMeta.Position.x) / cell));
                int i0 = Mathf.Max(0, (int)((a.C.y - reach - TerrainMeta.Position.z) / cell)), i1 = Mathf.Min(res - 1, (int)((a.C.y + reach - TerrainMeta.Position.z) / cell));
                for (int i = i0; i <= i1; i++)
                    for (int j = j0; j <= j1; j++)
                        if (PointNear(a, TerrainMeta.Position.x + (j + 0.5f) * cell, TerrainMeta.Position.z + (i + 0.5f) * cell, a.Src.Margin)) keep[i * res + j] = true;
            }
            map.keep = keep;
        }

        /// <summary>Last resort after all steps: prefabs the hooks could not stop (path objects …) standing inside an area + half its margin are removed
        /// (not underground ones: train tunnel pieces pass below and a missing piece would break the tunnel).</summary>
        internal static void DropLeftovers(List<RustBuild.MapIO.PrefabData> prefabs, int from)
        {
            if (areas.Length == 0 || prefabs == null) return;
            for (int k = prefabs.Count - 1; k >= Math.Max(0, from); k--)
            {
                var p = prefabs[k];
                if (p?.position == null) continue;
                var hm = TerrainMeta.HeightMap;
                if (hm != null && p.position.y < hm.GetHeight(new Vector3(p.position.x, 0f, p.position.z)) - 8f) continue;   // underground (train tunnels): never on the surface
                for (int i = 0; i < areas.Length; i++)
                {
                    if (!PointNear(areas[i], p.position.x, p.position.z, areas[i].Src.Margin * 0.5f)) continue;
                    prefabs.RemoveAt(k);
                    string n = System.IO.Path.GetFileNameWithoutExtension(StringPool.Get(p.id) ?? p.id.ToString());
                    lock (gate) { areas[i].Dropped++; areas[i].DroppedNames[n] = areas[i].DroppedNames.TryGetValue(n, out int c) ? c + 1 : 1; }
                    break;
                }
            }
        }
    }
}
