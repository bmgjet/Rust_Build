using System;
using System.Collections.Generic;
using System.Linq;
using RustWorldGen;

namespace RustWorldGen
{
    public enum TuneKind { Float, Int, Bool }

    /// <summary>
    /// One generator knob that is a hard-coded constant in the game (MapGenny patches most of these with Harmony).
    /// Default = the game's value. HardMin/HardMax only guard against crashes and endless loops — anything inside is
    /// allowed, however silly. UiMin/UiMax are the spin box's suggested range (the editor lets users go past it).
    /// </summary>
    public sealed class TuneDef
    {
        public string Key, Group, Label, Tooltip;
        public TuneKind Kind;
        public double Default, HardMin, HardMax, UiMin, UiMax, Step;
    }

    /// <summary>
    /// All tunables by group. The editor builds its settings tabs from this list (group = tab), so a new knob only
    /// needs an entry here plus a <see cref="Tune"/> read where the game used the constant.
    /// </summary>
    public static partial class TuneRegistry
    {
        public static readonly List<TuneDef> All = new();
        static readonly Dictionary<string, TuneDef> byKey = new(StringComparer.Ordinal);
        public static TuneDef Get(string key) => byKey.TryGetValue(key, out var d) ? d : null;

        public static void Add(string group, string key, string label, TuneKind kind, double def, double hardMin, double hardMax, double uiMin = double.NaN, double uiMax = double.NaN, double step = double.NaN, string tooltip = null)
        {
            var d = new TuneDef
            {
                Key = key, Group = group, Label = label, Kind = kind, Default = def, HardMin = hardMin, HardMax = hardMax,
                UiMin = double.IsNaN(uiMin) ? hardMin : uiMin, UiMax = double.IsNaN(uiMax) ? hardMax : uiMax,
                Step = double.IsNaN(step) ? (kind == TuneKind.Float ? 0.01 : 1) : step, Tooltip = tooltip,
            };
            if (byKey.TryGetValue(key, out var old)) All.Remove(old);
            byKey[key] = d; All.Add(d);
        }
        static void F(string g, string k, string l, double def, double lo, double hi, double uiLo = double.NaN, double uiHi = double.NaN, double step = double.NaN, string tip = null) => Add(g, k, l, TuneKind.Float, def, lo, hi, uiLo, uiHi, step, tip);
        static void I(string g, string k, string l, double def, double lo, double hi, double uiLo = double.NaN, double uiHi = double.NaN, string tip = null) => Add(g, k, l, TuneKind.Int, def, lo, hi, uiLo, uiHi, 1, tip);
        static void B(string g, string k, string l, bool def, string tip = null) => Add(g, k, l, TuneKind.Bool, def ? 1 : 0, 0, 1, 0, 1, 1, tip);

        public const string Islands = "Islands", Terrain = "Terrain", Roads = "Roads", Rails = "Rails", Rivers = "Rivers", Monuments = "Monuments", Underground = "Underground", Power = "Power Lines";

