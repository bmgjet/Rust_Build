using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RustBuild.MapIO;
using UnityEngine;

namespace RustWorldGen
{
    // MapGenny (server/mapgenny.cs) switches that are not plain constants: terrain mods before the terrain mesh step,
    // monument / mountain height texture overrides, extra underwater labs, and the save-time mods (topology removal,
    // arctic below a height, volcano decor, oil rigs in the grid, advert text). Registered here; read with Tune.*.
    public static partial class TuneRegistry
    {
        public const string Mountains = "Mountains";

        static void RegisterGenny()
        {
            const double Big = 1e9;
            // ---- terrain (applied right before the Terrain Mesh step, like MapGenny's GenerateTerrainMesh prefix)
            B(Terrain, "terrain.shallow", "Flatten bays and shores", false, "Ocean between the shore depth and sea level, and narrow bays, become flat water at sea level (not within 200 m of harbours). Applied before the Terrain Mesh step.");
            B(Terrain, "terrain.covergc", "Raise the ground at the map centre", false, "Terrain within the radius below is lifted to the height below (defaults 15 m and 9.68 m). Applied before the Terrain Mesh step.");
            F(Terrain, "terrain.covergc.radius", "Raised map centre radius (m)", 15, 0, 100000, 0, 500, 1);
            F(Terrain, "terrain.covergc.height", "Raised map centre minimum height (m)", 9.68, -500, 500, -50, 100, 0.1);
            B(Terrain, "terrain.allsand", "Paint the ocean floor with sand", false, "Splat of every ocean texel (not rivers) becomes sand. Applied before the Terrain Mesh step.");
            B(Terrain, "terrain.warmocean", "Temperate biome under the ocean", false, "Biome of every ocean texel (not rivers) becomes temperate. Applied before the Terrain Mesh step.");
            F(Terrain, "terrain.edgefade", "Fade the map edge into the sea bed (m, 0 = off)", 200, 0, 100000, 0, 1000, 10, "Terrain within this distance of the map edge blends smoothly (smootherstep, rounded corners) down to the edge sea bed, so all four edges end at the same depth without a hard drop. Applied to generated maps right after the height map (also a custom heightmap image), before biomes, monuments and decor, and again before the maps are saved for anything later steps changed near the edge.");
            I(Terrain, "terrain.edge", "Map edge fade width in height-map texels (0 = use the metres above)", 0, 0, 4096, 0, 512, "When above 0 this replaces the width in metres (a count of height-map texels). Also applies when the Procedural Manager runs the Biome or Terrain Mesh step on an existing map.");
            F(Terrain, "terrain.edgefloor", "Map edge sea bed height (m)", -35, -500, 500, -200, 0, 0.5, "The edge ends at this height, or at the map's own deepest corner when that is lower (the generated ocean floor is about −50 m).");
            B(Terrain, "terrain.arcticmin", "No arctic / snow below a height", false, "After generation, arctic biome below the height becomes tundra and snow splat becomes grass.");
            F(Terrain, "terrain.arcticheight", "Lowest arctic / snow height (m)", 120, -500, 1000, 0, 500, 1);
            F(Terrain, "terrain.biomeblend", "Soften biome borders (blend width, m; 0 = the game's hard edges)", 32, 0, 200, 0, 100, 1, "The ground layers switch within a few metres where one biome meets another (sand to grass, grass to snow). Right after the Splat Map step they are cross-faded over this width inside the biome border only; the middle of each biome, cliff rock, the biome map and everything painted later (monuments, rivers, roads) are unchanged.");
            B(Terrain, "terrain.flatlakes", "Flat lake and oasis floors", false, "The height stamps of ue_lake_a/b/c and ue_oasis_a/b/c get a flat floor.");

            // ---- mountains / volcano (heightmap at the Mountains step, decor after generation)
            B(Mountains, "mountain.volcano", "Turn mountains into volcanoes", false, "mountain_1…5 get a raised cone with a crater (height stamp), lava and smoke in the crater.");
            B(Mountains, "mountain.nodamage", "Volcano lava does no damage", false);
            B(Mountains, "mountain.nosmoke", "Volcanoes without smoke", false);
            B(Mountains, "mountain.splat", "Gravel around volcano craters", false, "Splat within 35 m of the crater becomes gravel.");
            B(Mountains, "mountain.fog", "Fog on mountain tops", false, "A fog volume at the top of every mountain_1…5 (volcano or not).");
            B(Mountains, "mountain.snow", "Snow on mountain tops", false, "Falling-snow effects in a 288 m grid around every mountain_1…5 top (12 m spacing).");

            // ---- monuments / underground / paths
            B(Monuments, "mon.oilriggrid", "Keep oil rigs inside the grid", false, "After generation, oil rigs move to a free deep-ocean spot inside the map (underwater lab rules below), else are clamped to ± the limit.");
            F(Monuments, "mon.oilriglimit", "Oil rig distance limit from the map centre (m)", 3800, 0, Big, 0, 4000, 10);
            I(Underground, "lab.extra", "Extra underwater labs", 0, 0, 1000, 0, 20, "Placed before the lab layout step at random deep-ocean spots (300 m apart, away from land and other prefabs).");
            F(Underground, "lab.edgebuffer", "Underwater lab distance from the map edge (m)", 400, -Big, Big, 0, 2000, 10, "Also used to find oil rig spots.");
            F(Underground, "lab.mindepth", "Underwater lab minimum water depth (m)", 20, 0, 1000, 0, 200, 1);
            F(Underground, "lab.landdistance", "Underwater lab minimum distance from land (m)", 350, 0, 100000, 0, 2000, 10, "Checked in 8 directions round each spot.");
            B(Roads, "road.notopology", "Remove road topology after generation", false);
            B(Rails, "rail.notopology", "Remove rail topology after generation", false);
        }
    }

