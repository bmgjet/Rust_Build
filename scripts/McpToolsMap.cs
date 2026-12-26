using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RustBuild;

// AI assistant tools (Mcp.cs): editor status, map new / open / save / info, grid, undo, log, procedural generation.
// Coordinates in every tool are Rust world coordinates (the game's and the map file's): metres, origin at the map centre,
// +x east, +z north, y up (sea level 0). The editor's scene is the same with z negated (McpG / McpU convert).
public partial class Main
{
    // ---------------------------------------------------------------- shared helpers
    float McpHalf => _heightSize * 0.5f;
    bool McpMapOpen => _world != null && _heightRaw != null && !string.IsNullOrEmpty(MapFile);   // the start screen keeps a blank world without a file
    static Vector3 McpG(float ux, float y, float uz) => new(ux, y, -uz);
    static JsonObject McpPos(Vector3 g) => new() { ["x"] = Math.Round(g.X, 2), ["y"] = Math.Round(g.Y, 2), ["z"] = Math.Round(-g.Z, 2) };
    static double R2(double v) => Math.Round(v, 2);
    void McpInMap(float ux, float uz, string what = "point")
    {
        float h = McpHalf + 0.01f;
        if (Math.Abs(ux) > h || Math.Abs(uz) > h) throw new McpArgException($"{what} ({ux:F0}, {uz:F0}) is outside the map: x and z must be between {-McpHalf:F0} and {McpHalf:F0}.");
    }
    string McpGrid(float ux, float uz) => UiGridName(ux, -uz);
    float McpGroundY(float ux, float uz) => HeightBilinear(ux, -uz);
    static JsonArray McpJArr(IEnumerable<JsonNode> items) => new(items.ToArray());
    static JsonArray McpJArr(IEnumerable<string> items) => new(items.Select(s => (JsonNode)JsonValue.Create(s)).ToArray());

    // Area argument shared by terrain / paint / query tools.
    static JsonObject McpAreaSchema(string d) => McpS.Obj(
        ("shape", McpS.Str("circle, rect or map (whole map).", "circle", "circle", "rect", "map")),
        ("x", McpS.Num("circle: centre x (m, east +)")), ("z", McpS.Num("circle: centre z (m, north +)")), ("radius", McpS.Num("circle: radius in metres", 1, 10000)),
        ("x0", McpS.Num("rect: west edge x")), ("z0", McpS.Num("rect: south edge z")), ("x1", McpS.Num("rect: east edge x")), ("z1", McpS.Num("rect: north edge z")),
        ("falloff", McpS.Num("Soft edge width in metres inside the area (0 = hard edge). Default: 30% of the radius for circles, 0 for rect/map.", 0, 5000))).Desc(d);