        static TuneRegistry()
        {
            const double Big = 1e9;
            // ---- multi island
            B(Islands, "island.multi", "Multi Island (each island is its own map centre)", false,
                "Find every island (connected land above the sea level below) and run the centre-based steps once per island: ring road, ring rail, rivers, monument placement and tiers. Works on generated and on existing maps (Procedural Manager).");
            I(Islands, "island.max", "Max islands", 4, 1, 256, 1, 32, "The biggest islands are used first.");
            F(Islands, "island.minarea", "Min island land area (km²)", 0.25, 0, Big, 0, 50, 0.01, "Land masses smaller than this are ignored (they still count as land for everything else).");
            F(Islands, "island.sealevel", "Island sea level (m)", 0, -500, 500, -50, 50, 0.5, "Terrain above this height is island land.");
            F(Islands, "island.ringradius", "Ring start radius (fraction of island extent)", 0.65, 0.02, 1, 0.1, 1, 0.01, "Ring road / rail nodes start this far out from the island centre (along rays to its coast) and walk inwards until the ground is usable.");
            I(Islands, "island.ringnodes", "Ring nodes per island (0 = 8)", 0, 0, 64, 0, 16, "Number of ring waypoints around each island (the game uses 4, or 8 on maps ≥ 5000).");
            I(Islands, "island.rails", "Rails on the N largest islands", 2, 1, 4, 1, 4, "Ring rail (and the rail lines to monuments) only on this many of the biggest islands; smaller islands get no rails.");
            I(Islands, "island.roads", "Ring road on the N largest islands", 2, 1, 4, 1, 4, "Ring road only on this many of the biggest islands; smaller islands still get roads to their monuments where they fit.");
            B(Islands, "island.tiers", "Monument tiers per island", true, "Re-spread the tier 0/1/2 topology inside each island (direction taken from the generated tier map), so every island gets every tier. Applied when the Topology Map step runs.");
            B(Islands, "mon.nodouble", "Don't double up monuments", false,
                "Each monument prefab is placed at most once on the whole map (counting monuments already on the map). With Multi Island the monuments of a step are dealt out across the islands (by land area) instead of every island getting a full set.");
            B(Islands, "mon.nodouble.variants", "Count lettered layouts as one monument (desert_military_base_a and _b)", false, "Also treat prefabs that only differ by a trailing _a/_b/_c… letter as the same monument.");

            // ---- terrain / world
            F(Terrain, "terrain.biomeangle", "Biome axis angle (° , -1 = from seed)", -1, -1, 360, -1, 360, 1, "Direction of the cold → arid biome gradient. -1 keeps the game's seed-derived angle.");
            F(Terrain, "terrain.lootangle", "Loot / tier axis angle (° , -1 = from seed)", -1, -1, 360, -1, 360, 1, "Direction of the tier 0 → tier 2 monument gradient.");
            B(Terrain, "gen.ignoreminsize", "Ignore monuments' minimum map size", false, "Steps and monuments that need a bigger map (ring road 4000, ring rail 4250, mountains 5000, …) run on any size.");

            // ---- roads
            F(Roads, "road.cost.maxslope", "Road max slope (°)", 20, 0, 90, 0, 90, 1, "Steeper cells are impassable.");
            I(Roads, "road.cost.blocked", "Road path cost through roads, rails and blocked ground", 5000, 1, 1e7, 1, 99999);
            F(Roads, "road.cost.slopeweight", "Road slope cost weight", 10, 0, 1e6, 0, 100, 0.5, "cost = 1 + slope² × weight + random");
            I(Roads, "road.cost.randmin", "Road random cost min", 100, 0, 1e6, 0, 1000);
            I(Roads, "road.cost.randmax", "Road random cost max", 200, 1, 1e6, 1, 1000);
            F(Roads, "road.ring.width", "Ring road width", 12, 0, 500, 0, 50, 0.5);
            F(Roads, "road.ring.innerpadding", "Ring road inner padding", 1, -100, 500, 0, 10, 0.1);
            F(Roads, "road.ring.outerpadding", "Ring road outer padding", 1, -100, 500, 0, 10, 0.1);
            F(Roads, "road.ring.innerfade", "Ring road inner fade", 1, 0, 500, 0, 20, 0.1);
            F(Roads, "road.ring.outerfade", "Ring road outer fade", 8, 0, 500, 0, 64, 0.5);
            F(Roads, "road.ring.terrainoffset", "Ring road terrain offset", -0.125, -100, 100, -5, 5, 0.025);
            F(Roads, "road.ring.inset", "Ring road inset (fraction of map size)", 0.25, 0.01, 0.49, 0.05, 0.45, 0.01, "Single-centre mode: the ring's corner nodes start this far in from the map edges (game 0.25).");
            I(Roads, "road.ring.nodes", "Ring road nodes (0 = game: 4, 8 on ≥ 5000)", 0, 0, 64, 0, 16);
            I(Roads, "road.ring.smoothxz", "Ring road smoothing passes (horizontal)", 4, 0, 10000, 0, 64);
            I(Roads, "road.ring.smoothy", "Ring road smoothing passes (height)", 16, 0, 10000, 0, 128);
            F(Roads, "road.ring.placement", "Ring road no-build margin", 24, 0, 1000, 0, 100, 1);
            I(Roads, "road.ring.maxdepth", "Ring road search limit", 250000, 1000, 50_000_000, 10000, 5_000_000, "Max A* nodes per ring segment.");
            F(Roads, "road.main.width", "Side road width", 10, 0, 500, 0, 50, 0.5, "Roads between monuments.");
            F(Roads, "road.main.outerfade", "Side road outer fade", 8, 0, 500, 0, 64, 0.5);
            F(Roads, "road.main.terrainoffset", "Side road terrain offset", -0.125, -100, 100, -5, 5, 0.025);
            F(Roads, "road.curve.minradius", "Road smallest bend radius (m)", 12, 0, 200, 0, 50, 1, "The ring road's folds (out to a point of land and back along itself) are cut across the neck and bends tighter than this widened, before the ground is shaped. 0 = keep the ring road as the game finds it.");
            F(Roads, "road.trail.width", "Trail width", 4, 0, 500, 0, 50, 0.5);
            F(Roads, "road.trail.outerfade", "Trail outer fade", 8, 0, 500, 0, 64, 0.5);
            I(Roads, "road.layout.smoothxz", "Side road / trail smoothing (horizontal)", 4, 0, 10000, 0, 64);
            I(Roads, "road.layout.smoothy", "Side road / trail smoothing (height)", 16, 0, 10000, 0, 128);
            F(Roads, "road.layout.placement", "Side road / trail no-build margin", 20, 0, 1000, 0, 100, 1);
            I(Roads, "road.layout.maxdepth", "Side road path search limit", 100000, 1000, 50_000_000, 10000, 5_000_000);
            B(Roads, "road.layout.join", "Road ends join the road they meet", true, "A side road or trail that starts or ends on another road ends exactly on its centre line (the game leaves the end up to ~12 m beside it).");
            I(Roads, "road.cost.river", "Road path cost through river water", 20000, 1, 1e7, 1, 999999, "Cost of a cell with river water within 8 m: roads cross rivers instead of running along them (game: same as road.cost.blocked).");

            // ---- rails
            F(Rails, "rail.cost.maxslope", "Rail max slope (°)", 30, 0, 90, 0, 90, 1);
            F(Rails, "rail.cost.steepslope", "Rail steep slope (°)", 20, 0, 90, 0, 90, 1);
            I(Rails, "rail.cost.steep", "Rail path cost on steep slopes, roads and blocked ground", 5000, 1, 1e7, 1, 99999);
            F(Rails, "rail.cost.medslope", "Rail medium slope (°)", 10, 0, 90, 0, 90, 1);
            I(Rails, "rail.cost.med", "Rail path cost on medium slopes", 1500, 1, 1e7, 1, 99999);
            I(Rails, "rail.cost.base", "Rail path base cost", 1000, 1, 1e7, 1, 99999);
            I(Rails, "rail.cost.river", "Rail path cost through river water", 20000, 1, 1e7, 1, 999999, "Cost of a cell with river water within 8 m: rails cross rivers instead of running along them (game: same as rail.cost.steep).");
            F(Rails, "rail.ring.width", "Ring rail width", 4, 0, 500, 0, 20, 0.5);
            F(Rails, "rail.ring.innerfade", "Ring rail inner fade", 1, 0, 500, 0, 20, 0.1);
            F(Rails, "rail.ring.outerfade", "Ring rail outer fade", 32, 0, 500, 0, 128, 0.5);
            F(Rails, "rail.ring.terrainoffset", "Ring rail terrain offset", -0.125, -100, 100, -5, 5, 0.025);
            F(Rails, "rail.ring.inset", "Ring rail inset (fraction of map size)", 0.25, 0.01, 0.49, 0.05, 0.45, 0.01);
            I(Rails, "rail.ring.nodes", "Ring rail nodes (0 = game: 4, 8 on ≥ 5000)", 0, 0, 64, 0, 16);
            I(Rails, "rail.ring.smoothxz", "Ring rail smoothing passes (horizontal)", 32, 0, 10000, 0, 256);
            I(Rails, "rail.ring.smoothy", "Ring rail smoothing passes (height)", 64, 0, 10000, 0, 512);
            F(Rails, "rail.ring.placement", "Ring rail no-build margin", 20, 0, 1000, 0, 100, 1);
            I(Rails, "rail.ring.maxdepth", "Ring rail search limit", 250000, 1000, 50_000_000, 10000, 5_000_000);
            B(Rails, "rail.grade.on", "Limit the rail grade (cuttings and embankments)", false, "Off (the game's way): rails follow the land and the map keeps its shape; on steep terrain they can climb 30 % and more, where trains may stall. On: no rail climbs steeper than the grade below: the Rail Terrain step cuts the hills and fills the valleys under the track, so the land along the rails is reshaped.");
            F(Rails, "rail.maxgrade", "Rail steepest grade (%)", 8, 0, 100, 1, 60, 0.5, "With the rail grade limit on: no rail climbs steeper than this (a rail whose two fixed ends are further apart in height than this allows gets the grade it needs).");
            F(Rails, "rail.lift", "Rail lift above the baked ground (m)", 0.1, 0, 2, 0, 0.5, 0.01, "After the rail meshes are baked into the height map (the ground comes up to the sleeper tops and rail heads), the rail nodes are raised by this much so the sleepers and rails show above the ground in the game. Rail ends at monument tracks stay where they are (blended over 8 nodes); junctions move with both rails. 0 = the game's heights.");
            F(Rails, "rail.curve.minradius", "Rail smallest bend radius (m)", 25, 0, 1000, 0, 100, 1, "Bends tighter than this are widened before the ground is shaped (hairpins where the ring rail runs out onto a point and back become a wide U, kinks are eased). Trains with wagons jam below about 15 m. 0 = keep the rails as they are found.");

            // ---- rivers
            I(Rivers, "river.max", "Max rivers (-1 = game: 2, 3 on > 4000)", -1, -1, 100000, -1, 50, "Per island in Multi Island mode.");
            F(Rivers, "river.width", "River width", 8, 0, 1000, 1, 50, 0.5);
            F(Rivers, "river.depth", "River depth (terrain offset)", 1.5, -100, 500, 0, 10, 0.1);
            F(Rivers, "river.innerfade", "River inner fade", 16, 0, 1000, 0, 64, 0.5);
            F(Rivers, "river.outerfade", "River outer fade", 64, 0, 1000, 0, 256, 1);
            F(Rivers, "river.minsource", "Min source height (m)", 15, -500, 1000, 0, 200, 1);
            F(Rivers, "river.spacing", "Min distance between rivers (m)", 520, 0, 100000, 0, 2000, 10);
            I(Rivers, "river.minpoints", "Min river length (points, 4 m apart)", 62, 2, 1_000_000, 2, 500);
            I(Rivers, "river.maxsteps", "River tracing step limit", 5000, 1, 1_000_000, 100, 20000);
            F(Rivers, "river.maxclimb", "Max uphill before a river stops (m)", 32, 0, 1000, 0, 100, 1);
            F(Rivers, "river.scanstep", "Source scan step (m)", 5, 1, 1000, 1, 50, 1, "Smaller = more candidate sources, slower.");
            F(Rivers, "river.centermargin", "No sources within this distance of the centre (m)", 250, 0, 100000, 0, 2000, 10);
            F(Rivers, "river.edgemargin", "No sources within this distance of the map edge (m)", 750, -10000, 100000, 0, 2000, 10, "Single-centre mode only; islands use their own extent.");

            // ---- monuments
            F(Monuments, "mon.distmult", "Monument spacing multiplier", 1, 0, 1000, 0, 10, 0.05, "Multiplies every monument step's MinDistanceSameType / MinDistanceDifferentType.");
            F(Monuments, "mon.countmult", "Monument count multiplier", 1, 0, 1000, 0, 10, 0.05, "Multiplies every monument step's TargetCount (steps with 0 = no limit stay unlimited).");
            I(Monuments, "mon.attempts", "Placement attempts per monument", 10000, 1, 10_000_000, 100, 200000);
            I(Monuments, "mon.retryattempts", "Placement attempts on the relaxed retry pass", 40000, 1, 10_000_000, 100, 400000);
            I(Monuments, "mon.candidates", "Valid spots compared per monument", 8, 1, 100000, 1, 64, "The best scoring of this many valid positions wins.");
            F(Monuments, "mon.distancefloor", "Relaxed spacing floor (m)", 50, 0, 100000, 0, 500, 5);

            // ---- underground
            F(Underground, "rail.tunnel.step", "Tunnel depth step (m)", 3, 0.5, 500, 0.5, 60, 0.5, "The train tunnel grid is lowered in steps of this size until every cell fits.");
            I(Underground, "rail.tunnel.density", "Tunnel density (extra loops)", 0, 0, 20, 0, 10, "0 = the game's layout. Each step adds loops between parts of the train tunnel network that are close on the map but far apart along the tunnels, and more tunnel exits up to the rails on the surface (2 + density/2, closer together). 3 adds about one loop per three tunnel entrances.");
            B(Underground, "rail.tunnel.islands", "Tunnel entrances on every island, tunnels under the sea", false, "Tunnel entrances may be placed on every island (the game puts them only on the biggest land mass) and the tunnels join islands under the sea where the sea is shallow and narrow enough (the two limits below). Sea that is too deep or too wide is never crossed: islands beyond it get their own tunnel network.");
            F(Underground, "rail.tunnel.seadepth", "Deepest sea floor a tunnel may pass under (m)", 30, 1, 500, 5, 120, 1, "All train tunnels share one depth: the game lowers the whole network until every tunnel cell is inside the ground, so one tunnel under deep water pulls every tunnel down (and the climbs to the entrances get longer).");
            F(Underground, "rail.tunnel.sealength", "Longest stretch of tunnel under the sea (m)", 1300, 216, 20000, 216, 5000, 1, "Measured in 216 m tunnel cells: sea further than half of this from land is never crossed.");
            B(Underground, "rail.tunnel.upwards", "Tunnel exits up to the surface rails", true, "Up to two straight tunnel cells (more with a higher density) become ramps up to the rails on the surface, as in the game. The Rail Layout step joins them to the rail network.");
            I(Underground, "lab.iterations", "Underwater lab: layout attempts", 25, 1, 100000, 1, 999);
            I(Underground, "lab.minsegments", "Underwater lab: segments needed for small branches", 5, 0, 100000, 0, 100);
            I(Underground, "lab.largesegments", "Underwater lab: segments needed for large branches", 25, 0, 100000, 0, 200);
            I(Underground, "lab.startbudget", "Underwater lab: start segment budget", 3, 1, 100000, 1, 100);
            I(Underground, "lab.startfloors", "Underwater lab: start floors", 2, 1, 1000, 1, 20);
            I(Underground, "lab.midbudget", "Underwater lab: mid segment budget", 4, 1, 100000, 1, 100);
            I(Underground, "lab.endbudget", "Underwater lab: end segment budget", 5, 1, 100000, 1, 100);

            // ---- power lines
            I(Power, "power.cost.blocked", "Power line path cost near roads and monuments", 2500, 1, 1e7, 1, 99999);
            I(Power, "power.cost.road", "Power line path cost on beaches and fields", 1000, 1, 1e7, 1, 99999);
            F(Power, "power.cost.slopeweight", "Power line slope cost weight", 10, 0, 1e6, 0, 100, 0.5);
            RegisterGenny();
            RegisterProc();   // Tuning26.cs
        }
    }

