using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RustBuild;

// AI assistant tools (Mcp.cs): terrain height (sample, modify, grid / PNG heightmaps), layer painting (splat, biome, alpha,
// topology, with height / slope rules), auto-texture, ocean and beach topology. Edits write the editor's arrays through
// the stroke snapshots (TerrainFast.cs) and commit with CommitSculpt / CommitPaint, so each command is one ordinary undo step.
public partial class Main
{
    short McpRaw(double y) => (short)Math.Clamp(Math.Round((y - YOff) / MaxH * 32766.0), 0, 32766);
    double McpY(int raw) => YOff + raw / 32766.0 * MaxH;

    // full-res height texel rect covering a Unity-space area (rows = Godot z = −uz)
    void McpHeightRect(McpArea ar, out int i0, out int i1, out int j0, out int j1)
    {
        int res = _heightRes; float mps = _heightSize / (float)(res - 1), h = McpHalf;
        j0 = Math.Clamp((int)Math.Floor((ar.X0 + h) / mps), 0, res - 1); j1 = Math.Clamp((int)Math.Ceiling((ar.X1 + h) / mps), 0, res - 1);
        i0 = Math.Clamp((int)Math.Floor((-ar.Z1 + h) / mps), 0, res - 1); i1 = Math.Clamp((int)Math.Ceiling((-ar.Z0 + h) / mps), 0, res - 1);
    }
    // texel rect of a layer whose texel size is size/res (splat, biome, alpha, topology)
    void McpLayerRect(McpArea ar, int res, out int r0, out int r1, out int c0, out int c1)
    {
        float mps = _heightSize / (float)res, h = McpHalf;
        c0 = Math.Clamp((int)Math.Floor((ar.X0 + h) / mps), 0, res - 1); c1 = Math.Clamp((int)Math.Ceiling((ar.X1 + h) / mps), 0, res - 1);
        r0 = Math.Clamp((int)Math.Floor((-ar.Z1 + h) / mps), 0, res - 1); r1 = Math.Clamp((int)Math.Ceiling((-ar.Z0 + h) / mps), 0, res - 1);
    }

    // After writing _heightRaw in a texel rect (captured by StkCaptureHeight): rebuild chunks, one undo step.
    int McpCommitHeights(int i0, int i1, int j0, int j1)
    {
        int sc = Step * Chunk;
        RebuildHeightRegion(Math.Clamp(i0 / sc, 0, _chunksX - 1), Math.Clamp(i1 / sc, 0, _chunksX - 1), Math.Clamp(j0 / sc, 0, _chunksX - 1), Math.Clamp(j1 / sc, 0, _chunksX - 1));
        int before = _undoTop;
        CommitSculpt();
        _sculptTouched = null;
        PftGhostInvalidate();
        return _undoTop - before;
    }

    // Cheap deterministic 2D gradient-free value noise fBm in [-1, 1] (thread-safe; no Godot objects).
    static float McpHash(int x, int y, int seed)
    {
        unchecked { uint h = (uint)(x * 374761393 + y * 668265263 + seed * 982451653); h = (h ^ (h >> 13)) * 1274126177u; h ^= h >> 16; return (h & 0xFFFFFF) / 8388607.5f - 1f; }
    }
    static float McpValueNoise(float x, float y, int seed)
    {
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float fx = x - xi, fy = y - yi;
        float u = fx * fx * fx * (fx * (fx * 6 - 15) + 10), v = fy * fy * fy * (fy * (fy * 6 - 15) + 10);
        float a = McpHash(xi, yi, seed), b = McpHash(xi + 1, yi, seed), c = McpHash(xi, yi + 1, seed), d = McpHash(xi + 1, yi + 1, seed);
        return a + (b - a) * u + (c - a) * v + (a - b - c + d) * u * v;
    }
    static float McpFbm(float x, float z, float scale, int oct, int seed)
    {
        float sum = 0, amp = 1, norm = 0, f = 1f / Math.Max(1f, scale);
        for (int o = 0; o < oct; o++) { sum += McpValueNoise(x * f, z * f, seed + o * 101) * amp; norm += amp; amp *= 0.5f; f *= 2f; }
        return sum / norm;
    }

    static float McpCatmull(float p0, float p1, float p2, float p3, float t) => 0.5f * (2 * p1 + (-p0 + p2) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t * t + (-p0 + 3 * p1 - 3 * p2 + p3) * t * t * t);
    static float McpGridSample(float[,] g, float fr, float fc)
    {
        int rows = g.GetLength(0), cols = g.GetLength(1);
        int r = Math.Clamp((int)MathF.Floor(fr), 0, rows - 1), c = Math.Clamp((int)MathF.Floor(fc), 0, cols - 1);
        float tr = Math.Clamp(fr - r, 0, 1), tc = Math.Clamp(fc - c, 0, 1);
        float Row(int rr)
        {
            rr = Math.Clamp(rr, 0, rows - 1);
            float P(int cc) => g[rr, Math.Clamp(cc, 0, cols - 1)];
            return McpCatmull(P(c - 1), P(c), P(c + 1), P(c + 2), tc);
        }
        return McpCatmull(Row(r - 1), Row(r), Row(r + 1), Row(r + 2), tr);
    }