    public static class GennyMods
    {
        static bool terrainDone, labsDone, mapsDirty, edgeDone, generation, blendPending;
        static readonly List<Vector3> labPos = new();
        public static string LastLog = "";

        /// <summary>generation = a whole new map (WorldGenerator); false = steps on an existing map (Procedural Manager).</summary>
        // rocks51: the heights right before the first rock / cliff step of a run (library layout): the editor's last pass
        // grounds rocks a later step (offshore monuments, lighthouses, terrain mods, the editor's generators) left hanging
        public static short[] RockRefHeights; public static int RockRefRes; public static long RockRefSerial;
        static bool rockRefDone;
        public static bool TraceHeights; public static readonly List<string> HeightLog = new();   // verifier: texels changed since the rock ref, per step
        public static void RockTrace(string at)
        {
            var hm = TerrainMeta.HeightMap; var r = RockRefHeights;
            if (hm == null || !hm.src.IsCreated || r == null || r.Length != hm.src.Array.Length) return;
            var h = hm.src.Array; int n = 0; for (int i = 0; i < h.Length; i++) if (Math.Abs(h[i] - r[i]) >= 2) n++;
            HeightLog.Add($"{at}: {n}");
        }
        static void RockRef()
        {
            rockRefDone = true;
            var hm = TerrainMeta.HeightMap;
            if (hm == null || !hm.src.IsCreated) return;
            RockRefHeights = (short[])hm.src.Array.Clone(); RockRefRes = hm.res; RockRefSerial++; HeightLog.Clear();
        }
        public static void Reset(bool generation = false) { rockRefDone = false; terrainDone = labsDone = edgeDone = blendPending = false; GennyMods.generation = generation; edgeBase = null; labPos.Clear(); LastLog = ""; RailBed.NewRun(); }
        static void Log(string s) { LastLog += (LastLog.Length > 0 ? "; " : "") + s; Debug.Log("[mapgenny] " + s); }

        public static void BeforeStep(string type)
        {
            PathGuard.Clear();   // gen63: never left on after a failed step
            RailBed.Step(type);   // track52: the rail bed after the step that just ran
            HeightProbe.Step(type);   // big53 verifier
            if (!rockRefDone && (type.StartsWith("PlaceCliffs") || type.StartsWith("PlaceDecor"))) RockRef();   // rocks51
            else if (rockRefDone && TraceHeights) RockTrace("before " + type);
            if (type == "ProcessProceduralObjects") RiverBank.Apply();   // banks cut below a river's water by later steps (RiverBank.cs)
            if (blendPending) BlendBiomes();   // first step after the Splat Map step
            if (type == "GenerateBiome" && !edgeDone) EdgeCut();   // the height map is final (native or custom, incl. steps inserted after Height Map)
            if (type == "GenerateSplat") blendPending = true;
            if (type == "GenerateTerrainMesh" && !terrainDone) TerrainMods();
            else if (type == "GenerateDungeonBase" && !labsDone) ExtraLabs();
            else if (type == "GenerateTextures") { EdgeReblend(); RailLift.Apply(); RoadSurface.Apply(); }   // the maps are serialized by this step
        }

        /// <summary>End of a run. fullRun = a whole generation (maps were already serialized by GenerateTextures, so they are written again).</summary>
        public static void Finish(int baseIndex, bool fullRun)
        {
            RailBed.Step(null);   // track52
            if (rockRefDone && TraceHeights) RockTrace("before the end mods");
            mapsDirty = false;
            if (fullRun && !terrainDone) { TerrainMods(); mapsDirty = true; }
            if (blendPending) { BlendBiomes(); mapsDirty = true; }
            if (edgeBase != null && EdgeReblend() > 0) mapsDirty = true;
            edgeBase = null;
            if (Tune.B("road.notopology") || Tune.B("rail.notopology")) { RemoveTopology(Tune.B("road.notopology"), Tune.B("rail.notopology")); mapsDirty = true; }
            if (Tune.B("terrain.arcticmin")) { ArcticBelow(Tune.F("terrain.arcticheight")); mapsDirty = true; }
            PrefabMods(baseIndex);
            if (fullRun && mapsDirty) Persist();
            if (rockRefDone && TraceHeights) RockTrace("after the end mods");
        }

        static void BlendBiomes() { blendPending = false; float w = Tune.F("terrain.biomeblend"); if (w > 0f) Log($"biome borders softened ({w:0} m): {BiomeBlend.Apply(w)} splat texels"); }