    /// <summary>Per-step parameter overrides: pipeline index → dotted parameter path ("Filter.BiomeType", "Path[0].Distance") → value.</summary>
    public static class StepParams
    {
        /// <summary>Scalar leaves of a step's parameters (nested dictionaries and lists flattened; curves and object references skipped).</summary>
        public static List<(string path, object value)> Flatten(IReadOnlyDictionary<string, object> p)
        {
            var res = new List<(string, object)>();
            void Walk(string prefix, object v)
            {
                switch (v)
                {
                    case Dictionary<string, object> d:
                        if (d.ContainsKey("m_Curve") || d.ContainsKey("m_PathID") || d.ContainsKey("m_FileID") || d.ContainsKey("guid")) return;
                        foreach (var kv in d) Walk(prefix.Length == 0 ? kv.Key : prefix + "." + kv.Key, kv.Value);
                        break;
                    case List<object> l:
                        for (int i = 0; i < l.Count; i++) Walk(prefix + "[" + i + "]", l[i]);
                        break;
                    case long or double or bool or string:
                        if (prefix is "Description" or "Mode" or "Disabled" or "HideInMapCreator" or "MapCreatorCategory") return;
                        res.Add((prefix, v));
                        break;
                }
            }
            if (p != null) foreach (var kv in p) Walk(kv.Key, kv.Value);
            return res;
        }