    float McpSlopeDeg(float ux, float uz)
    {
        AutoTexHeightSlope(ux, -uz, out _, out float s);
        return Mathf.RadToDeg(MathF.Acos(Math.Clamp(1f - s, -1f, 1f)));
    }

    // Height / slope rule filter for painting.
    sealed class McpRules { public float? MinH, MaxH, MinS, MaxS; public bool Any => MinH != null || MaxH != null || MinS != null || MaxS != null; }
    static McpRules McpRulesOf(McpArgs a)
    {
        var o = a.Obj("rules"); if (o == null) return new McpRules();
        var r = new McpArgs(o);
        float? N(string k) => r.Has(k) ? r.F(k) : null;
        return new McpRules { MinH = N("min_height"), MaxH = N("max_height"), MinS = N("min_slope"), MaxS = N("max_slope") };
    }
    bool McpRuleOk(McpRules r, float ux, float uz)
    {
        if (!r.Any) return true;
        if (r.MinH != null || r.MaxH != null) { float h = McpGroundY(ux, uz); if (r.MinH != null && h < r.MinH) return false; if (r.MaxH != null && h > r.MaxH) return false; }
        if (r.MinS != null || r.MaxS != null) { float s = McpSlopeDeg(ux, uz); if (r.MinS != null && s < r.MinS) return false; if (r.MaxS != null && s > r.MaxS) return false; }
        return true;
    }

    // paint mask: rows (north to south) of 0-1 strengths stretched over the area's bounding box, inside the map
    void McpMaskOf(McpArgs a, McpArea ar)
    {
        if (!a.Has("mask")) return;
        var rowsA = a.Arr("mask"); int rows = rowsA.Count, cols = rows > 0 ? (rowsA[0] as JsonArray)?.Count ?? 0 : 0;
        if (rows < 2 || cols < 2 || rows > 513 || cols > 513) throw new McpArgException("mask must have 2-513 rows of 2-513 numbers");
        var m = new float[rows, cols];
        for (int r = 0; r < rows; r++)
        {
            if (rowsA[r] is not JsonArray ra || ra.Count != cols) throw new McpArgException($"mask row {r} must be a list of {cols} numbers, like the first row");
            for (int c = 0; c < cols; c++) { try { m[r, c] = Math.Clamp(ra[c].GetValue<float>(), 0f, 1f); } catch { throw new McpArgException($"mask[{r}][{c}] is not a number"); } }
        }
        float h = McpHalf;
        ar.MX0 = Math.Max(ar.X0, -h); ar.MX1 = Math.Min(ar.X1, h); ar.MZ0 = Math.Max(ar.Z0, -h); ar.MZ1 = Math.Min(ar.Z1, h); ar.Mask = m;
    }

    static readonly JsonObject McpRulesSchema = McpS.Obj(
        ("min_height", McpS.Num("Only where the ground is at least this high (m; sea level 0).")), ("max_height", McpS.Num("Only where the ground is at most this high (m).")),
        ("min_slope", McpS.Num("Only where the slope is at least this steep (degrees, 0 flat … 90 vertical).")), ("max_slope", McpS.Num("Only where the slope is at most this steep (degrees).")))
        .Desc("Optional filters: paint only texels whose ground height / slope is inside these ranges.");