    // Unity-space area: weight(ux,uz) ∈ [0,1] and a bounding rect.
    sealed class McpArea
    {
        public string Shape; public float X, Z, R, X0, Z0, X1, Z1, Fall;
        public float[,] Mask; public float MX0, MZ0, MX1, MZ1;   // paint mask over the area (McpMaskOf, McpToolsTerrain.cs)
        public float W(float ux, float uz) => Mask == null ? EdgeW(ux, uz) : EdgeW(ux, uz) is var e && e > 0f ? e * MaskW(ux, uz) : 0f;
        // bilinear; row 0 = north edge, column 0 = west edge
        float MaskW(float ux, float uz)
        {
            int rows = Mask.GetLength(0), cols = Mask.GetLength(1);
            float fr = Math.Clamp((MZ1 - uz) / MathF.Max(1e-3f, MZ1 - MZ0), 0f, 1f) * (rows - 1), fc = Math.Clamp((ux - MX0) / MathF.Max(1e-3f, MX1 - MX0), 0f, 1f) * (cols - 1);
            int r = Math.Min((int)fr, rows - 2), c = Math.Min((int)fc, cols - 2); float tr = fr - r, tc = fc - c;
            return (Mask[r, c] * (1 - tc) + Mask[r, c + 1] * tc) * (1 - tr) + (Mask[r + 1, c] * (1 - tc) + Mask[r + 1, c + 1] * tc) * tr;
        }
        float EdgeW(float ux, float uz)
        {
            float d;   // distance inside the edge (metres)
            if (Shape == "circle") d = R - MathF.Sqrt((ux - X) * (ux - X) + (uz - Z) * (uz - Z));
            else d = MathF.Min(MathF.Min(ux - X0, X1 - ux), MathF.Min(uz - Z0, Z1 - uz));
            if (d < 0) return 0f;
            if (Fall <= 0.001f || d >= Fall) return 1f;
            float t = d / Fall; return t * t * (3f - 2f * t);
        }
        public string Text => Shape == "circle" ? $"circle ({X:F0}, {Z:F0}) r {R:F0} m" : Shape == "map" ? "whole map" : $"rect ({X0:F0}, {Z0:F0})–({X1:F0}, {Z1:F0})";
    }
    McpArea McpAreaOf(McpArgs a, bool mapDefault = false)
    {
        string shape = a.Str("shape", mapDefault ? "map" : null, false) ?? (a.Has("radius") ? "circle" : a.Has("x0") ? "rect" : null);
        if (shape == null) throw new McpArgException("Give an area: shape \"circle\" with x, z, radius; \"rect\" with x0, z0, x1, z1; or \"map\".");
        var ar = new McpArea { Shape = shape };
        float h = McpHalf;
        switch (shape)
        {
            case "circle":
                ar.X = a.F("x"); ar.Z = a.F("z"); ar.R = a.F("radius"); if (ar.R <= 0) throw new McpArgException("radius must be > 0");
                ar.X0 = ar.X - ar.R; ar.X1 = ar.X + ar.R; ar.Z0 = ar.Z - ar.R; ar.Z1 = ar.Z + ar.R;
                ar.Fall = a.F("falloff", ar.R * 0.3); break;
            case "rect":
                ar.X0 = a.F("x0"); ar.Z0 = a.F("z0"); ar.X1 = a.F("x1"); ar.Z1 = a.F("z1");
                if (ar.X1 < ar.X0) (ar.X0, ar.X1) = (ar.X1, ar.X0); if (ar.Z1 < ar.Z0) (ar.Z0, ar.Z1) = (ar.Z1, ar.Z0);
                ar.Fall = a.F("falloff", 0); break;
            case "map":
                ar.Shape = "rect"; ar.X0 = -h - 1; ar.Z0 = -h - 1; ar.X1 = h + 1; ar.Z1 = h + 1; ar.Fall = a.F("falloff", 0); break;
            default: throw new McpArgException("shape must be circle, rect or map");
        }
        if (ar.X1 < -h || ar.X0 > h || ar.Z1 < -h || ar.Z0 > h) throw new McpArgException($"The area {ar.Text} is outside the map (±{h:F0} m).");
        return ar;
    }

    JsonObject McpStatusJson()
    {
        var o = new JsonObject
        {
            ["app"] = "Rust Build " + _mcpVersion,
            ["map_open"] = McpMapOpen,
            ["read_only"] = _mcpReadOnly,
            ["confirm_destructive"] = _mcpConfirm && !_mcpAlwaysAllow,
            ["coop"] = CoopActive ? (_coopHost ? "host" : CoopViewOnly ? "viewer" : "editor") : "off",
            ["busy"] = McpBusy(),
            ["undo_depth"] = _undoTop,
        };
        if (McpMapOpen)
        {
            o["map_file"] = MapFile;
            o["map_size"] = _heightSize;
            o["prefabs"] = instances.Count(InstAlive);
            o["paths"] = _world.paths?.Count ?? 0;
        }
        return o;
    }