        /// <summary>Deep copy of <paramref name="p"/> with the overrides applied (unknown paths ignored, values converted to the original's type).</summary>
        public static Dictionary<string, object> Apply(Dictionary<string, object> p, IReadOnlyDictionary<string, string> overrides)
        {
            if (overrides == null || overrides.Count == 0) return p;
            var copy = (Dictionary<string, object>)Clone(p);
            foreach (var kv in overrides)
            {
                try { Set(copy, kv.Key, kv.Value); }
                catch (Exception ex) { UnityEngine.Debug.LogWarning($"[worldgen] step parameter {kv.Key}={kv.Value}: {ex.Message}"); }
            }
            return copy;
        }

        static object Clone(object v) => v switch
        {
            Dictionary<string, object> d => d.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.Ordinal),
            List<object> l => l.Select(Clone).ToList(),
            _ => v,
        };

        static void Set(object root, string path, string value)
        {
            // tokens: name, [index]
            var parts = new List<object>();
            foreach (string seg in path.Split('.'))
            {
                int b = seg.IndexOf('[');
                parts.Add(b < 0 ? seg : seg.Substring(0, b));
                while (b >= 0)
                {
                    int e = seg.IndexOf(']', b);
                    parts.Add(int.Parse(seg.Substring(b + 1, e - b - 1), System.Globalization.CultureInfo.InvariantCulture));
                    b = seg.IndexOf('[', e);
                }
            }
            object cur = root;
            for (int i = 0; i < parts.Count - 1; i++)
                cur = parts[i] is int ix ? ((List<object>)cur)[ix] : ((Dictionary<string, object>)cur)[(string)parts[i]];
            object last = parts[^1];
            object old = last is int li ? ((List<object>)cur)[li] : ((Dictionary<string, object>)cur).TryGetValue((string)last, out var o) ? o : null;
            if (old == null) return;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            object nv = old switch
            {
                long => (object)(long)Math.Round(double.Parse(value, inv)),
                double => double.Parse(value, inv),
                bool => value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase),
                _ => value,
            };
            if (last is int lj) ((List<object>)cur)[lj] = nv; else ((Dictionary<string, object>)cur)[(string)last] = nv;
        }
    }
}

/// <summary>Reads a tunable of the running generation (WorldGenConfig.Tuning, else the game's default), clamped to its safe range.</summary>
public static class Tune
{
    public static float F(string key) => (float)D(key);
    public static int I(string key) => (int)Math.Round(D(key));
    public static bool B(string key) => D(key) >= 0.5;
    public static double D(string key)
    {
        var def = TuneRegistry.Get(key) ?? throw new ArgumentException("unknown tunable " + key);
        var t = WorldGenContext.Config?.Tuning;
        double v = t != null && t.TryGetValue(key, out double x) && !double.IsNaN(x) && !double.IsInfinity(x) ? x : def.Default;
        return Math.Clamp(v, def.HardMin, def.HardMax);
    }
    /// <summary>A step's / monument's minimum world size, or 0 with "Ignore minimum world sizes".</summary>
    public static int MinSize(int minWorldSize) => B("gen.ignoreminsize") ? 0 : minWorldSize;
}