        // ---------------------------------------------------------------- custom height map (MapGenny ConvertPNG2HeightMap)
        public static void AfterHeight()
        {
            var f = WorldGenContext.Config?.CustomHeight;
            if (f == null) return;
            var hm = TerrainMeta.HeightMap;
            short[] h = f(hm.res);
            if (h == null || h.Length != hm.res * hm.res) { Log("custom height map: wrong size, ignored"); return; }
            Array.Copy(h, hm.dst.Array, h.Length);
            if (!ReferenceEquals(hm.src.Array, hm.dst.Array)) Array.Copy(h, hm.src.Array, h.Length);
            Log($"custom height map {hm.res}²");
        }

        // ---------------------------------------------------------------- terrain mods
        static void TerrainMods()
        {
            terrainDone = true;
            var hm = TerrainMeta.HeightMap;
            if (hm == null) return;
            short[] h = hm.src.Array;
            int res = hm.res;
            if (Tune.B("terrain.shallow")) { int n = FlattenBaysShores(h, res); Log($"shallow bays: {n} texels"); }
            if (Tune.B("terrain.covergc")) { int n = FlattenZeroArea(h, res, BitUtility.Float2Short((Tune.F("terrain.covergc.height") + 500f) / 1000f), Tune.F("terrain.covergc.radius")); Log($"cover centre: {n} texels"); }
            if (Tune.B("terrain.allsand")) Log($"ocean sand: {OceanSplatBiome(true)} texels");
            if (Tune.B("terrain.warmocean")) Log($"warm ocean: {OceanSplatBiome(false)} texels");
            if (!edgeDone) EdgeCut(h, res);   // runs without a Biome step (Procedural Manager)
            if (!ReferenceEquals(hm.dst.Array, h)) Array.Copy(h, hm.dst.Array, h.Length);
        }

        // MapGenny cuts the edge right before the terrain mesh, after monuments, cliffs and rocks were placed on land the cut
        // then sinks (rocks left standing in the sea near the edge). Here it runs once the height map is final, so biomes,
        // topology, splat and every placement see the cut terrain.
        static void EdgeCut()
        {
            var hm = TerrainMeta.HeightMap;
            if (hm == null) return;
            EdgeCut(hm.src.Array, hm.res);
            if (!ReferenceEquals(hm.dst.Array, hm.src.Array)) Array.Copy(hm.src.Array, hm.dst.Array, hm.src.Array.Length);
        }

        // heights right after the edge cut: later steps (erosion, rivers, monument / decor terrain modifiers) that change
        // the edge band are blended again (base + change × fade) before the maps are saved, which equals cutting the final
        // heights once — the outermost cells stay at the edge sea bed
        static short[] edgeBase;
        static int edgePx;

        /// <summary>Fade width in height-map texels: terrain.edge (texels) when set, else terrain.edgefade (m) on new maps.</summary>
        public static int EdgePixels(int res, float worldSize, bool generation)
        {
            int px = Tune.I("terrain.edge");
            if (px > 0) return Math.Min(px, res / 2);
            float m = Tune.F("terrain.edgefade");
            if (!generation || m <= 0f || worldSize <= 0f) return 0;
            return Math.Clamp((int)Math.Round(m / worldSize * (res - 1)), 1, res / 2);
        }

        /// <summary>The edge sea bed: terrain.edgefloor, or the map's deepest corner when that is lower.</summary>
        public static short EdgeDepth(short[] h, int res)
        {
            short floor = BitUtility.Float2Short((Tune.F("terrain.edgefloor") + 500f) / 1000f);
            return Math.Min(Math.Min(Math.Min(h[0], h[res - 1]), Math.Min(h[(res - 1) * res], h[h.Length - 1])), floor);
        }

        static void EdgeCut(short[] h, int res)
        {
            edgeDone = true;
            int px = EdgePixels(res, TerrainMeta.Size.x, generation);
            if (px <= 0) return;
            short depth = EdgeDepth(h, res);
            CutEdges(h, res, px, depth);
            edgeBase = (short[])h.Clone(); edgePx = px;
            Log($"edge fade {px} texels ({px * TerrainMeta.Size.x / (res - 1):0} m) to {BitUtility.Short2Float(depth) * 1000f - 500f:0.0} m");
        }

        static int EdgeReblend()
        {
            var hm = TerrainMeta.HeightMap;
            if (edgeBase == null || hm == null || hm.src.Array.Length != edgeBase.Length) return 0;
            short[] h = hm.src.Array;
            int n = ReblendEdges(h, edgeBase, hm.res, edgePx);
            if (!ReferenceEquals(hm.dst.Array, h)) Array.Copy(h, hm.dst.Array, h.Length);
            if (n > 0) Log($"edge fade re-applied to {n} texels changed by later steps");
            return n;
        }

        static Vector3 CellWorld(int x, int z, int res) => new Vector3(x / (float)res * TerrainMeta.Size.x + TerrainMeta.Position.x, 0f, z / (float)res * TerrainMeta.Size.z + TerrainMeta.Position.z);

