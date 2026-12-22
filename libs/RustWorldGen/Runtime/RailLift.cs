using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// Rails after Process Procedural Objects: the game bakes the rail collision mesh into the height map, so the ground
    /// stands at the sleeper tops / rail heads and, drawn from the nodes, the track sits in the dirt. The editor draws its
    /// rails above the ground, so it looked fine there. Every rail node is raised by rail.lift (only the saved path and
    /// the ground stay as they are). An end on a monument's track (Start / End and not on another rail) keeps its height,
    /// blended over BlendNodes so the monument link (0.1 m) still holds; ends on another rail's node (junctions) get the
    /// full lift like that node, so the game still joins them.
    /// </summary>
    public static class RailLift
    {
        public const int BlendNodes = 8;
        public static string LastLog = "";

        public static void Apply()
        {
            LastLog = "";
            float lift = Tune.F("rail.lift");
            var rails = TerrainMeta.Path?.Rails;
            if (lift == 0f || rails == null || rails.Count == 0) return;
            bool OnOther(PathList self, Vector3 p)
            {
                var c = Cell(p);
                foreach (PathList o in rails)
                {
                    if (o == self || o?.Path?.Points == null) continue;
                    foreach (Vector3 q in o.Path.Points) if (Cell(q) == c) return true;
                }
                return false;
            }
            int moved = 0, blended = 0;
            foreach (PathList r in rails)
            {
                var pts = r?.Path?.Points;
                if (pts == null || pts.Length < 2) continue;
                bool circ = r.Path.Circular;
                bool fixA = !circ && r.Start && !OnOther(r, pts[0]), fixB = !circ && r.End && !OnOther(r, pts[^1]);
                for (int i = 0; i < pts.Length; i++)
                {
                    float w = 1f;
                    if (fixA) w = Mathf.Min(w, Mathf.SmoothStep(0f, 1f, i / (float)BlendNodes));
                    if (fixB) w = Mathf.Min(w, Mathf.SmoothStep(0f, 1f, (pts.Length - 1 - i) / (float)BlendNodes));
                    pts[i].y += lift * w;
                }
                r.Path.RecalculateTangents();
                moved++; if (fixA || fixB) blended++;
            }
            LastLog = $"{moved} rail(s) raised {lift:0.00} m above the baked ground ({blended} with a monument end kept)";
            Debug.Log("[raillift] " + LastLog);
        }

        static (int, int) Cell(Vector3 p) => (Mathf.RoundToInt(p.x * 20f), Mathf.RoundToInt(p.z * 20f));
    }
}
