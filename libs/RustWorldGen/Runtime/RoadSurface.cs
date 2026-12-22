using System.Linq;
using UnityEngine;
using SN = System.Numerics;

namespace RustWorldGen
{
    /// <summary>Road surfaces in the generator (RoadFix in RiverFix.cs), after Process Procedural Objects baked the road meshes.</summary>
    public static class RoadSurface
    {
        public static bool On = true;
        public static string LastLog = "";

        public static void Apply()
        {
            LastLog = "";
            var roads = TerrainMeta.Path?.Roads;
            var hm = TerrainMeta.HeightMap; var topo = TerrainMeta.TopologyMap;
            if (!On || roads == null || roads.Count == 0 || hm == null || topo == null) return;
            int res = hm.res;
            var specs = roads.Where(r => r?.Path?.Points != null && r.Hierarchy < 2).Select(r => new RoadFix.Road
            {
                Nodes = r.Path.Points.Select(p => new SN.Vector3(p.x, p.y, p.z)).ToArray(), Width = r.Width, RandomScale = r.RandomScale,
            }).ToList();
            const int keep = TerrainTopology.RAIL | TerrainTopology.MONUMENT;
            var news = RoadFix.Run(specs, res, TerrainMeta.Size.x, c => hm.GetHeight(c % res, c / res), (x, z) => hm.GetHeight(new Vector3(x, 0f, z)),
                c => (topo.GetTopology(hm.Coordinate(c % res), hm.Coordinate(c / res)) & keep) != 0, out float most);
            foreach (var kv in news) hm.SetHeight(kv.Key % res, kv.Key / res, TerrainMeta.NormalizeY(kv.Value));
            if (news.Count > 0)
            {
                LastLog = $"{news.Count} road texels lowered to the road surface (up to {most:0.00} m)";
                Debug.Log("[roadsurface] " + LastLog);
            }
        }
    }
}