    void McpToolsTerrain()
    {
        McpRegSync("terrain_sample", "terrain", "Sample terrain heights",
            "Read ground heights (m, sea level 0). Either points: [{x, z}, …] (up to 500, also returns the slope in degrees and grid cell), or a grid over an area: " +
            "samples × samples heights (metres, decimals places), rows from north to south, columns from west to east (default: the whole map at 17 × 17; 513 samples give about 260,000 numbers, meant for scripts). Use it to look at the shape of the land before editing. " +
            "Example: {\"shape\": \"map\", \"samples\": 33} or {\"points\": [{\"x\": 0, \"z\": 0}]}.",
            McpS.Obj(("points", McpS.Arr(McpS.Obj(("x", McpS.Num("x")), ("z", McpS.Num("z"))), "Points to sample.", 1, 500)), ("samples", McpS.Int("Grid samples per side (2-513, default 17).", 2, 513, 17)), ("decimals", McpS.Int("Grid heights: decimal places (0-3, default 1).", 0, 3, 1)),
                ("shape", McpS.Str("Area for the grid: map (default), rect or circle (its bounding square).", "map", "map", "rect", "circle")), ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius")),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z"))), "map", a =>
            {
                if (a.Has("points"))
                {
                    var outp = new JsonArray();
                    foreach (var pn in a.Arr("points"))
                    {
                        var p = a.Sub(pn); float x = p.F("x"), z = p.F("z"); McpInMap(x, z);
                        outp.Add(new JsonObject { ["x"] = x, ["z"] = z, ["y"] = R2(McpGroundY(x, z)), ["slope_deg"] = Math.Round(McpSlopeDeg(x, z), 1), ["grid"] = McpGrid(x, z) });
                    }
                    return McpResult.Of(new JsonObject { ["points"] = outp });
                }
                var ar = McpAreaOf(a, true);
                int n = Math.Clamp(a.Int("samples", 17), 2, 513), dec = Math.Clamp(a.Int("decimals", 1), 0, 3);
                float h = McpHalf;
                float x0 = Math.Max(ar.X0, -h), x1 = Math.Min(ar.X1, h), z0 = Math.Max(ar.Z0, -h), z1 = Math.Min(ar.Z1, h);
                var rows = new JsonArray(); float mn = float.MaxValue, mx = float.MinValue;
                for (int r = 0; r < n; r++)
                {
                    float z = z1 - (z1 - z0) * r / (n - 1);
                    var row = new JsonArray();
                    for (int c = 0; c < n; c++) { float x = x0 + (x1 - x0) * c / (n - 1); float y = McpGroundY(x, z); mn = Math.Min(mn, y); mx = Math.Max(mx, y); row.Add((JsonNode)Math.Round(y, dec)); }
                    rows.Add(row);
                }
                return McpResult.Of(new JsonObject { ["x0"] = x0, ["x1"] = x1, ["z_north"] = z1, ["z_south"] = z0, ["step_m"] = R2((x1 - x0) / (n - 1)), ["min"] = R2(mn), ["max"] = R2(mx), ["rows_north_to_south"] = rows });
            });

        McpTerrainInfoTool();   // TerrainSampler.cs
        McpToolsLayerSample();   // McpToolsLayerSample.cs

        McpRegSync("terrain_modify", "terrain", "Modify terrain",
            "Change ground height in a circle, rectangle or the whole map, with a soft edge (falloff, m). Operations: " +
            "raise / lower (by amount m), set (to height m), flatten (towards height m by strength 0-1), smooth (blur with smooth_radius m, iterations, strength), " +
            "noise (add fBm noise: amplitude m, noise_scale m = feature size, octaves, seed), clamp (limit to min_height..max_height). Heights are metres, sea level 0, land usually 1-150 m, " +
            "range -500..500. Examples: island base {\"op\": \"raise\", \"shape\": \"circle\", \"x\": 0, \"z\": 0, \"radius\": 700, \"falloff\": 400, \"amount\": 45}; " +
            "flat pad for a monument {\"op\": \"set\", \"shape\": \"circle\", \"x\": 200, \"z\": -150, \"radius\": 120, \"falloff\": 40, \"height\": 18}; " +
            "hills {\"op\": \"noise\", \"shape\": \"map\", \"amplitude\": 25, \"noise_scale\": 600, \"octaves\": 4, \"seed\": 7}.",
            McpS.Obj(new[] { "op" }, ("op", McpS.Str("Operation.", null, "raise", "lower", "set", "flatten", "smooth", "noise", "clamp")),
                ("shape", McpS.Str("circle, rect or map.", "circle", "circle", "rect", "map")), ("x", McpS.Num("circle centre x (m)")), ("z", McpS.Num("circle centre z (m)")), ("radius", McpS.Num("circle radius (m)", 1, 10000)),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z")),
                ("falloff", McpS.Num("Soft edge width (m) inside the area. Default 30% of the radius for circles, 0 otherwise.", 0, 5000)),
                ("amount", McpS.Num("raise / lower: metres at full strength.")), ("height", McpS.Num("set / flatten: target height (m).")), ("strength", McpS.Num("flatten / smooth blend 0-1 (default 1).", 0, 1, 1)),
                ("smooth_radius", McpS.Num("smooth: blur radius in metres (default 8).", 1, 200, 8)), ("iterations", McpS.Int("smooth: passes (1-10, default 2).", 1, 10, 2)),
                ("amplitude", McpS.Num("noise: ± metres (default 10).")), ("noise_scale", McpS.Num("noise: feature size in metres (default 300).", 10, 10000, 300)), ("octaves", McpS.Int("noise: detail layers 1-8 (default 4).", 1, 8, 4)), ("seed", McpS.Int("noise seed (default 1).")),
                ("min_height", McpS.Num("clamp: lowest allowed height (m).")), ("max_height", McpS.Num("clamp: highest allowed height (m)."))), "edit map", a =>
            {
                string op = a.Str("op");
                var ar = McpAreaOf(a);
                McpHeightRect(ar, out int i0, out int i1, out int j0, out int j1);
                int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = McpHalf;
                int H = i1 - i0 + 1, W = j1 - j0 + 1;
                var cur = new float[H * W];
                for (int i = 0; i < H; i++) for (int j = 0; j < W; j++) cur[i * W + j] = (float)McpY(_heightRaw[(i0 + i) * res + j0 + j]);
                float[] target = null;
                float amount = op == "raise" || op == "lower" ? a.F("amount") * (op == "lower" ? -1 : 1) : 0f;
                float th = op == "set" || op == "flatten" ? a.F("height") : 0f, strength = op == "set" ? 1f : Math.Clamp(a.F("strength", 1), 0f, 1f);
                if (op == "smooth")
                {
                    int k = Math.Max(1, (int)Math.Round(a.F("smooth_radius", 8) / mps));
                    int it = Math.Clamp(a.Int("iterations", 2), 1, 10);
                    target = (float[])cur.Clone(); var tmp = new float[H * W];
                    for (int pass = 0; pass < it; pass++)
                    {
                        Parallel.For(0, H, i => { float s = 0; int cnt = 0; for (int j = -k; j <= k; j++) if (j >= 0 && j < W) { s += target[i * W + j]; cnt++; } for (int j = 0; j < W; j++) { tmp[i * W + j] = s / cnt; int add = j + k + 1, rem = j - k; if (add < W) { s += target[i * W + add]; cnt++; } if (rem >= 0) { s -= target[i * W + rem]; cnt--; } } });
                        Parallel.For(0, W, j => { float s = 0; int cnt = 0; for (int i = -k; i <= k; i++) if (i >= 0 && i < H) { s += tmp[i * W + j]; cnt++; } for (int i = 0; i < H; i++) { target[i * W + j] = s / cnt; int add = i + k + 1, rem = i - k; if (add < H) { s += tmp[add * W + j]; cnt++; } if (rem >= 0) { s -= tmp[rem * W + j]; cnt--; } } });
                    }
                }
                float amp = a.F("amplitude", 10), nsc = a.F("noise_scale", 300); int oct = Math.Clamp(a.Int("octaves", 4), 1, 8), seed = a.Int("seed", 1);
                float? cmin = a.Has("min_height") ? a.F("min_height") : null, cmax = a.Has("max_height") ? a.F("max_height") : null;
                if (op == "clamp" && cmin == null && cmax == null) throw new McpArgException("clamp needs min_height and/or max_height");
                if (op != "raise" && op != "lower" && op != "set" && op != "flatten" && op != "smooth" && op != "noise" && op != "clamp") throw new McpArgException("op must be raise, lower, set, flatten, smooth, noise or clamp");
                _sculptTouched = new Dictionary<int, short>();
                StkCaptureHeight(i0, i1, j0, j1);
                var hr = _heightRaw;
                int changed = 0;
                Parallel.For(0, H, () => 0, (i, _, local) =>
                {
                    float uz = half - (i0 + i) * mps;
                    for (int j = 0; j < W; j++)
                    {
                        float ux = -half + (j0 + j) * mps;
                        float w = ar.W(ux, uz);
                        if (w <= 0f) continue;
                        float h0 = cur[i * W + j], nh = h0;
                        switch (op)
                        {
                            case "raise": case "lower": nh = h0 + amount * w; break;
                            case "set": case "flatten": nh = h0 + (th - h0) * w * strength; break;
                            case "smooth": nh = h0 + (target[i * W + j] - h0) * w * strength; break;
                            case "noise": nh = h0 + amp * McpFbm(ux, uz, nsc, oct, seed) * w; break;
                            case "clamp": { float c = h0; if (cmin != null && c < cmin) c = cmin.Value; if (cmax != null && c > cmax) c = cmax.Value; nh = h0 + (c - h0) * w; break; }
                        }
                        short raw = McpRaw(nh);
                        int idx = (i0 + i) * res + j0 + j;
                        if (raw != hr[idx]) { hr[idx] = raw; local++; }
                    }
                    return local;
                }, l => System.Threading.Interlocked.Add(ref changed, l));
                if (changed == 0) { _sculptTouched = null; _stkH.Reset(); return McpResult.Of(new JsonObject { ["changed_texels"] = 0, ["note"] = "nothing changed (area off the map, zero amount, or already at that height)" }); }
                McpCommitHeights(i0, i1, j0, j1);
                return McpResult.Of(new JsonObject { ["op"] = op, ["area"] = ar.Text, ["changed_texels"] = changed, ["texel_m"] = R2(mps), ["undo"] = "one step" });
            });

        McpRegSync("heightmap_set", "terrain", "Set heights from a grid",
            "Shape terrain from a small height grid you design: grid = rows of heights in metres, first row = north edge, first value of a row = west edge " +
            "(2-513 values per side; it is smoothly interpolated onto the full heightmap). Area: whole map (default) or a rect / circle. mode replace (default) or add. " +
            "The fastest way to lay out islands, mountains and valleys: e.g. a 9×9 grid with -30 at the border and 10-80 inside makes an island. " +
            "Example: {\"grid\": [[-30,-30,-30],[-30,40,-30],[-30,-30,-30]], \"shape\": \"map\"}.",
            McpS.Obj(new[] { "grid" }, ("grid", McpS.Arr(McpS.Arr(McpS.Num(null), null), "Rows (north → south) of heights (west → east), metres.", 2, 513)),
                ("mode", McpS.Str("replace or add.", "replace", "replace", "add")), ("shape", McpS.Str("map (default), rect or circle.", "map", "map", "rect", "circle")),
                ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius")), ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z")),
                ("falloff", McpS.Num("Blend width at the area edge in metres (default 0).", 0, 5000))), "edit map", a =>
            {
                var rowsA = a.Arr("grid");
                int rows = rowsA.Count, cols = (rowsA[0] as JsonArray)?.Count ?? 0;
                if (rows < 2 || cols < 2 || rows > 513 || cols > 513) throw new McpArgException("grid must have 2-513 rows of 2-513 numbers");
                var g = new float[rows, cols];
                for (int r = 0; r < rows; r++)
                {
                    var ra = rowsA[r] as JsonArray ?? throw new McpArgException($"grid row {r} is not a list");
                    if (ra.Count != cols) throw new McpArgException($"grid row {r} has {ra.Count} values, the first row has {cols}");
                    for (int c = 0; c < cols; c++) { try { g[r, c] = ra[c].GetValue<float>(); } catch { throw new McpArgException($"grid[{r}][{c}] is not a number"); } }
                }
                bool add = a.Str("mode", "replace") == "add";
                var ar = McpAreaOf(a, true);
                if (!a.Has("falloff")) ar.Fall = 0;
                McpHeightRect(ar, out int i0, out int i1, out int j0, out int j1);
                int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = McpHalf;
                float ax0 = Math.Max(ar.X0, -half), ax1 = Math.Min(ar.X1, half), az0 = Math.Max(ar.Z0, -half), az1 = Math.Min(ar.Z1, half);
                _sculptTouched = new Dictionary<int, short>();
                StkCaptureHeight(i0, i1, j0, j1);
                var hr = _heightRaw; int changed = 0;
                Parallel.For(i0, i1 + 1, () => 0, (i, _, local) =>
                {
                    float uz = half - i * mps;
                    float fr = (az1 - uz) / Math.Max(1e-3f, az1 - az0) * (rows - 1);
                    for (int j = j0; j <= j1; j++)
                    {
                        float ux = -half + j * mps;
                        float w = ar.W(ux, uz); if (w <= 0) continue;
                        float fc = (ux - ax0) / Math.Max(1e-3f, ax1 - ax0) * (cols - 1);
                        float v = McpGridSample(g, fr, fc);
                        float h0 = (float)McpY(hr[i * res + j]);
                        float nh = add ? h0 + v * w : h0 + (v - h0) * w;
                        short raw = McpRaw(nh);
                        if (raw != hr[i * res + j]) { hr[i * res + j] = raw; local++; }
                    }
                    return local;
                }, l => System.Threading.Interlocked.Add(ref changed, l));
                if (changed == 0) { _sculptTouched = null; _stkH.Reset(); return McpResult.Of(new JsonObject { ["changed_texels"] = 0 }); }
                McpCommitHeights(i0, i1, j0, j1);
                return McpResult.Of(new JsonObject { ["grid"] = $"{rows}×{cols}", ["area"] = ar.Text, ["mode"] = add ? "add" : "replace", ["changed_texels"] = changed, ["undo"] = "one step" });
            });

        McpRegSync("heightmap_import_png", "terrain", "Import heightmap PNG",
            "Import a heightmap picture (PNG, 8 or 16-bit greyscale, any size; black = min_height, white = max_height) over the whole map, the same as File ▸ Import ▸ Heightmap. " +
            "mode island (default for normal pictures: fades to the sea bed at the coast) or raw (the picture is an exported Rust height layer: black = -500 m, white = +500 m, min_height and max_height are ignored). Example: {\"path\": \"C:/maps/hm.png\", \"min_height\": -30, \"max_height\": 180}.",
            McpS.Obj(new[] { "path" }, ("path", McpS.Str("Full path of the PNG.")), ("min_height", McpS.Num("Height of black (m, default -2).", -500, 500, -2)), ("max_height", McpS.Num("Height of white (m, default 200).", -500, 500, 200)),
                ("mode", McpS.Str("island or raw.", "island", "island", "raw")), ("auto_texture", McpS.Bool("Auto-texture the whole map afterwards (default true).", true)),
                ("clear", McpS.Str("Comma list of old-map content to reset with the import (default none): splat (Grass), biome (Temperate), alpha (visible), topology (none + Ocean from the new heights), prefabs, paths, or all."))), "edit map", a =>
            {
                string path = a.Str("path");
                if (!File.Exists(path)) throw new McpArgException("file not found: " + path);
                OpenHeightmapImportWindow(path);
                if (_hmiWin == null || !_hmiWin.Visible || _hmiSrc == null) return McpResult.Err("Could not read that picture (see get_log).");
                HmiSet("min", a.F("min_height", -2)); HmiSet("max", a.F("max_height", 200));
                HmiSet("mode", a.Str("mode", "island") == "raw" ? 1 : 0);
                bool at = a.Bool("auto_texture", true);
                if (_hmiAutoTex != null) _hmiAutoTex.ButtonPressed = at;
                _hmClearOnce = HmClearParse(a.Str("clear", ""));   // HeightImportClear.cs: this import only (the window's remembered choice is not used)
                int before = _undoTop;
                HmiFinish(true);
                if (_undoTop == before) return McpResult.Err("The import did not change the terrain (see get_log).");
                return McpResult.Of(new JsonObject { ["imported"] = path, ["auto_textured"] = at, ["cleared"] = HmClearText(_hmClearLast), ["undo"] = "one step" });
            });

        McpRegSync("paint", "terrain", "Paint terrain layer",
            "Paint one terrain layer in an area, optionally only where height / slope rules match. Layers and values:\n" +
            "• splat (ground texture): Dirt, Snow, Sand, Rock, Grass, Forest, Stones, Gravel — opacity 0-1 blends towards it.\n" +
            "• biome (climate: vegetation, temperature, tree types): Arid, Temperate, Tundra, Arctic, Jungle.\n" +
            "• topology (gameplay flags, on/off per texel; mode paint or erase): " + string.Join(", ", TopologyLayerNames) + ".\n" +
            "• alpha (terrain holes for caves / bunkers): mode paint = cut a hole, erase = restore.\n" +
            "mask (optional) is a grid of 0-1 strengths over the area, first row = north edge, blended smoothly between the values: use it for natural patches and gradients in one call " +
            "(topology / alpha: painted where it is 0.5 or more).\n" +
            "Examples: beaches {\"layer\": \"splat\", \"value\": \"Sand\", \"shape\": \"map\", \"rules\": {\"min_height\": -5, \"max_height\": 3}}; " +
            "snowy peaks {\"layer\": \"biome\", \"value\": \"Arctic\", \"shape\": \"map\", \"rules\": {\"min_height\": 120}}; " +
            "a forest {\"layer\": \"topology\", \"value\": \"Forest\", \"shape\": \"circle\", \"x\": 300, \"z\": 200, \"radius\": 250}.",
            McpS.Obj(new[] { "layer", "value" }, ("layer", McpS.Str("Layer.", null, "splat", "biome", "topology", "alpha")), ("value", McpS.Str("Layer value name (see the list above; alpha: any).")),
                ("mode", McpS.Str("paint (default) or erase (topology / alpha).", "paint", "paint", "erase")), ("opacity", McpS.Num("splat / biome strength 0-1 (default 1 = fully this value).", 0, 1, 1)),
                ("shape", McpS.Str("circle, rect or map.", "circle", "circle", "rect", "map")), ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius (m)")),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z")),
                ("falloff", McpS.Num("Soft edge width (m). Topology / alpha use the inner half of it.", 0, 5000)), ("rules", McpRulesSchema),
                ("mask", McpS.Arr(McpS.Arr(McpS.Num(null), null), "Rows (north → south) of strengths 0-1 (west → east), stretched over the area.", 2, 513))), "edit map", a =>
            {
                string layer = a.Str("layer"), val = a.Str("value");
                var ar = McpAreaOf(a); McpMaskOf(a, ar);
                var rules = McpRulesOf(a);
                bool erase = a.Str("mode", "paint") == "erase";
                float opa = Math.Clamp(a.F("opacity", 1), 0f, 1f);
                int n = McpPaint(layer, val, ar, rules, erase, opa, out string what);
                return McpResult.Of(new JsonObject { ["layer"] = layer, ["value"] = what, ["mode"] = erase ? "erase" : "paint", ["area"] = ar.Text, ["changed_texels"] = n, ["undo"] = n > 0 ? "one step" : "nothing changed" });
            });

        McpRegSync("auto_texture", "terrain", "Auto-texture",
            "Texture the ground from height and slope (sand at the coast, grass and forest on flat land, rock on steep slopes, snow above snow_line), the same as Tools ▸ Terrain ▸ Auto-Texture. " +
            "Run it after shaping the terrain, then paint special areas. only_empty = keep texels that already have paint. Example: {\"snow_line\": 140}.",
            McpS.Obj(("only_empty", McpS.Bool("Only texture untextured ground (default false).", false)), ("snow_line", McpS.Num("Height where snow starts (m, default 110).", 0, 500, 110)), ("snow_ramp", McpS.Num("Snow blend height (m, default 30).", 1, 200, 30)),
                ("shape", McpS.Str("map (default), rect or circle (its bounding square).", "map", "map", "rect", "circle")), ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius")),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z"))), "edit map", a =>
            {
                var ar = McpAreaOf(a, true);
                int n = AutoTextureTerrain(a.Bool("only_empty", false), a.F("snow_line", 110), a.F("snow_ramp", 30), ar.X0, ar.X1, -ar.Z1, -ar.Z0);
                UpdateMinimapWorldRect(ar.X0, ar.X1, -ar.Z1, -ar.Z0);
                return McpResult.Of(new JsonObject { ["changed_texels"] = n, ["area"] = ar.Text });
            });

        McpRegSync("ocean_and_beach_topology", "terrain", "Ocean / beach topology",
            "Mark the sea for the game from the current heights (run after the terrain is final). The ocean surface is always at height 0 in Rust (it can't be moved): " +
            "this sets topology Ocean below 0 (and clears it above), Offshore deeper than offshore_depth, Oceanside on land up to oceanside_height, Beach / Beachside on gentle " +
            "shores up to beach_height (players spawn on Beach), and refreshes the water. Optionally paints Sand on the beaches. Example: {\"beach_height\": 4, \"paint_sand\": true}.",
            McpS.Obj(("offshore_depth", McpS.Num("Depth where Offshore starts (m below 0, default 30).", 1, 400, 30)), ("oceanside_height", McpS.Num("Oceanside band above sea level (m, default 6).", 0, 50, 6)),
                ("beach_height", McpS.Num("Beach band above sea level (m, default 4; 0 = no beach).", 0, 30, 4)), ("beach_max_slope", McpS.Num("Steepest beach (degrees, default 18).", 1, 60, 18)),
                ("paint_sand", McpS.Bool("Also paint Sand on the beach band (default true).", true))), "edit map", a =>
            {
                float off = a.F("offshore_depth", 30), side = a.F("oceanside_height", 6), beach = a.F("beach_height", 4), bslope = a.F("beach_max_slope", 18);
                int tr = _topoRes; float mps = _heightSize / (float)tr, half = McpHalf;
                int bOcean = 1 << 7, bOff = 1 << 18, bSide = 1 << 8, bBeach = 1 << 4, bBeachSide = 1 << 3;
                _topoTouched = new Dictionary<int, int>(); _paintTouchedType = 3;
                StkCaptureTopo(0, tr - 1, 0, tr - 1);
                int changed = 0;
                Parallel.For(0, tr, () => 0, (row, _, local) =>
                {
                    float uz = half - (row + 0.5f) * mps;
                    for (int col = 0; col < tr; col++)
                    {
                        float ux = -half + (col + 0.5f) * mps;
                        float h = McpGroundY(ux, uz);
                        int idx = row * tr + col, cur = _topo[idx], nv = cur & ~(bOcean | bOff | bSide | bBeach | bBeachSide);
                        if (h < 0) { nv |= bOcean; if (h < -off) nv |= bOff; }
                        else
                        {
                            if (h <= side) nv |= bSide;
                            if (beach > 0 && h <= beach + 3f && McpSlopeDeg(ux, uz) <= bslope) nv |= h <= beach ? bBeach : bBeachSide;
                        }
                        if (nv != cur) { _topo[idx] = nv; local++; }
                    }
                    return local;
                }, l => System.Threading.Interlocked.Add(ref changed, l));
                System.Buffer.BlockCopy(_topo, 0, _topoMap.data, 0, _topo.Length * 4);
                int before = _undoTop;
                CommitPaint();
                BuildWaterMesh();
                int sand = 0;
                if (a.Bool("paint_sand", true) && beach > 0)
                {
                    var ar = new McpArea { Shape = "rect", X0 = -half - 1, Z0 = -half - 1, X1 = half + 1, Z1 = half + 1 };
                    sand = McpPaint("splat", "Sand", ar, new McpRules { MinH = -6f, MaxH = beach, MaxS = bslope }, false, 1f, out _);
                }
                return McpResult.Of(new JsonObject { ["topology_texels_changed"] = changed, ["sand_texels"] = sand, ["layers"] = "Ocean, Offshore, Oceanside, Beach, Beachside", ["undo"] = "one step" });
            });
    }

    // One paint pass over a layer (one undo step through CommitPaint). Returns texels changed.
    int McpPaint(string layer, string val, McpArea ar, McpRules rules, bool erase, float opa, out string what)
    {
        string[] names = layer switch { "splat" => SplatLayerNames, "biome" => BiomeLayerNames.Take(Math.Max(1, _biomeChannels)).ToArray(), "topology" => TopologyLayerNames, "alpha" => new[] { "Alpha" }, _ => throw new McpArgException("layer must be splat, biome, topology or alpha") };
        int ch = layer == "alpha" ? 0 : Array.FindIndex(names, s => s.Equals(val, StringComparison.OrdinalIgnoreCase));
        if (ch < 0) throw new McpArgException($"Unknown {layer} value '{val}'. Use one of: {string.Join(", ", names)}.");
        what = names[ch];
        float half = McpHalf;
        int changed = 0;
        switch (layer)
        {
            case "splat":
            case "biome":
            {
                bool sp = layer == "splat";
                int res = sp ? _splatRes : _biomeRes, planes = sp ? 8 : _biomeChannels;
                byte[] data = sp ? _splat : _biomeMap?.data;
                if (data == null || res < 2) throw new McpArgException("this map has no " + layer + " layer");
                McpLayerRect(ar, res, out int r0, out int r1, out int c0, out int c1);
                float mps = _heightSize / (float)res; int plane = res * res;
                _paintTouched = new Dictionary<int, byte>(); _paintTouchedType = sp ? 0 : 1;
                if (sp) StkCaptureSplat(r0, r1, c0, c1); else StkCapturePlane(data, res, planes, r0, r1, c0, c1);
                Parallel.For(r0, r1 + 1, () => 0, (row, _, local) =>
                {
                    Span<float> w = stackalloc float[8];
                    float uz = half - (row + 0.5f) * mps;
                    for (int col = c0; col <= c1; col++)
                    {
                        float ux = -half + (col + 0.5f) * mps;
                        float f = ar.W(ux, uz) * opa; if (f <= 1e-4f || !McpRuleOk(rules, ux, uz)) continue;
                        int b = row * res + col; float sum = 0;
                        for (int k = 0; k < planes; k++) { w[k] = data[k * plane + b] / 255f; sum += w[k]; }
                        if (sum <= 1e-4f) { for (int k = 0; k < planes; k++) w[k] = 0; sum = 0; }
                        float t = w[ch], nt = t + (1f - t) * f, other = sum - t;
                        bool any = false;
                        for (int k = 0; k < planes; k++)
                        {
                            float v = k == ch ? nt : (other > 1e-5f ? w[k] * (1f - nt) / other : 0f);
                            byte nb = (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);
                            if (nb != data[k * plane + b]) { data[k * plane + b] = nb; any = true; }
                        }
                        if (any) local++;
                    }
                    return local;
                }, l => System.Threading.Interlocked.Add(ref changed, l));
                if (changed > 0)
                {
                    float x0 = -half + c0 * mps, x1 = -half + (c1 + 1) * mps, z0 = -half + r0 * mps, z1 = -half + (r1 + 1) * mps;
                    int sc = Step * Chunk, num = _heightRes - 1;
                    RebuildChunkRect(Math.Clamp(r0 * num / res / sc, 0, _chunksX - 1), Math.Clamp(r1 * num / res / sc, 0, _chunksX - 1), Math.Clamp(c0 * num / res / sc, 0, _chunksX - 1), Math.Clamp(c1 * num / res / sc, 0, _chunksX - 1));
                    RebakeAlbedoRect(x0 - 1, x1 + 1, z0 - 1, z1 + 1);
                    CommitPaint();
                    UpdateMinimapWorldRect(x0, x1, z0, z1);
                }
                else { _paintTouched = null; _stkSplat.Reset(); _stkPlane.Reset(); }
                break;
            }
            case "alpha":
            {
                var data = _alphaMap?.data; int res = _alphaRes;
                if (data == null || res < 2) throw new McpArgException("this map has no alpha layer");
                McpLayerRect(ar, res, out int r0, out int r1, out int c0, out int c1);
                float mps = _heightSize / (float)res; byte nb = erase ? (byte)255 : (byte)0;
                _paintTouched = new Dictionary<int, byte>(); _paintTouchedType = 2;
                StkCapturePlane(data, res, 1, r0, r1, c0, c1);
                Parallel.For(r0, r1 + 1, () => 0, (row, _, local) =>
                {
                    float uz = half - (row + 0.5f) * mps;
                    for (int col = c0; col <= c1; col++)
                    {
                        float ux = -half + (col + 0.5f) * mps;
                        if (ar.W(ux, uz) < 0.5f || !McpRuleOk(rules, ux, uz)) continue;
                        int k = row * res + col; if (data[k] != nb) { data[k] = nb; local++; }
                    }
                    return local;
                }, l => System.Threading.Interlocked.Add(ref changed, l));
                if (changed > 0) CommitPaint(); else { _paintTouched = null; _stkPlane.Reset(); }
                break;
            }
            case "topology":
            {
                int tr = _topoRes; if (_topo == null || tr < 2) throw new McpArgException("this map has no topology layer");
                McpLayerRect(ar, tr, out int r0, out int r1, out int c0, out int c1);
                float mps = _heightSize / (float)tr; int bit = 1 << ch;
                _topoTouched = new Dictionary<int, int>(); _paintTouchedType = 3;
                StkCaptureTopo(r0, r1, c0, c1);
                Parallel.For(r0, r1 + 1, () => 0, (row, _, local) =>
                {
                    float uz = half - (row + 0.5f) * mps;
                    for (int col = c0; col <= c1; col++)
                    {
                        float ux = -half + (col + 0.5f) * mps;
                        if (ar.W(ux, uz) < 0.5f || !McpRuleOk(rules, ux, uz)) continue;
                        int k = row * tr + col, cur = _topo[k], nv = erase ? cur & ~bit : cur | bit;
                        if (nv != cur) { _topo[k] = nv; local++; }
                    }
                    System.Buffer.BlockCopy(_topo, (row * tr + c0) * 4, _topoMap.data, (row * tr + c0) * 4, (c1 - c0 + 1) * 4);
                    return local;
                }, l => System.Threading.Interlocked.Add(ref changed, l));
                if (changed > 0) CommitPaint(); else { _topoTouched = null; _stkTopo.Reset(); }
                break;
            }
        }
        return changed;
    }
}