        /// <summary>Fade factor at a cell (0 on the outermost cells, 1 from <paramref name="pixels"/> in; rounded corners, smootherstep), or -1 outside the band.</summary>
        public static float EdgeFade(int x, int y, int res, int pixels)
        {
            int distX = Math.Min(x, res - 1 - x), distY = Math.Min(y, res - 1 - y);
            float d;
            if (distX < pixels && distY < pixels) { float dx = pixels - distX, dy = pixels - distY; d = Math.Max(0f, pixels - (float)Math.Sqrt(dx * dx + dy * dy)); }
            else d = Math.Min(distX, distY);
            if (d >= pixels) return -1f;
            float t = Mathf.Clamp(d / pixels, 0f, 1f);
            return t * t * t * (t * (t * 6f - 15f) + 10f);
        }

        public static void CutEdges(short[] height, int res, int pixels, short depth)
        {
            Parallel.For(0, res, y =>
            {
                bool rowIn = y < pixels || y >= res - pixels;
                for (int x = 0; x < res; x++)
                {
                    if (!rowIn && x >= pixels && x < res - pixels) { x = res - pixels - 1; continue; }
                    float t = EdgeFade(x, y, res, pixels);
                    if (t < 0f) continue;
                    int i = y * res + x;
                    height[i] = (short)Math.Round(depth + (height[i] - depth) * t);
                }
            });
        }

        /// <summary>Blends what changed since the cut (<paramref name="cutBase"/>, updated) back into the fade; returns the number of texels it lowered or raised.</summary>
        public static int ReblendEdges(short[] height, short[] cutBase, int res, int pixels)
        {
            int n = 0;
            Parallel.For(0, res, () => 0, (y, _, cnt) =>
            {
                bool rowIn = y < pixels || y >= res - pixels;
                for (int x = 0; x < res; x++)
                {
                    if (!rowIn && x >= pixels && x < res - pixels) { x = res - pixels - 1; continue; }
                    int i = y * res + x;
                    if (height[i] == cutBase[i]) continue;
                    float t = EdgeFade(x, y, res, pixels);
                    if (t < 0f) continue;
                    short v = (short)Math.Round(cutBase[i] + (height[i] - cutBase[i]) * t);
                    if (v != height[i]) { height[i] = v; cnt++; }
                    cutBase[i] = v;   // a later change blends from here (no double fade)
                }
                return cnt;
            }, c => System.Threading.Interlocked.Add(ref n, c));
            return n;
        }

        static int FlattenZeroArea(short[] h, int res, short setHeight, float radius)
        {
            int n = 0;
            for (int y = 0; y < res; y++)
                for (int x = 0; x < res; x++)
                {
                    var p = CellWorld(x, y, res);
                    if (Mathf.Sqrt(p.x * p.x + p.z * p.z) > radius) continue;
                    int i = y * res + x;
                    if (h[i] < setHeight) { h[i] = setHeight; n++; }
                }
            return n;
        }

        static List<Vector3> Harbors() => World.Serialization.world.prefabs.Where(p => (StringPool.Get(p.id) ?? "").Contains("/harbor/", StringComparison.OrdinalIgnoreCase))
            .Select(p => new Vector3(p.position.x, p.position.y, p.position.z)).ToList();

        static int FlattenBaysShores(short[] h, int res, short waterLevel = 16360, short shoreDepth = 16160, int scanSteps = 128)
        {
            var harbors = Harbors();
            var topo = TerrainMeta.TopologyMap;
            int max = h.Length - 1, n = 0;
            for (int y = 0; y < res; y++)
                for (int x = 0; x < res; x++)
                {
                    int i = y * res + x;
                    short cur = h[i];
                    if (cur >= waterLevel) continue;
                    var wp = CellWorld(x, y, res);
                    if (topo != null)
                    {
                        int t = topo.GetTopology(wp);
                        if ((t & TerrainTopology.OCEAN) == 0 || (t & TerrainTopology.MONUMENT) != 0) continue;
                    }
                    if (harbors.Any(hp => Vector2.Distance(new Vector2(wp.x, wp.z), new Vector2(hp.x, hp.z)) <= 200f)) continue;
                    if (cur > shoreDepth || Detections(h, res, i, scanSteps, 1, max, waterLevel) > 5 || Detections(h, res, i, scanSteps, 2, max, waterLevel) > 5 || Detections(h, res, i, scanSteps, 4, max, waterLevel) > 5)
                    { h[i] = waterLevel; n++; }
                }
            for (int k = 0; k < 20; k++) SmoothMap(h, res, waterLevel + 8, harbors, 200f);
            return n;
        }

        static int Detections(short[] h, int res, int i, int scanSteps, int ratio, int max, short waterLevel)
        {
            waterLevel -= 8;
            int step = Math.Max(1, scanSteps / Math.Max(1, ratio)), rs = res * step;
            int C(int v) => v < 0 ? 0 : v > max ? max : v;
            int up = C(i - rs), down = C(i + rs), left = C(i - step), right = C(i + step);
            int d = 0;
            foreach (int k in new[] { up, down, left, right, C(up - step), C(up + step), C(down - step), C(down + step) }) if (h[k] > waterLevel) d++;
            return d;
        }

