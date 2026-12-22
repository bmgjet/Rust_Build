using System;
using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    // proc26: more generator knobs (defaults = the game's behaviour). Terrain shaping after the native height map (land
    // height scale, offset, extra detail noise, smoothing), erosion constants, decor / hill cliff density multipliers,
    // and the "every monument" mode (PlaceMonuments.Every.cs).
    public static partial class TuneRegistry
    {
        public const string Decor = "Decor";

        static void RegisterProc()
        {
            F(Terrain, "terrain.landscale", "Land height scale", 1, 0.1, 5, 0.2, 3, 0.05, "Heights above the sea are multiplied by this after the height map step: below 1 = flatter, lower land; above 1 = higher hills and mountains. The coast line stays where it is.");
            F(Terrain, "terrain.offset", "Raise / lower the whole terrain (m)", 0, -200, 200, -50, 50, 0.5, "Added to every height after the height map step. Positive = more land (the sea moves out), negative = less land, more water.");
            F(Terrain, "terrain.detail", "Extra detail noise height (m, 0 = off)", 0, 0, 200, 0, 40, 0.5, "Adds bumps to the land (fractal noise from the map seed). Fades out towards the coast so beaches stay smooth.");
            F(Terrain, "terrain.detail.scale", "Detail noise feature size (m)", 250, 10, 5000, 20, 2000, 5, "Size of the biggest bumps of the detail noise.");
            I(Terrain, "terrain.detail.octaves", "Detail noise octaves", 4, 1, 10, 1, 8, "Layers of finer noise added on top (each half the size of the one before).");
            F(Terrain, "terrain.detail.gain", "Detail noise roughness (gain per octave)", 0.5, 0.05, 0.95, 0.1, 0.9, 0.05, "How strong each finer layer is compared with the one before: low = smooth, high = rough.");
            I(Terrain, "terrain.smooth", "Smooth the height map (passes)", 0, 0, 50, 0, 20, "Box blur passes over the height map after the height map step (and the changes above). 0 = the game's terrain.");
            I(Terrain, "erosion.iterations", "Erosion iterations", 512, 0, 8192, 0, 4096, "Rain / flow passes of the Terrain Erosion step. More = deeper valleys and gullies (and a slower step); 0 = no erosion.");
            F(Terrain, "erosion.rain", "Erosion rain per pass", 0.04, 0, 1, 0, 0.3, 0.005, "Water added to every texel per erosion pass. More rain = stronger erosion.");
            F(Terrain, "erosion.evaporation", "Erosion evaporation", 0.015, 0, 1, 0, 0.2, 0.001, "How fast the erosion water dries up. Lower = water flows further and carves longer channels.");
            F(Decor, "decor.density", "Rock and decor density multiplier", 1, 0, 20, 0, 5, 0.05, "Multiplies how many rocks, rock formations, ice sheets, icebergs and roadside wrecks the decor steps place (0 = none). Their own counts are on the Step Parameters tab.");
            F(Decor, "cliff.density", "Hill cliff density multiplier", 1, 0, 20, 0, 5, 0.05, "Multiplies how closely the cliff pieces along hill slopes are packed (Cliffs Hills, Cliffs Hills Small; 0 = none).");
            B(Monuments, "mon.every", "Every monument: at least one of each type", false, "Places at least one of every monument the generator knows (big ones too: launch site, airfield, military bases, ferry terminal…), all sizes, on any map size. When there is no room the gentlest spot away from water, rivers and roads is flattened with a smoothly blended plateau and repainted. Biome features (caves, swamps, ice lakes, jungle ruins), roadside and offshore monuments are not forced. The result lists which monuments needed flattening. Flattening can break terrain features nearby, such as canyons, rivers and coastlines: leave it off for maps like the game makes.");
            B(Monuments, "mon.every.flatten", "Every monument: flatten ground when there is no room", true, "Off: a monument that does not fit anywhere is left out (and listed).");
            F(Monuments, "mon.every.maxslope", "Every monument: steepest blended edge (°)", 18, 5, 40, 8, 30, 1, "The flattened plateau blends into the land with a smooth (smoothstep) slope no steeper than this.");
            B(Monuments, "mon.more.fishing", "More fishing villages", false, "Puts more fishing villages on the biggest islands: each of the N largest islands gets the number below (the ones the game placed there count). Islands come from Multi Island's detection (its Max islands setting caps the list). An island with no room keeps fewer; the generator log lists what was added.");
            I(Monuments, "mon.more.fishing.count", "More fishing villages: villages per island", 2, 0, 4, 0, 4, "How many fishing villages each of the chosen islands should have.");
            I(Monuments, "mon.more.fishing.islands", "More fishing villages: on the largest islands", 1, 1, 8, 1, 4, "How many islands, biggest first (2 per island on 3 islands = 6 in all).");
            B(Monuments, "mon.more.stables", "More stables", false, "Puts more stables (Ranch, Large Barn) on the biggest islands: each of the N largest islands gets the number below (the ones the game placed there count). An island with no room keeps fewer; the generator log lists what was added.");
            I(Monuments, "mon.more.stables.count", "More stables: stables per island", 2, 0, 4, 0, 4, "How many stables each of the chosen islands should have.");
            I(Monuments, "mon.more.stables.islands", "More stables: on the largest islands", 1, 1, 8, 1, 4, "How many islands, biggest first.");
            B(Monuments, "mon.every.heavy", "Every monument: allow heavy flattening", false, "Off: a monument is only flattened in where the plateau and its blended edge stay modest (ground raised or lowered by at most 15 m, an edge at most 90 m wide, at most a fifth of its island reshaped); when no spot is that gentle it is left out and listed. On: the least-bad spot is flattened however much ground that takes.");
        }
    }

    public static class TuneTerrain
    {
        /// <summary>Terrain shaping right after GenerateHeight (and its MapGenny mods).</summary>
        public static void AfterHeight()
        {
            var hm = TerrainMeta.HeightMap;
            if (hm == null) return;
            float scale = Tune.F("terrain.landscale"), off = Tune.F("terrain.offset"), amp = Tune.F("terrain.detail");
            int smooth = Tune.I("terrain.smooth");
            if (scale == 1f && off == 0f && amp == 0f && smooth == 0) return;
            short[] h = hm.dst.Array; int res = hm.res;
            float y0 = TerrainMeta.Position.y, sy = TerrainMeta.Size.y, cell = TerrainMeta.Size.x / Math.Max(1, res - 1);
            float fs = Tune.F("terrain.detail.scale"), gain = Tune.F("terrain.detail.gain"); int oct = Tune.I("terrain.detail.octaves");
            uint seed = World.Seed;
            Par.Ranges(res, (a, b) =>
            {
                for (int z = a; z < b; z++)
                    for (int x = 0; x < res; x++)
                    {
                        int i = z * res + x;
                        float y = y0 + BitUtility.Short2Float(h[i]) * sy, n = y;
                        if (n > 0f) n *= scale;
                        n += off;
                        if (amp > 0f && n > 0f)
                        {
                            float wx = x * cell, wz = z * cell, f = 1f / fs, ampk = 1f, sum = 0f, norm = 0f;
                            for (int o = 0; o < oct; o++) { sum += ampk * ValueNoise(wx * f, wz * f, seed + (uint)o * 1013u); norm += ampk; ampk *= gain; f *= 2f; }
                            n += amp * (sum / norm) * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(n / 12f));
                        }
                        if (n != y) { h[i] = BitUtility.Float2Short(Mathf.Clamp01((n - y0) / sy)); }
                    }
            });
            for (int p = 0; p < smooth; p++)
            {
                var src = (short[])h.Clone();
                Par.Ranges(res, (a, b) =>
                {
                    for (int z = a; z < b; z++)
                        for (int x = 0; x < res; x++)
                        {
                            int s = 0, c = 0;
                            for (int dz = -1; dz <= 1; dz++) { int zz = z + dz; if (zz < 0 || zz >= res) continue; for (int dx = -1; dx <= 1; dx++) { int xx = x + dx; if (xx < 0 || xx >= res) continue; s += src[zz * res + xx]; c++; } }
                            h[z * res + x] = (short)(s / c);
                        }
                });
            }
            Debug.Log($"[tune26] terrain: land scale {scale}, offset {off} m, detail {amp} m ({fs} m, {oct} octaves, gain {gain}), smooth {smooth}");
        }

        // smooth value noise in [-1, 1]
        static float ValueNoise(float x, float z, uint seed)
        {
            int xi = (int)Math.Floor(x), zi = (int)Math.Floor(z);
            float fx = x - xi, fz = z - zi;
            fx = fx * fx * (3f - 2f * fx); fz = fz * fz * (3f - 2f * fz);
            float H(int a, int b) { uint u = (uint)a * 374761393u + (uint)b * 668265263u + seed * 2246822519u; u = (u ^ (u >> 13)) * 1274126177u; u ^= u >> 16; return (u & 0xFFFFFF) / 8388607.5f - 1f; }
            float v00 = H(xi, zi), v10 = H(xi + 1, zi), v01 = H(xi, zi + 1), v11 = H(xi + 1, zi + 1);
            return Mathf.Lerp(Mathf.Lerp(v00, v10, fx), Mathf.Lerp(v01, v11, fx), fz);
        }

        /// <summary>Density multipliers: scale a decor / cliff step's fields for one run (restore with the returned action).</summary>
        public static Action Scale(ProceduralComponent pc)
        {
            float d = Tune.F("decor.density"), c = Tune.F("cliff.density");
            switch (pc)
            {
                case PlaceDecorWhiteNoise w when d != 1f: { float k = w.ObjectDensity; w.ObjectDensity = k * d; return () => w.ObjectDensity = k; }
                case PlaceDecorValueNoise v when d != 1f: { float k = v.ObjectDensity; v.ObjectDensity = k * d; return () => v.ObjectDensity = k; }
                case PlaceDecorUniform u when d != 1f: { float k = u.ObjectDistance; u.ObjectDistance = d <= 0f ? 1e9f : k / Mathf.Sqrt(d); return () => u.ObjectDistance = k; }
                case PlaceCliffsUniform cu when c != 1f: { float k = cu.ObjectDistance; cu.ObjectDistance = c <= 0f ? 1e9f : k / c; return () => cu.ObjectDistance = k; }
            }
            return null;
        }
    }

    /// <summary>What "every monument" did in the running generation (flattened spots for the editor's checks).</summary>
    public static class EveryMonumentLog
    {
        public sealed class Flat { public string Name; public float X, Z, Yaw, HalfX, HalfZ, Falloff, Target, SlopeBefore95, SlopeBeforeMax, SlopeAfter95, SlopeAfterMax, Delta, Changed, IslandShare; public bool Coastal; }
        static readonly object gate = new();
        static readonly List<string> lines = new();
        static readonly List<Flat> flats = new();
        public static List<Flat> LastFlats = new();
        public static List<string> LastLines = new();
        public static void Clear() { lock (gate) { lines.Clear(); flats.Clear(); } }
        public static void Add(string s) { lock (gate) lines.Add(s); Debug.Log("[every] " + s); }
        public static void AddFlat(Flat f) { lock (gate) flats.Add(f); }
        public static List<string> Take() { lock (gate) { LastFlats = new List<Flat>(flats); LastLines = new List<string>(lines); return new List<string>(lines); } }
    }
}
