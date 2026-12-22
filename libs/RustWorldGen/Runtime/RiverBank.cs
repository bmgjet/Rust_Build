using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using SN = System.Numerics;

namespace RustWorldGen
{
    /// <summary>
    /// River banks + water map in the generator (RiverFix.cs), before Process Procedural Objects: later steps (mostly the
    /// Rail Terrain step where a rail runs beside a river, also roads and monument flattening) can cut the ground next to a
    /// river below its water, and narrow upstream reaches get too few water-map cells from the river meshes. Banks are only
    /// raised (never on rails, monuments or the sea); the water map is only raised, so the meshes' AddToWaterMap (a max as
    /// well) still applies on top.
    /// </summary>
    public static class RiverBank
    {
        public static bool On = true;
        public static string LastLog = "";

        public static void Apply()
        {
            LastLog = "";
            var rivers = TerrainMeta.Path?.Rivers;
            var hm = TerrainMeta.HeightMap; var wm = TerrainMeta.WaterMap; var topo = TerrainMeta.TopologyMap;
            if (!On || rivers == null || rivers.Count == 0 || hm == null || wm == null || topo == null || wm.res != hm.res) return;
            int res = hm.res;
            var specs = rivers.Where(r => r?.Path?.Points != null).Select(r => new RiverFix.River
            {
                Nodes = r.Path.Points.Select(p => new SN.Vector3(p.x, p.y, p.z)).ToArray(),
                Width = r.Width, RandomScale = r.RandomScale, MeshOffset = r.MeshOffset,
            }).ToList();
            const int keep = TerrainTopology.RAIL | TerrainTopology.MONUMENT | TerrainTopology.OCEAN;
            var fix = RiverFix.Run(specs, res, TerrainMeta.Size.x,
                c => hm.GetHeight(c % res, c / res), c => wm.GetHeight(c % res, c / res),
                c => (topo.GetTopology(hm.Coordinate(c % res), hm.Coordinate(c / res)) & keep) != 0);
            foreach (var kv in fix.Height) hm.SetHeight(kv.Key % res, kv.Key / res, TerrainMeta.NormalizeY(kv.Value));
            foreach (var kv in fix.Water) wm.SetHeight(kv.Key % res, kv.Key / res, TerrainMeta.NormalizeY(kv.Value));
            LastLog = fix.ToString();
            Debug.Log("[riverbank] " + LastLog);
        }
    }
}
