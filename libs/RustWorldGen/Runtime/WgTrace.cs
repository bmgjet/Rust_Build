using System.Globalization;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>Debug trace of placement checks (env WG_TRACE=step:file); same lines as the ProcDump game mod for diffing.</summary>
    public static class WgTrace
    {
        public static System.IO.TextWriter W;
        public static System.IO.TextWriter D;   // deep trace (WG_TRACE_DEEP=1): height/normal/topology lookups, exact float bits
        static int _deepLines;
        public static string X(float v) => System.BitConverter.SingleToInt32Bits(v).ToString("x8");
        public static string X(Vector3 v) => X(v.x) + "," + X(v.y) + "," + X(v.z);
        public static void Deep(string s) { if (++_deepLines > 2000000) { D.Dispose(); D = null; return; } D.WriteLine(s); }
        public static string F(float v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        public static string N(string name) => System.IO.Path.GetFileNameWithoutExtension(name);
        static int _lines;
        public static void L(string kind, string name, Vector3 p, string rest) { if (++_lines > 3000000) return; W.WriteLine($"{kind} {N(name)} {F(p.x)} {F(p.z)} {rest}"); }

        public static void Begin(int step)
        {
            End();
            string env = System.Environment.GetEnvironmentVariable("WG_TRACE");
            if (string.IsNullOrEmpty(env)) return;
            int c = env.IndexOf(':');
            if (c <= 0 || !int.TryParse(env.Substring(0, c), out int s) || s != step) return;
            W = new System.IO.StreamWriter(env.Substring(c + 1)) { AutoFlush = false };
            _lines = 0;
            if (System.Environment.GetEnvironmentVariable("WG_TRACE_DEEP") == "1") { D = W; _deepLines = 0; }
        }

        public static void End() { W?.Dispose(); W = null; D = null; }

        /// <summary>Env WG_DUMP_BEFORE=17,21:dir saves the world state before those steps (pre_17.map …), like the ProcDump game mod.</summary>
        public static void DumpBefore(int step)
        {
            string env = System.Environment.GetEnvironmentVariable("WG_DUMP_BEFORE");
            if (string.IsNullOrEmpty(env)) return;
            int c = env.LastIndexOf(':');
            if (c <= 0 || System.Array.IndexOf(env.Substring(0, c).Split(','), step.ToString()) < 0) return;
            var w = new RustBuild.MapIO.WorldData { size = World.Size };
            w.prefabs.AddRange(World.Serialization.world.prefabs);
            void M(string n, byte[] d) { if (d != null) w.maps.Add(new RustBuild.MapIO.MapData { name = n, data = d }); }
            M("height", TerrainMeta.HeightMap?.ToByteArray()); M("splat", TerrainMeta.SplatMap?.ToByteArray()); M("biome", TerrainMeta.BiomeMap?.ToByteArray());
            M("topology", TerrainMeta.TopologyMap?.ToByteArray()); M("alpha", TerrainMeta.AlphaMap?.ToByteArray()); M("water", TerrainMeta.WaterMap?.ToByteArray());
            M("placement", TerrainMeta.PlacementMap?.ToByteArray());
            foreach (var l in new[] { TerrainMeta.Path.Roads, TerrainMeta.Path.Rivers, TerrainMeta.Path.Powerlines, TerrainMeta.Path.Rails })
                foreach (var p in l) w.paths.Add(World.PathListToPathData(p));
            RustBuild.MapIO.WorldFile.Save(System.IO.Path.Combine(env.Substring(c + 1), $"pre_{step:00}.map"), w);
        }
    }
}