        // MapGenny SmoothMap (in place, 8-neighbour average) restricted to the coast band, skipping harbours
        static void SmoothMap(short[] h, int res, int trimDepth, List<Vector3> harbors, float buffer)
        {
            short mn = short.MaxValue; foreach (short v in h) if (v < mn) mn = v;
            short seaFloor = (short)(mn + 5);
            int max = h.Length - 1;
            int Lo(int v) => v < 0 ? 0 : v;
            int Hi(int v) => v > max ? max : v;
            for (int y = 0; y < res; y++)
                for (int x = 0; x < res; x++)
                {
                    int i = y * res + x; short cur = h[i];
                    if (cur < seaFloor || cur >= trimDepth) continue;
                    if (harbors.Count > 0)
                    {
                        var wp = CellWorld(x, y, res);
                        if (harbors.Any(hp => (wp.x - hp.x) * (wp.x - hp.x) + (wp.z - hp.z) * (wp.z - hp.z) <= buffer * buffer)) continue;
                    }
                    int sum = h[Lo(i - 1)] + h[Hi(i + 1)] + h[Lo(i - res)] + h[Hi(i + res)] + h[Lo(i - (res + 1))] + h[Lo(i - (res - 1))] + h[Hi(i + res + 1)] + h[Hi(i + (res - 1))];
                    h[i] = (short)(sum / 8);
                }
        }

        static int OceanSplatBiome(bool splat)
        {
            var topo = TerrainMeta.TopologyMap;
            if (topo == null) return 0;
            int res = splat ? TerrainMeta.SplatMap?.res ?? 0 : TerrainMeta.BiomeMap?.res ?? 0, n = 0;
            for (int z = 0; z < res; z++)
                for (int x = 0; x < res; x++)
                {
                    var wp = new Vector3(TerrainMeta.DenormalizeX((x + 0.5f) / res), 0f, TerrainMeta.DenormalizeZ((z + 0.5f) / res));
                    int t = topo.GetTopology(wp);
                    if ((t & TerrainTopology.OCEAN) == 0 || (t & TerrainTopology.RIVER) != 0) continue;
                    if (splat) TerrainMeta.SplatMap.SetSplat(x, z, TerrainSplat.SAND); else TerrainMeta.BiomeMap.SetBiome(x, z, TerrainBiome.TEMPERATE);
                    n++;
                }
            return n;
        }

        // ---------------------------------------------------------------- height texture overrides
        static readonly Dictionary<string, short> lakeFloors = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ue_lake_a"] = 15035, ["ue_lake_b"] = 14575, ["ue_lake_c"] = 14580, ["ue_oasis_a"] = 5845, ["ue_oasis_b"] = 5845, ["ue_oasis_c"] = 5845,
        };
        static readonly Dictionary<string, Vector2> volcanoCraters = new(StringComparer.OrdinalIgnoreCase)
        {
            ["mountain_1"] = new Vector2(-28, -30), ["mountain_2"] = new Vector2(4, 51), ["mountain_3"] = new Vector2(159, -132), ["mountain_4"] = new Vector2(44, 169), ["mountain_5"] = new Vector2(-380, -115),
        };
        static string Stem(string path) { if (string.IsNullOrEmpty(path)) return ""; int s = path.LastIndexOf('/') + 1, d = path.LastIndexOf('.'); return d > s ? path.Substring(s, d - s) : path.Substring(s); }

        internal static void MonumentHeight(ref TextureData h, string fullName)
        {
            if (h.colors == null || !Tune.B("terrain.flatlakes") || !lakeFloors.TryGetValue(Stem(fullName), out short floor)) return;
            var enc = BitUtility.EncodeShort(floor);
            for (int i = 0; i < h.colors.Length; i++) if (BitUtility.DecodeShort(h.colors[i]) < floor) h.colors[i] = enc;
        }

        internal static void MountainHeight(ref TextureData h, string fullName)
        {
            if (h.colors == null || !Tune.B("mountain.volcano") || !volcanoCraters.TryGetValue(Stem(fullName), out var off)) return;
            Circle(h, BitUtility.Float2Short(0.70f), 90f, 60f, off, raise: true);
            Circle(h, BitUtility.Float2Short(0.46f), 50f, 38f, off, raise: false);
        }

