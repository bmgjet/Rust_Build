using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>big53 verifier: ground height at a few points before every generator step (Points null = off).</summary>
    public static class HeightProbe
    {
        public static List<Vector2> Points;
        public static readonly List<string> Log = new();
        public static void Step(string type)
        {
            var hm = TerrainMeta.HeightMap;
            if (Points == null || Points.Count == 0 || hm == null || !hm.src.IsCreated) return;
            var sb = new System.Text.StringBuilder(type ?? "end").Append(':');
            foreach (var p in Points) sb.Append(' ').Append(hm.GetHeight(new Vector3(p.x, 0f, p.y)).ToString("0.00"));
            lock (Log) Log.Add(sb.ToString());
        }
    }
}