    // ---------------------------------------------------------------- tools
    void McpToolsMap()
    {
        McpRegSync("editor_status", "map", "Editor status",
            "Short status of the editor: version, whether a map is open (file, size, prefab and path counts), read-only mode, co-op role, busy state and undo depth. Call this first.",
            McpS.Obj(), "", a => McpResult.Of(McpStatusJson()));

        var tNew = McpRegSync("map_new", "map", "New map",
            "Create a new empty map (replaces the open map; unsaved changes are lost). The terrain is flat at base_height metres (sea level is 0; " +
            "use a negative value such as -25 to start with open ocean and raise islands, or a positive one such as 20 for all land), textured Grass, biome Temperate, no topology. " +
            "Rust servers take 1000-6000 m (common: 3000-4500; small test maps 1000-2000); up to 8000 m works here, but a server then needs a plugin that lifts the limit. Example: {\"size\": 2000, \"base_height\": -25}.",
            McpS.Obj(new[] { "size" }, ("size", McpS.Int("Map width = height in metres (1000-8000).", 1000, 8000)), ("base_height", McpS.Num("Starting terrain height in metres (-100..300, default 20).", -100, 300, 20))),
            "edit destructive", a =>
            {
                int size = a.Int("size"); float b = a.F("base_height", 20);
                if (size < 1000 || size > 8000) throw new McpArgException("size must be 1000-8000 m");
                NewMap(size, Math.Clamp(b, -100f, 300f));
                return McpResult.Of(new JsonObject { ["ok"] = true, ["size"] = _heightSize, ["base_height"] = b, ["file"] = MapFile, ["note"] = "Not saved yet: use map_save with a path." });
            });
        tNew.Confirm = a => !McpMapOpen ? null : $"Create a new empty {a.Int("size")} m map. The open map is closed and unsaved changes are lost.";

        var tOpen = McpReg("map_open", "map", "Open map",
            "Open a .map file (replaces the open map; unsaved changes are lost). Takes 5-60 s depending on the map; may return a job (use job_wait). Example: {\"path\": \"C:/maps/island.map\"}.",
            McpS.Obj(new[] { "path" }, ("path", McpS.Str("Full path of the .map file."))), "edit destructive", async (ctx, a) =>
            {
                string path = a.Str("path");
                try { path = Path.GetFullPath(path); } catch { throw new McpArgException("not a valid path: " + path); }
                if (!File.Exists(path)) throw new McpArgException("file not found: " + path);
                ctx.Report(-1, "loading " + Path.GetFileName(path));
                ctx.Poll = () => _pwPromptLayer?.Visible == true ? (-1f, "waiting: the editor window asks the user for this map's password") : (-1f, "loading " + Path.GetFileName(path));
                try { await ReloadMapAsync(path); } finally { ctx.Poll = null; }
                if (_world == null || !string.Equals(MapFile, path, StringComparison.OrdinalIgnoreCase)) return McpResult.Err("The map did not open (see get_log). If it has a password the user must type it in the editor.");
                var o = McpMapInfo(true); o["opened"] = path;
                return McpResult.Of(o);
            });
        tOpen.Confirm = a => !McpMapOpen ? null : $"Open the map {a.Str("path")}. The open map is closed and unsaved changes are lost.";

        McpRegSync("map_save", "map", "Save map",
            "Save the map. With path: writes that file (adds .map; refuses to overwrite an existing file unless overwrite is true) and continues editing it. " +
            "Without path: same as File ▸ Save (writes <current name>_edited.map next to the current file). Example: {\"path\": \"C:/maps/my_island.map\"}.",
            McpS.Obj(("path", McpS.Str("Full path of the .map file to write.")), ("overwrite", McpS.Bool("Overwrite an existing file (default false).", false))), "edit map", a =>
            {
                if (_coopClient) throw new McpArgException("Only the co-op host saves the shared map.");
                string path = a.Opt("path");
                if (string.IsNullOrWhiteSpace(path))
                {
                    if (string.IsNullOrEmpty(MapFile)) throw new McpArgException("This map has no file yet: give a path.");
                    path = EditedMapPath();
                    if (!SaveTo(path)) return McpResult.Err("Save failed (see get_log).");
                    UnsavedSaved();
                    return McpResult.Of(new JsonObject { ["saved"] = path, ["note"] = "File ▸ Save style: the current file name with _edited." });
                }
                try { path = Path.GetFullPath(path); } catch { throw new McpArgException("not a valid path: " + path); }
                if (!path.EndsWith(".map", StringComparison.OrdinalIgnoreCase)) path += ".map";
                if (File.Exists(path) && !a.Bool("overwrite", false)) throw new McpArgException($"{path} exists. Pass overwrite: true to replace it, or pick another name.");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                if (!SaveTo(path)) return McpResult.Err("Save failed (see get_log).");
                MapFile = path; RecordRecent(path); UnsavedSaved();
                return McpResult.Of(new JsonObject { ["saved"] = path, ["bytes"] = new FileInfo(path).Length });
            });

        McpRegSync("map_info", "map", "Map information",
            "Everything about the open map: size, terrain resolutions, height range and land share, grid (cells and cell size), prefab count and most used prefabs, " +
            "monuments (name, position, grid cell), paths (name, type, nodes, length), file. Set details false for a short answer.",
            McpS.Obj(("details", McpS.Bool("Include the prefab breakdown, monuments and paths (default true).", true))), "map", a => McpResult.Of(McpMapInfo(a.Bool("details", true))));

        McpRegSync("map_statistics", "map", "Map statistics",
            "The editor's Map Statistics text (prefab counts by category, entities, paths, terrain layer coverage).",
            McpS.Obj(), "map", a => McpResult.Text(BuildStatsText()));

        McpRegSync("grid_convert", "map", "Grid / coordinates",
            "Convert between map grid cells and coordinates. The grid is the in-game map grid: columns A, B, … AA from west to east, rows 0, 1, … from north to south, " +
            "cell size ≈146 m (size / floor(size / 146.3)). Give cell (e.g. \"D7\") → centre x/z and bounds; or x, z → cell name and ground height.",
            McpS.Obj(("cell", McpS.Str("Grid cell like \"D7\".")), ("x", McpS.Num("x in metres")), ("z", McpS.Num("z in metres"))), "map", a =>
            {
                int cells = GameGridCells(_heightSize); float cm = GameGridCellM(_heightSize);
                var o = new JsonObject { ["cells_per_side"] = cells, ["cell_m"] = cm };
                if (a.Has("cell"))
                {
                    if (!ParseGridCell(a.Str("cell"), out var c, out var err)) throw new McpArgException(err);
                    float ux = c.X, uz = -c.Y;
                    o["cell"] = a.Str("cell").Trim().ToUpperInvariant(); o["x"] = R2(ux); o["z"] = R2(uz);
                    o["x0"] = R2(ux - cm / 2); o["x1"] = R2(ux + cm / 2); o["z0"] = R2(uz - cm / 2); o["z1"] = R2(uz + cm / 2);
                    o["ground_y"] = R2(McpGroundY(ux, uz));
                }
                else
                {
                    float ux = a.F("x"), uz = a.F("z"); McpInMap(ux, uz);
                    o["cell"] = McpGrid(ux, uz); o["x"] = ux; o["z"] = uz; o["ground_y"] = R2(McpGroundY(ux, uz));
                }
                return McpResult.Of(o);
            });

        McpRegSync("undo", "map", "Undo",
            "Undo the last command(s). Every assistant command is one undo step (labelled \"AI: <tool>\"), the same history as Edit ▸ Undo. Example: {\"steps\": 1}.",
            McpS.Obj(("steps", McpS.Int("How many steps (1-50, default 1).", 1, 50, 1))), "edit map", a =>
            {
                int n = Math.Clamp(a.Int("steps", 1), 1, 50), done = 0;
                var labels = new JsonArray();
                for (; done < n && _undoTop > 0; done++) { labels.Add((JsonNode)_undoStack[_undoTop - 1].Label); Undo(); }
                return McpResult.Of(new JsonObject { ["undone"] = done, ["labels"] = labels, ["undo_depth"] = _undoTop, ["redo_available"] = _undoStack.Count - _undoTop });
            });
        McpRegSync("redo", "map", "Redo", "Redo undone command(s). Example: {\"steps\": 1}.",
            McpS.Obj(("steps", McpS.Int("How many steps (1-50, default 1).", 1, 50, 1))), "edit map", a =>
            {
                int n = Math.Clamp(a.Int("steps", 1), 1, 50), done = 0;
                var labels = new JsonArray();
                for (; done < n && _undoTop < _undoStack.Count; done++) { labels.Add((JsonNode)_undoStack[_undoTop].Label); Redo(); }
                return McpResult.Of(new JsonObject { ["redone"] = done, ["labels"] = labels, ["undo_depth"] = _undoTop });
            });
        McpRegSync("undo_history", "map", "Undo history", "The undo history (oldest first) and the current position.",
            McpS.Obj(), "", a => McpResult.Of(new JsonObject
            {
                ["steps"] = McpJArr(_undoStack.Select((op, i) => $"{i + 1}. {op.Label}{(i >= _undoTop ? " (undone)" : "")}")),
                ["undo_depth"] = _undoTop,
            }));

        McpRegSync("get_log", "map", "Editor log",
            "Recent lines of the editor's log (Help ▸ Console): what commands did, warnings and errors. Example: {\"lines\": 50, \"level\": \"warning\"}.",
            McpS.Obj(("lines", McpS.Int("How many lines (1-500, default 60).", 1, 500, 60)), ("level", McpS.Str("Minimum level.", "info", "info", "notice", "warning", "error")), ("contains", McpS.Str("Only lines containing this text."))), "", a =>
            {
                DrainLog();
                int lvl = a.Str("level", "info") switch { "notice" => 1, "warning" => 2, "error" => 3, _ => 0 };
                string f = a.Opt("contains");
                var sel = _log.Where(e => e.Level >= lvl && (f == null || e.Text.Contains(f, StringComparison.OrdinalIgnoreCase))).TakeLast(Math.Clamp(a.Int("lines", 60), 1, 500));
                return McpResult.Text(string.Join("\n", sel.Select(e => $"{e.Time} {e.Text}")));
            });

        // ---------------- procedural generation
        McpRegSync("procgen_settings", "procgen", "Generator settings",
            "List the procedural generator's settings (the Tools ▸ Generation ▸ New Procedural Map window): key, label, type, current value, default, range, tip. " +
            "Pass any of them to procgen_generate. Useful ones: map.size, map.seed, wc.tier0/1/2 (monument tiers), wc.biome.* (biome shares), wc.mainroads / sideroads / trails / rivers / powerlines / aboverails / belowrails, " +
            "wc.prefabblacklist / wc.prefabwhitelist, island.multi (several islands), island.max, island.rails / island.roads (rails / ring road only on the N largest islands, 1-4), mon.nodouble (no duplicate monuments), terrain.edgefade, cp.enabled (custom prefab placement). " +
            "Filter by part of a key or label. Example: {\"filter\": \"island\"}.",
            McpS.Obj(("filter", McpS.Str("Part of a key, label or tab name."))), "", a =>
            {
                if (_genValues.Count == 0) LoadGenSettings();
                string f = a.Opt("filter");
                var arr = new JsonArray();
                foreach (var (tab, fields) in GenTabs)
                    foreach (var fd in fields)
                    {
                        if (f != null && !(fd.Key + " " + fd.Label + " " + tab).Contains(f, StringComparison.OrdinalIgnoreCase)) continue;
                        var o = new JsonObject { ["key"] = fd.Key, ["tab"] = tab, ["label"] = fd.Label, ["type"] = fd.Kind.ToString().ToLowerInvariant(), ["value"] = GenS(fd.Key), ["default"] = fd.Def };
                        if ((fd.Kind == GenKind.Int || fd.Kind == GenKind.Float) && !fd.Unbounded && fd.Max > fd.Min) { o["min"] = fd.Min; o["max"] = fd.Max; }
                        if (!string.IsNullOrEmpty(fd.Tip)) o["tip"] = fd.Tip;
                        arr.Add(o);
                    }
                return McpResult.Of(new JsonObject { ["settings"] = arr, ["count"] = arr.Count, ["note"] = "Values are text: numbers as \"0.3\", booleans as \"true\"/\"false\". cp.list holds the custom-prefab rules as JSON." });
            });

        var tGen = McpReg("procgen_generate", "procgen", "Generate procedural map",
            "Generate a complete map with Rust's own world generator (terrain, biomes, textures, topology, monuments, roads, rivers, rails, power lines, decor) and open it. " +
            "Replaces the open map. Takes ~20 s for 2000 m, ~80 s for 4000 m: returns a job (job_wait). settings = generator keys from procgen_settings (they are also saved as the generator window's settings). " +
            "Example: {\"size\": 3000, \"seed\": 12345, \"settings\": {\"island.multi\": \"true\", \"island.max\": \"3\", \"wc.rivers\": \"true\"}}.",
            McpS.Obj(new[] { "size" }, ("size", McpS.Int("Map size in metres (1000-6000).", 1000, 6000)), ("seed", McpS.Int("Seed (1-2147483647); 0 or missing = random.", 0, 2147483647, 0)),
                ("settings", McpS.AnyMap("Generator settings as {key: value}; see procgen_settings."))), "edit destructive", async (ctx, a) =>
            {
                if (_genValues.Count == 0) LoadGenSettings();
                int size = a.Int("size"); if (size < 1000 || size > 6000) throw new McpArgException("size must be 1000-6000 m");
                var set = a.Obj("settings");
                if (set != null)
                    foreach (var kv in set)
                    {
                        if (!_genValues.ContainsKey(kv.Key) && !GenKeepKey(kv.Key)) throw new McpArgException($"Unknown generator setting '{kv.Key}' (see procgen_settings).");
                        string v = kv.Value is JsonValue jv && jv.TryGetValue(out string s) ? s : kv.Value?.ToJsonString() ?? "";
                        if (v == "True" || v == "False") v = v.ToLowerInvariant();
                        _genValues[kv.Key] = v;
                    }
                _genValues["map.size"] = size.ToString();
                _genValues["map.seed"] = a.Int("seed", 0).ToString();
                SaveGenSettings();
                if (_genPanel != null) RebuildGenPanel();
                ctx.Poll = () => { var s = _genLastStatus ?? ""; int i = s.IndexOf('%'); int j = s.LastIndexOf(' ', Math.Max(0, i)); float p = i > 0 && int.TryParse(s.Substring(j + 1, i - j - 1), out int pc) ? pc / 100f : -1f; return (p, s); };
                var before = _world;
                await RunProcGen();
                ctx.Poll = null;
                DrainLog();   // the status line is overwritten by late progress / extras: read the generator's own log line
                string st = _log.Skip(Math.Max(0, _log.Count - 600)).Select(e => e.Text).LastOrDefault(t => t.Contains("[procgen] Generated in") || t.Contains("[procgen] Generation failed") || t.Contains("[procgen] Generation cancelled") || t.Contains("[procgen] Set the Rust client folder")) ?? _genLastStatus ?? "";
                st = st.Replace("[procgen] ", "");
                if (!McpMapOpen || ReferenceEquals(_world, before) || LoadCancelled || !st.StartsWith("Generated")) return McpResult.Err("Generation did not finish: " + st);
                var o = McpMapInfo(true); o["generator"] = st;
                return McpResult.Of(o);
            });
        tGen.Confirm = a => !McpMapOpen ? null : $"Generate a new {a.Int("size")} m procedural map. The open map is closed and unsaved changes are lost.";
        McpToolsSteps();   // McpToolsSteps.cs: generator steps on the open map
    }