        // MapGenny RaiseVolcanoMountain (raise) / DigCircularHoleSmooth (dig): smoothstep blend to a target level inside a circle
        static void Circle(TextureData h, short level, float radius, float smooth, Vector2 offset, bool raise)
        {
            int w = h.width, ht = h.height;
            float cx = w * 0.5f + offset.x, cy = ht * 0.5f + offset.y, r2 = radius * radius, inner = radius - smooth, in2 = inner * inner;
            var colors = h.colors;
            Parallel.For(0, ht, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    float dx = x - cx, dy = y - cy, d2 = dx * dx + dy * dy;
                    if (d2 >= r2) continue;
                    int i = y * w + x;
                    if (d2 <= in2) { colors[i] = BitUtility.EncodeShort(level); continue; }
                    float t = Mathf.Clamp01((Mathf.Sqrt(d2) - inner) / smooth);
                    float b = t * t * (3f - 2f * t);
                    colors[i] = BitUtility.EncodeShort((short)(level * (1f - b) + BitUtility.DecodeShort(colors[i]) * b));
                }
            });
        }

        // ---------------------------------------------------------------- extra underwater labs / ocean spots
        static void ExtraLabs()
        {
            labsDone = true;
            int n = Tune.I("lab.extra");
            if (n <= 0) return;
            var labs = Prefab.Load("assets/bundled/prefabs/autospawn/monument/underwater_lab", null, null, useProbabilities: false, useWorldConfig: false);
            if (labs == null || labs.Length == 0) { Log("extra labs: no underwater_lab prefabs"); return; }
            var rng = new System.Random((int)(World.Seed + 7919));
            int placed = 0;
            System.Array.Clear(oceanFail);
            for (int i = 0; i < n; i++)
            {
                Vector3 pos = UniqueOceanPosition(rng);
                if (pos == Vector3.zero) continue;
                labPos.Add(pos);
                World.AddPrefab("Monument", labs[rng.Next(labs.Length)], pos, Quaternion.identity, Vector3.one);
                placed++;
            }
            Log($"extra labs: {placed}/{n}" + (placed < n ? $" (rejected spots: {oceanFail[0]} land / too shallow / outside the edge buffer, {oceanFail[1]} near land, {oceanFail[2]} near prefabs)" : ""));
        }

        static Vector3 UniqueOceanPosition(System.Random rng)
        {
            for (int i = 0; i < 500; i++)
            {
                Vector3 c = RandomOceanPosition(rng);
                if (c == Vector3.zero) continue;
                if (labPos.Any(p => Vector3.Distance(p, c) < 300f)) continue;
                return c;
            }
            return Vector3.zero;
        }

        static readonly int[] oceanFail = new int[3];
        static Vector3 RandomOceanPosition(System.Random rng)
        {
            float half = World.Size * 0.5f, minD = World.Size * 0.1f, edge = half - Tune.F("lab.edgebuffer"), maxD = edge * 1.41421356f, minDepth = Tune.F("lab.mindepth"), landDist = Tune.F("lab.landdistance");
            var hm = TerrainMeta.HeightMap;
            for (int i = 0; i < 2000; i++)
            {
                float a = (float)(rng.NextDouble() * Math.PI * 2), t = (float)rng.NextDouble();
                float d = Mathf.Lerp(minD, maxD, 1f - t * t);
                var p = new Vector3(Mathf.Cos(a) * d, 0f, Mathf.Sin(a) * d);
                if (Mathf.Abs(p.x) > edge || Mathf.Abs(p.z) > edge) { oceanFail[0]++; continue; }   // inside the map, edge buffer from every side (corners reachable)
                float th = hm.GetHeight(p);
                if (th > -minDepth) { oceanFail[0]++; continue; }
                bool nearLand = false;
                for (int k = 0; k < 8 && !nearLand; k++) { float ang = k * 45f * Mathf.Deg2Rad; if (hm.GetHeight(p + new Vector3(Mathf.Cos(ang), 0, Mathf.Sin(ang)) * landDist) > -1f) nearLand = true; }
                if (nearLand) { oceanFail[1]++; continue; }
                bool nearPrefab = false;
                foreach (var pd in World.Serialization.world.prefabs)
                {
                    float dist = Vector2.Distance(new Vector2(pd.position.x, pd.position.z), new Vector2(p.x, p.z));
                    string path = StringPool.Get(pd.id) ?? "";
                    if (dist < (path.Contains("oilrig", StringComparison.OrdinalIgnoreCase) || path.Contains("underwater_lab", StringComparison.OrdinalIgnoreCase) ? 500f : 100f)) { nearPrefab = true; break; }
                }
                if (nearPrefab) { oceanFail[2]++; continue; }
                p.y = th;
                return p;
            }
            return Vector3.zero;
        }

        // ---------------------------------------------------------------- save-time mods
        static void RemoveTopology(bool road, bool rail)
        {
            var topo = TerrainMeta.TopologyMap;
            if (topo == null) return;
            int mask = (road ? TerrainTopology.ROAD : 0) | (rail ? TerrainTopology.RAIL : 0), keep = ~mask, n = 0;
            for (int z = 0; z < topo.res; z++)
                for (int x = 0; x < topo.res; x++)
                    if (topo.GetTopology(x, z, mask)) { topo.SetTopology(x, z, topo.GetTopology(x, z) & keep); n++; }
            Log($"removed {(road ? "road" : "")}{(road && rail ? "+" : "")}{(rail ? "rail" : "")} topology: {n} texels");
        }

        static void ArcticBelow(float height)
        {
            int ns = 0, nb = 0;
            var sp = TerrainMeta.SplatMap; var bi = TerrainMeta.BiomeMap; var hm = TerrainMeta.HeightMap;
            if (sp != null)
                for (int z = 0; z < sp.res; z++)
                    for (int x = 0; x < sp.res; x++)
                    {
                        float nx = (x + 0.5f) / sp.res, nz = (z + 0.5f) / sp.res;
                        if (hm.GetHeight(nx, nz) >= height || sp.GetSplat(x, z, TerrainSplat.SNOW) <= 0f) continue;
                        sp.SetSplat(x, z, TerrainSplat.GRASS); ns++;
                    }
            if (bi != null)
                for (int z = 0; z < bi.res; z++)
                    for (int x = 0; x < bi.res; x++)
                    {
                        float nx = (x + 0.5f) / bi.res, nz = (z + 0.5f) / bi.res;
                        if (hm.GetHeight(nx, nz) >= height || bi.GetBiome(x, z, TerrainBiome.ARCTIC) <= 0f) continue;
                        bi.SetBiome(x, z, TerrainBiome.TUNDRA); nb++;
                    }
            Log($"arctic below {height:0} m: {nb} biome, {ns} snow texels");
        }

        // MapGenny volcanoOffsets (crater top relative to the mountain pivot) and decor prefab ids
        static readonly Dictionary<string, Vector3> volcanoTops = new(StringComparer.OrdinalIgnoreCase)
        {
            ["mountain_1"] = new Vector3(-14, 80, -20), ["mountain_2"] = new Vector3(4, 85, 21), ["mountain_3"] = new Vector3(119, 73, -94), ["mountain_4"] = new Vector3(21, 46, 88), ["mountain_5"] = new Vector3(-278, 145, -86),
        };
        const uint FogId = 469434037, SnowId = 3882157967, LavaId = 2657962325, LavaSafeId = 2299999359, SmokeId = 408078464;

        static void Add(uint id, Vector3 pos, Vector3 euler, Vector3 scale) => World.Serialization.world.prefabs.Add(new PrefabData
        {
            category = "Decor", id = id, position = new VectorData(pos.x, pos.y, pos.z), rotation = new VectorData(euler.x, euler.y, euler.z), scale = new VectorData(scale.x, scale.y, scale.z),
        });

        static void PrefabMods(int baseIndex)
        {
            var list = World.Serialization.world.prefabs;
            int end = list.Count;
            bool volcano = Tune.B("mountain.volcano"), fog = Tune.B("mountain.fog"), snow = Tune.B("mountain.snow"), oil = Tune.B("mon.oilriggrid");
            var text = WorldGenContext.Config?.Text ?? new Dictionary<string, string>();
            string T(string k) => text.TryGetValue(k, out var v) ? v ?? "" : "";
            bool ads = T("ads.compound").Length + T("ads.gate1").Length + T("ads.gate2").Length + T("ads.bandit").Length > 0;
            if (!volcano && !fog && !snow && !oil && !ads) return;
            float half = World.Size * 0.5f;
            int nv = 0, no = 0, na = 0;
            var rng = new System.Random((int)(World.Seed + 104729));
            for (int i = Math.Max(0, baseIndex); i < end; i++)
            {
                var pd = list[i];
                if (pd?.position == null) continue;
                string path = StringPool.Get(pd.id) ?? "", stem = Stem(path);
                var pos = new Vector3(pd.position.x, pd.position.y, pd.position.z);
                var eul = pd.rotation == null ? Vector3.zero : new Vector3(pd.rotation.x, pd.rotation.y, pd.rotation.z);
                var scl = pd.scale == null ? Vector3.one : new Vector3(pd.scale.x, pd.scale.y, pd.scale.z);
                if (path.Contains("/mountain/", StringComparison.OrdinalIgnoreCase) && volcanoTops.TryGetValue(stem, out var top) && (volcano || fog || snow))
                {
                    var rot = Quaternion.Euler(eul);
                    var fp = pos + rot * top;
                    var fe = (rot * Quaternion.Euler(eul)).eulerAngles;   // as MapGenny (rotation applied twice)
                    if (fog) Add(FogId, fp, fe, new Vector3(3f, 1f, 3f));
                    if (snow)
                        for (float gx = -144f; gx <= 144f; gx += 12f)
                            for (float gz = -144f; gz <= 144f; gz += 12f)
                            {
                                var g = fp + new Vector3(gx, 0f, gz);
                                g.y = TerrainMeta.HeightMap.GetHeight(g) + 7f;
                                Add(SnowId, g, fe, new Vector3(50f, 50f, 50f));
                            }
                    if (volcano)
                    {
                        Add(Tune.B("mountain.nodamage") ? LavaSafeId : LavaId, fp, fe, new Vector3(scl.x * 40f, 1f, scl.z * 40f));
                        if (!Tune.B("mountain.nosmoke")) Add(SmokeId, fp, fe, new Vector3(0.8f, 1f, 0.8f));
                        if (Tune.B("mountain.splat") && TerrainMeta.SplatMap != null)
                        {
                            mapsDirty = true;
                            var sp = TerrainMeta.SplatMap;
                            for (int z = 0; z < sp.res; z++)
                                for (int x = 0; x < sp.res; x++)
                                {
                                    var wp = new Vector3(TerrainMeta.DenormalizeX((x + 0.5f) / sp.res), 0f, TerrainMeta.DenormalizeZ((z + 0.5f) / sp.res));
                                    if ((wp.x - fp.x) * (wp.x - fp.x) + (wp.z - fp.z) * (wp.z - fp.z) <= 35f * 35f) sp.SetSplat(x, z, TerrainSplat.GRAVEL);
                                }
                        }
                    }
                    nv++;
                }
                if (oil && (stem == "oilrig_1" || stem == "oilrig_2"))
                {
                    Vector3 op = UniqueOceanPosition(rng);
                    if (op == Vector3.zero)
                    {
                        float lim = Mathf.Min(half, Tune.F("mon.oilriglimit"));
                        pd.position = new VectorData(Mathf.Clamp(pos.x, -lim, lim), pos.y, Mathf.Clamp(pos.z, -lim, lim));
                    }
                    else { labPos.Add(op); pd.position = new VectorData(op.x, 0f, op.z); }
                    no++;
                }
                if (ads && (stem == "compound" || stem == "bandit_town"))
                {
                    var r = Quaternion.Euler(eul);
                    if (stem == "compound")
                    {
                        if (T("ads.compound").Length > 0) { CreateText(T("ads.compound"), pos + r * new Vector3(-3.5f, 7f, -1.7f), r); na++; }
                        if (T("ads.gate1").Length > 0) { CreateText(T("ads.gate1"), pos + r * new Vector3(-20f, 7.2f, 47.8f), r * Quaternion.Euler(0, 180, 0)); na++; }
                        if (T("ads.gate2").Length > 0) { CreateText(T("ads.gate2"), pos + r * new Vector3(-14f, 7.3f, -57f), r); na++; }
                    }
                    else if (T("ads.bandit").Length > 0) { CreateText(T("ads.bandit"), pos + r * new Vector3(39.39f, 10.36f, -23.5f), r * Quaternion.Euler(0, 134.98f, 0)); na++; }
                }
            }
            Log($"prefab mods: {nv} mountain(s), {no} oil rig(s), {na} advert(s), +{list.Count - end} decor prefabs");
        }

        // MapGenny CreateText: letter / digit prefabs (sign letters), <br> and <size=N> tags
        static readonly uint[] letterIds = { 2668510687, 491222911, 3358379765, 3940114902, 3690090286, 1955124163, 1978595701, 3036864937, 1218970215, 3844406919, 3481260182, 1554136027, 2528602136, 3709867063, 2489834613, 775854739, 4105307909, 638347284, 3782502415, 1027880868, 4129468480, 2620585288, 1666935529, 2467298332, 3679731434, 1697319372 };
        static readonly float[] letterSize = { .175f, .175f, .175f, .175f, .175f, .165f, .180f, .195f, .160f, .170f, .180f, .175f, .200f, .175f, .180f, .175f, .185f, .185f, .170f, .170f, .180f, .175f, .195f, .175f, .175f, .170f };
        static readonly uint[] digitIds = { 2740687181, 1865922381, 4292972501, 3389230713, 2256628427, 3370834221, 3339647907, 413403103, 1963342849, 1024265129 };
        static readonly float[] digitSize = { .170f, .160f, .175f, .175f, .175f, .175f, .165f, .165f, .175f, .175f };

        public static int CreateText(string text, Vector3 position, Quaternion rotation)
        {
            Vector3 basePos = position, cur = position;
            float scale = 1f; int n = 0;
            for (int i = 0; i < text.Length;)
            {
                if (text[i] == '<')
                {
                    int e = text.IndexOf('>', i);
                    if (e < 0) break;
                    string tag = text.Substring(i + 1, e - i - 1).Trim().ToLowerInvariant();
                    if (tag == "br") { basePos -= rotation * new Vector3(0f, 0.25f * scale, 0f); cur = basePos; }
                    else if (tag.StartsWith("size") && tag.Contains('=') && float.TryParse(tag.Split('=')[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sz)) scale = sz / 10f;
                    else if (tag == "size" || tag == "/size") scale = 1f;
                    i = e + 1; continue;
                }
                char c = char.ToUpperInvariant(text[i++]);
                uint id = 0; float w = 0.17f;
                if (c >= 'A' && c <= 'Z') { id = letterIds[c - 'A']; w = letterSize[c - 'A']; }
                else if (c >= '0' && c <= '9') { id = digitIds[c - '0']; w = digitSize[c - '0']; }
                if (id != 0) { Add(id, cur, rotation.eulerAngles, Vector3.one * scale); n++; }
                cur -= rotation * new Vector3(w * scale, 0f, 0f);
            }
            return n;
        }

        static void Persist()
        {
            void Put(string name, byte[] data)
            {
                if (data == null) return;
                var m = World.Serialization.GetMap(name);
                if (m != null) m.data = data;
            }
            if (World.Serialization.GetMap("splat") == null) return;   // Terrain Textures step did not run
            Put("height", TerrainMeta.HeightMap?.ToByteArray());
            Put("splat", TerrainMeta.SplatMap?.ToByteArray());
            Put("biome", TerrainMeta.BiomeMap?.ToByteArray());
            Put("topology", TerrainMeta.TopologyMap?.ToByteArray());
        }
    }
}
