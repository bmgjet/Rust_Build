using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// The ground in front of a monument's rail exits stays free of other monuments. Monuments are placed by several steps
    /// (large ones first, medium ones later), each keeping only its own monuments apart, so an apartment complex could stand
    /// 80 m in front of the train yard's rail exit and the rail network never reached the yard on that side. Every placed
    /// monument (World.AddPrefab, category Monument) records its footprint and a corridor out from each rail connection
    /// (TerrainPathConnect, type Rail); a candidate whose footprint reaches a corridor, or whose own corridors reach a placed
    /// monument, is refused (PlaceMonuments.GetDistanceInfo).
    /// </summary>
    public static class RailExits
    {
        public static bool On = true;
        public static float Length = 150f, HalfWidth = 25f;
        static readonly List<(Vector2 a, Vector2 b, string name)> corridors = new();
        static readonly List<(Vector2 c, float r, string name)> footprints = new();

        public static void Reset() { corridors.Clear(); footprints.Clear(); }

        static float Radius(MonumentInfo m, Vector3 scale)
        {
            var e = m.Bounds.extents;
            return Mathf.Max(e.x * Mathf.Abs(scale.x), e.z * Mathf.Abs(scale.z));
        }

        static List<(Vector2 a, Vector2 b)> Exits(Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale)
        {
            var res = new List<(Vector2, Vector2)>();
            if (prefab?.Object == null) return res;
            var root = prefab.Object.transform.position;
            var c0 = new Vector2(pos.x, pos.z);
            foreach (var t in prefab.Object.GetComponentsInChildren<TerrainPathConnect>(true))
            {
                if (t.Type != InfrastructureType.Rail) continue;
                var w = pos + rot * Vector3.Scale(t.transform.position - root, scale);
                var a = new Vector2(w.x, w.z); var d = a - c0;
                if (d.sqrMagnitude < 1f) continue;
                res.Add((a, a + d.normalized * Length));
            }
            return res;
        }

        public static void Register(Prefab prefab, Vector3 pos, Quaternion rot, Vector3 scale)
        {
            if (!On || prefab?.Object == null) return;
            var m = prefab.Object.GetComponent<MonumentInfo>();
            if (m == null) return;
            string n = System.IO.Path.GetFileNameWithoutExtension(prefab.Name);
            footprints.Add((new Vector2(pos.x, pos.z), Radius(m, scale), n));
            foreach (var (a, b) in Exits(prefab, pos, rot, scale)) corridors.Add((a, b, n));
        }

        static float SegDist(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a; float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Mathf.Max(1e-4f, ab.sqrMagnitude));
            return (a + ab * t - p).magnitude;
        }

        /// <summary>gen60: the lake / oasis / swamp whose water this spot lies in (their WaterBody is a disc over the whole
        /// prefab: a tunnel entrance cut below its water inside it showed the lake's water over the entrance), else null.</summary>
        public static string InWater(Vector3 pos, float pad)
        {
            if (!On) return null;
            var p = new Vector2(pos.x, pos.z);
            foreach (var (fc, fr, n) in footprints)
                if ((n.StartsWith("ue_lake") || n.StartsWith("ue_oasis") || n.Contains("swamp") || n.StartsWith("ice_lake")) && (fc - p).magnitude < fr + pad) return n;
            return null;
        }

        /// <summary>The name of the monument whose rail exit this placement would block (or that would block its own), else null.</summary>
        public static string Blocks(Prefab<MonumentInfo> prefab, Vector3 pos, Quaternion rot, Vector3 scale)
        {
            if (!On || prefab?.Component == null) return null;
            var c = new Vector2(pos.x, pos.z); float r = Radius(prefab.Component, scale);
            foreach (var (a, b, n) in corridors) if (SegDist(c, a, b) < r + HalfWidth) return n;
            foreach (var (a, b) in Exits(prefab, pos, rot, scale))
                foreach (var (fc, fr, n) in footprints) if (SegDist(fc, a, b) < fr + HalfWidth && (fc - a).magnitude > 1f) return n;
            return null;
        }
    }
}