    JsonObject McpMapInfo(bool details)
    {
        if (!McpMapOpen) return new JsonObject { ["map_open"] = false };
        int res = _heightRes;
        double mn = double.MaxValue, mx = double.MinValue, sum = 0; long n = 0, land = 0;
        for (int i = 0; i < res; i += 4) for (int j = 0; j < res; j += 4) { double h = YOff + _heightRaw[i * res + j] / 32766.0 * MaxH; mn = Math.Min(mn, h); mx = Math.Max(mx, h); sum += h; n++; if (h > 0) land++; }
        var live = instances.Where(InstAlive).ToList();
        var o = new JsonObject
        {
            ["file"] = MapFile,
            ["size_m"] = _heightSize,
            ["coordinates"] = "x east, z north, y up; origin at the map centre; x and z from " + (-_heightSize / 2) + " to " + (_heightSize / 2),
            ["sea_level"] = 0,
            ["height"] = new JsonObject { ["min"] = R2(mn), ["max"] = R2(mx), ["mean"] = R2(sum / Math.Max(1, n)), ["land_share"] = Math.Round(land / (double)Math.Max(1, n), 3) },
            ["resolution"] = new JsonObject { ["heightmap"] = res, ["splat"] = _splatRes, ["biome"] = _biomeRes, ["alpha"] = _alphaRes, ["topology"] = _topoRes },
            ["grid"] = new JsonObject { ["cells_per_side"] = GameGridCells(_heightSize), ["cell_m"] = GameGridCellM(_heightSize), ["first"] = "A0 (north-west)", ["last"] = RmGridName(GameGridCells(_heightSize) - 1, GameGridCells(_heightSize) - 1) + " (south-east)" },
            ["prefab_count"] = live.Count,
            ["path_count"] = _world.paths?.Count ?? 0,
            ["undo_depth"] = _undoTop,
        };
        if (!details) return o;
        o["top_prefabs"] = McpJArr(live.GroupBy(i => InstPath(i) ?? "?").OrderByDescending(g => g.Count()).Take(20).Select(g => (JsonNode)new JsonObject { ["path"] = g.Key, ["count"] = g.Count() }));
        ScanMonuments();
        o["monuments"] = McpJArr(_monEntries.Where(MonEntryLive).Select(e =>
        {
            var p = e.Ins.Node.GlobalPosition;
            return (JsonNode)new JsonObject { ["id"] = NetIdOf(e.Ins), ["name"] = MonEntryName(e.Ins), ["path"] = InstPath(e.Ins), ["x"] = R2(p.X), ["z"] = R2(-p.Z), ["grid"] = McpGrid(p.X, -p.Z), ["marker"] = e.Marker };
        }));
        o["paths"] = McpJArr(_pathVizes.Where(pv => pv.Data?.nodes != null).Select(pv => (JsonNode)McpPathJson(pv, false)));
        return o;
    }
}
