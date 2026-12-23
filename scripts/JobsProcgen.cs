extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using RustBuild.Core;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Job type "procgen": a procedural map with every setting of Tools ▸ Generation ▸ New Procedural Map (the generator window's
// tabs, step parameters, disabled steps, custom prefab rules, heightmap image) → .map. The job's settings never touch the
// generator window's saved settings. The passes after the generator (bridges, road ends, floating rocks, final check, cargo
// path, custom prefabs, double check) work on the opened map: the job boots the editor and saves the finished map. With
// "finish": false and none of the last three it runs without the editor (generator only).
public partial class Main
{
    static readonly string[] JobCpBiomes = { "arid", "temperate", "tundra", "arctic", "jungle" };
    static readonly string[] JobCpRot = { "random", "fixed", "steps90" };
    static readonly string[] JobCpTerrain = { "leave", "flatten", "prefab" };

    // generator settings handled by their own job fields
    static readonly string[] JobGenOwnKeys = { "map.size", "map.seed", "hm.path", "cp.list" };

    static JF JobGenField(GenField g, string tab)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        bool range = g.Max > g.Min;
        JF f = g.Kind switch
        {
            GenKind.Bool => JBool(g.Key, g.Label, g.Def == "true"),
            GenKind.Int => JInt(g.Key, g.Label, long.TryParse(g.Def, out var l) ? l : 0, range ? g.Min : null, range ? g.Max : null),
            GenKind.Float => JNum(g.Key, g.Label, double.TryParse(g.Def, System.Globalization.NumberStyles.Float, inv, out var d) ? d : 0, range ? g.Min : null, range ? g.Max : null, g.Step),
            _ => JStr(g.Key, g.Label, g.Def ?? ""),
        };
        f.Tip = g.Tip; f.Group = tab; f.Unbounded = g.Unbounded;
        if (g.Kind == GenKind.Int || g.Kind == GenKind.Float) f.Step = g.Step;
        return f;
    }

    static JF[] _jobGenSettings, _jobStepParams;
    static JF[] JobGenSettings() => _jobGenSettings ??= GenTabs.SelectMany(t => t.fields.Where(g => !JobGenOwnKeys.Contains(g.Key)).Select(g => JobGenField(g, t.tab))).ToArray();

    static List<WGen.PipelineEntry> _jobPipeline;
    static List<WGen.PipelineEntry> JobPipeline() { try { return _jobPipeline ??= WGen.WorldSetupPipeline.LoadEmbedded(); } catch { return new List<WGen.PipelineEntry>(); } }

    static JF[] JobStepParams()
    {
        if (_jobStepParams != null) return _jobStepParams;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var l = new List<JF>();
        var pipe = JobPipeline();
        for (int i = 0; i < pipe.Count; i++)
            foreach (var (path, def) in WGen.StepParams.Flatten(pipe[i].Parameters))
            {
                if (path == "Description") continue;
                string key = $"{i}.{path}", grp = $"{i}. {pipe[i].Description}";
                l.Add(def switch
                {
                    bool b => JBool(key, path, b, null, grp),
                    long n => JInt(key, path, n, null, null, null, grp, true),
                    double d => JNum(key, path, d, null, null, 0.001, null, grp, true),
                    _ => JStr(key, path, def?.ToString() ?? "", null, grp),
                });
            }
        return _jobStepParams = l.ToArray();
    }

    static JF[] JobCpFields() => new[]
    {
        JFile("file", "Custom prefab (.prefab)", new[] { ".prefab" }, "A custom prefab file (custom prefab library or anywhere), or embedded base64.", required: true),
        JBool("on", "Use this rule", true),
        JInt("count", "Count", 3, 0, 1000, "Copies to place (in total, or per island with per_island)."),
        JBool("per_island", "Per island", false, "Multi Island: count copies on every island (else in total, dealt out by island area)."),
        JNum("spacing", "Spacing between copies (m)", 150, 0, 4000, 1, unbounded: true),
        JNum("clearance", "Clearance from other prefabs (m)", 10, 0, 500, 1, unbounded: true),
        JNum("padding", "Padding around the footprint (m)", 4, 0, 100, 0.5, unbounded: true),
        new JF { Key = "biomes", Label = "Allowed biomes", Kind = JK.Flags, Flags = JobCpBiomes, Def = 0, Tip = "List of arid, temperate, tundra, arctic, jungle (or a bit mask); empty / 0 = any." },
        JNum("min_height", "Lowest ground (m)", 2, -500, 1000, 0.5, unbounded: true),
        JNum("max_height", "Highest ground (m)", 150, -500, 1000, 0.5, unbounded: true),
        JNum("max_slope", "Steepest slope (°)", 12, 0, 90, 0.5),
        new JF { Key = "topology_any", Label = "Required topology (any of)", Kind = JK.Flags, Flags = TopologyLayerNames, Def = 0, Tip = "Topology layer names; empty / 0 = any." },
        new JF { Key = "topology_not", Label = "Excluded topology", Kind = JK.Flags, Flags = TopologyLayerNames, Def = new CpRule().TopoNot, Tip = "Default: Ocean, Monument, Road, Swamp, River, Lake, Rail, Building, Cliff." },
        JBool("allow_water", "Allow on water", false),
        JEnum("rotation", "Rotation", "random", JobCpRot, "random, fixed (yaw below) or steps90 (random 90° steps)."),
        JNum("yaw", "Yaw for fixed rotation (°)", 0, -360, 360, 1),
        JEnum("terrain", "Terrain under it", "flatten", JobCpTerrain, "leave, flatten, or prefab (the prefab's own captured terrain, else flatten)."),
        JBool("map_height", "Stamp captured height (terrain prefab)", true), JBool("map_splat", "Stamp captured splat", true), JBool("map_biome", "Stamp captured biome", true),
        JBool("map_alpha", "Stamp captured alpha", true), JBool("map_topology", "Stamp captured topology", true),
        JEnum("height_blend", "Captured height blend", "replace", JobCpHBlend), JEnum("topology_blend", "Captured topology blend", "replace", JobCpTBlend),
        JNum("falloff", "Edge falloff (m, -1 = the file's own)", -1, -1, 200, 0.5, unbounded: true),
        new JF { Key = "member_stamps", Label = "Prefabs' own terrain stamps", Kind = JK.Flags, Flags = JobCpStamps, Def = 0, Tip = "height, splat, biome, alpha, topology, water: run the terrain stamps its prefabs carry (monuments); empty = off." },
        JNum("height_offset", "Height offset (m)", 0, -200, 200, 0.05, unbounded: true),
    };
    static readonly string[] JobCpHBlend = { "replace", "raise", "lower" }, JobCpTBlend = { "replace", "add" }, JobCpStamps = { "height", "splat", "biome", "alpha", "topology", "water" };

    JobDef JobProcgenDef()
    {
        var settings = new JF { Key = "settings", Label = "Generator settings", Kind = JK.Map, Sub = JobGenSettings(), MapAllow = k => k.StartsWith("step."), Group = "Settings",
            Tip = "Any setting of the generator window by its key (Map, World, Multi Island, Terrain, Roads, Rails, Rivers, Monuments, Underground, Underwater Labs, Power, Heightmap, Cargo, Text, Custom Prefabs, Double Check tabs). Missing keys keep their defaults." };
        var fields = new JF[]
        {
            JInt("size", "Map size (m)", 3000, 1000, 6000, "1000 – 6000 m.", "Map"),
            JInt("seed", "Seed", 1337, 0, 2147483647, "0 = random (the seed used is reported in the result).", "Map"),
            JBool("find_land_seed", "Find a seed with land", false, "Try random seeds (height map only, fast) until one reaches settings.map.minland % land; small maps are often open ocean otherwise.", "Map"),
            JStr("preset", "Start from preset", "", "Name of a saved generator preset (New Procedural Map ▸ Preset) to start from; empty = defaults.", "Map"),
            JBool("use_editor_settings", "Start from the generator window's settings", false, "Start from the settings last used in the generator window instead of the defaults.", "Map"),
            JBool("finish", "Finish the map like the window", true, "After the generator open the map and run the same last steps as the New Procedural Map window: bridges, road ends, spawn beaches, floating rocks, final check. Off = the bare generator: quicker, no editor needed.", "Map"),
            settings,
            JFile("heightmap", "Heightmap image", new[] { ".png", ".jpg", ".jpeg" }, "Replaces the generated height map (same as settings hm.path); the Heightmap tab settings convert it.", "Heightmap"),
            new JF { Key = "custom_prefabs", Label = "Custom prefabs to place", Kind = JK.ObjArr, Sub = JobCpFields(), Group = "Custom Prefabs", Tip = "Rules of the Custom Prefabs window (Tools ▸ Generation). Placing them needs settings cp.enabled (turned on automatically when this list is not empty)." },
            new JF { Key = "step_params", Label = "Step parameters", Kind = JK.Map, Sub = JobStepParams(), MapAllow = k => System.Text.RegularExpressions.Regex.IsMatch(k, @"^\d+\..+"), Group = "Step parameters",
                Tip = "Per-step parameter overrides as \"<step index>.<parameter path>\" (the Step Parameters tab), e.g. \"21.MinDistanceSameType\"." },
            new JF { Key = "disabled_steps", Label = "Steps to skip", Kind = JK.IntArr, Def = new JsonArray(), Group = "Steps", Tip = "Generation step indices to switch off (the Included Steps tab): " + string.Join(", ", JobPipeline().Select((p, i) => $"{i} {p.Description}")) },
        };
        return new JobDef
        {
            Type = "procgen", Title = "Procedural map", OutExt = ".map", Fields = fields,
            Desc = "Generates a procedural map with Rust's world generator and every setting of the generator window; writes a .map.",
            Need = st => JobProcgenExtras(st, fields) ? JobNeedEditor : JobNeedNone,
            Run = JobProcgenRun,
            Check = (m, st) => st["preset"] is JsonNode p && p.ToString().Length > 0 && !File.Exists(GenPresetFile(p.ToString())) ? $"no generator preset named '{p}'" : null,
            Sample = new JsonObject { ["type"] = "procgen", ["output"] = "island.map", ["size"] = 2000, ["seed"] = 12345, ["settings"] = new JsonObject { ["wc.rivers"] = true, ["terrain.edgefade"] = 200 } },
        };
    }

    static bool JobGenBool(JsonObject st, string key, JF[] fields)
    {
        if (st["settings"] is JsonObject s && s[key] is JsonValue v) return v.TryGetValue(out bool b) ? b : v.ToString() == "true";
        if (key == "cp.enabled" && st["custom_prefabs"] is JsonArray a && a.Count > 0) return true;
        return JobGenSettings().FirstOrDefault(f => f.Key == key)?.Def is JsonValue d && d.TryGetValue(out bool db) && db;
    }
    static bool JobProcgenExtras(JsonObject st, JF[] fields) => JobBoolV(st, fields, "finish") || JobGenBool(st, "cargo.on", fields) || JobGenBool(st, "cp.enabled", fields) || JobGenBool(st, "dc.enabled", fields);

    static string JobGenText(JsonNode v)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue(out bool b)) return b ? "true" : "false";
            if (jv.TryGetValue(out long l)) return l.ToString(inv);
            if (jv.TryGetValue(out double d)) return d.ToString("0.######", inv);
            if (jv.TryGetValue(out string s)) return s;
        }
        return v?.ToJsonString() ?? "";
    }

    /// <summary>The job's generator values (defaults / preset / window settings, then the job) as the generator window stores them.</summary>
    Dictionary<string, string> JobGenValues(JobCtx ctx, JsonObject st, JF[] fields)
    {
        Dictionary<string, string> start = null;
        if (JobBoolV(st, fields, "use_editor_settings"))
            try { if (File.Exists(GenSettingsPath)) start = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(GenSettingsPath)); } catch { }
        string preset = JobStrV(st, fields, "preset");
        if (preset.Length > 0)
            try { start = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(GenPresetFile(preset))); }
            catch (Exception e) { throw new JobException(Cli.ExitInput, $"preset '{preset}': {e.Message}"); }
        GenSetValues(start);
        var v = GenCurrentValues();
        v["map.size"] = JobIntV(st, fields, "size", 3000).ToString();
        v["map.seed"] = JobIntV(st, fields, "seed", 1337).ToString();
        if (st["settings"] is JsonObject s) foreach (var kv in s) v[kv.Key] = JobGenText(kv.Value);
        if (st["heightmap"] != null) v["hm.path"] = JobFile(ctx, st["heightmap"], "heightmap", new[] { ".png", ".jpg", ".jpeg" });
        else if (v.TryGetValue("hm.path", out var hp) && hp.Trim().Length > 0)
        {
            string abs = JobAbs(ctx, hp, ctx.BaseDir);
            if (!File.Exists(abs)) throw new JobException(Cli.ExitInput, "heightmap image not found: " + abs);
            v["hm.path"] = abs;
        }
        if (st["custom_prefabs"] is JsonArray cps)
        {
            var cf = JobCpFields(); var rules = new List<CpRule>();
            foreach (var n in cps.OfType<JsonObject>())
                rules.Add(new CpRule
                {
                    File = JobFile(ctx, n["file"], "custom prefab", new[] { ".prefab" }), On = JobBoolV(n, cf, "on"), Count = (int)JobIntV(n, cf, "count", 3), PerIsland = JobBoolV(n, cf, "per_island"),
                    Spacing = (float)JobNumV(n, cf, "spacing", 150), Clearance = (float)JobNumV(n, cf, "clearance", 10), Padding = (float)JobNumV(n, cf, "padding", 4),
                    Biomes = (int)JobIntV(n, cf, "biomes"), MinH = (float)JobNumV(n, cf, "min_height", 2), MaxH = (float)JobNumV(n, cf, "max_height", 150), MaxSlope = (float)JobNumV(n, cf, "max_slope", 12),
                    TopoAny = (int)JobIntV(n, cf, "topology_any"), TopoNot = (int)JobIntV(n, cf, "topology_not", new CpRule().TopoNot), AllowWater = JobBoolV(n, cf, "allow_water"),
                    Rotation = Array.IndexOf(JobCpRot, JobStrV(n, cf, "rotation")) is int r && r >= 0 ? r : 0, Yaw = (float)JobNumV(n, cf, "yaw"),
                    Terrain = Array.IndexOf(JobCpTerrain, JobStrV(n, cf, "terrain")) is int t && t >= 0 ? t : 1,
                    MapHeight = JobBoolV(n, cf, "map_height"), MapSplat = JobBoolV(n, cf, "map_splat"), MapBiome = JobBoolV(n, cf, "map_biome"), MapAlpha = JobBoolV(n, cf, "map_alpha"), MapTopo = JobBoolV(n, cf, "map_topology"),
                    HeightMode = Math.Max(0, Array.IndexOf(JobCpHBlend, JobStrV(n, cf, "height_blend"))), TopoMode = Math.Max(0, Array.IndexOf(JobCpTBlend, JobStrV(n, cf, "topology_blend"))),
                    Falloff = (float)JobNumV(n, cf, "falloff", -1), MemberStamps = (int)JobIntV(n, cf, "member_stamps"), HeightOffset = (float)JobNumV(n, cf, "height_offset"),
                });
            v["cp.list"] = System.Text.Json.JsonSerializer.Serialize(rules);
            if (rules.Count > 0 && !(st["settings"] is JsonObject s2 && s2.ContainsKey("cp.enabled"))) v["cp.enabled"] = "true";
        }
        if (st["step_params"] is JsonObject sp) foreach (var kv in sp) v["step." + kv.Key] = JobGenText(kv.Value);
        if (st["disabled_steps"] is JsonArray ds) v["_disabled"] = string.Join(",", ds.Select(x => x.ToString()));
        return v;
    }

    async Task<JobResult> JobProcgenRun(JobCtx ctx, JsonObject st, string outPath)
    {
        var def = JobDefOf("procgen"); var fields = def.Fields;
        if (_genRunning) throw new JobException(Cli.ExitFailed, "the generator is busy");
        if (!GenSourceValid) throw new JobException(Cli.ExitInput, "the Rust client folder is not set or has no Bundles\\ or data\\content\\ folder (use --client <folder>)");
        string native = GenNativeDll(_serverRoot, ClientRoot);
        if (native == null) throw new JobException(Cli.ExitInput, RustNativeHint);
        var keep = GenCurrentValues();
        bool extras = JobProcgenExtras(st, fields);
        var res = new JobResult();
        try
        {
            GenSetValues(JobGenValues(ctx, st, fields));
            uint size = GenMapSize();
            uint seed = uint.TryParse(_genValues["map.seed"], out var sd) && sd != 0 ? sd : (uint)Random.Shared.Next(1, int.MaxValue);
            float genTo = extras ? 0.5f : 0.95f;
            string clientRoot = ClientRoot, cacheDir = GenCacheDir;
            if (JobBoolV(st, fields, "find_land_seed"))
            {
                float min = GenF("map.minland", 10f) / 100f;
                ctx.Report(0f, $"looking for a seed with {min * 100:0.#} % land");
                var c0 = BuildGenConfig(size, seed);
                var r = await Task.Run(() => { WGen.RustNativeLoader.DllPath = native; return WGen.WorldGenerator.FindLandSeed(c0, min, 2000, new Random(), () => ctx.Cancelled); });
                ctx.Check();
                seed = r.seed;
                ctx.Log($"seed {r.seed}: {r.land * 100:0.0} % land ({r.tries} seeds tried)");
                res.Info["land_pct"] = Math.Round(r.land * 100, 1);
            }
            var cfg = BuildGenConfig(size, seed);
            cfg.Cancel = ctx.Ct;
            _genRunning = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ctx.Report(0.01f, $"generating {size} m, seed {seed}");
            GD.Print($"[job] procgen {size} m seed {seed} extras={extras}");
            RustBuild.MapIO.WorldData data;
            try
            {
                data = await Task.Run(() =>
                {
                    WGen.RustNativeLoader.DllPath = native;
                    return WGen.WorldGenerator.Generate(cfg, GenSource(clientRoot, cacheDir, "procgen"), (step, frac) => ctx.Report(0.01f + frac * (genTo - 0.01f), step));
                });
            }
            finally { _genRunning = false; }
            ctx.Check();
            _genWarm = true;
            outPath ??= Path.Combine(ctx.OutDir, GenMapFileName(size, seed));
            Directory.CreateDirectory(Path.GetDirectoryName(outPath));
            RustBuild.MapIO.WorldFile.Save(outPath, data);
            WGen.WorldGenerator.ReleaseScene();
            var rep = WGen.WorldGenerator.LastReport;
            int failed = rep?.Steps.Count(s => s.Status == "failed") ?? 0;
            if (rep != null) foreach (var s in rep.Steps.Where(s => s.Status == "failed")) ctx.Log($"generator step #{s.Index} {s.Description} failed: {s.Error}", "warning");
            res.Info["seed"] = seed; res.Info["size"] = size;
            res.Info["prefabs"] = data.prefabs?.Count ?? 0; res.Info["paths"] = data.paths?.Count ?? 0;
            if (failed > 0) res.Info["failed_steps"] = failed;
            if (rep?.Islands != null && rep.Islands.Count > 1) res.Info["islands"] = rep.Islands.Count;
            ctx.Log($"generated in {sw.Elapsed.TotalSeconds:F0} s: {data.prefabs?.Count ?? 0} prefabs, {data.paths?.Count ?? 0} paths{GenLandNote(data)}");
            data = null;
            if (extras)
            {
                if (_world == null && !_cliBooted && !ctx.InEditor) throw new JobException(Cli.ExitFailed, "the editor is not running");
                await JobOpenMap(ctx, outPath, 0.5f, 0.8f);
                ctx.Report(0.8f, "finishing the map");
                ctx.PollSource = () => JobPollEditor(0.8f, 0.97f);
                string ex = await GenRunExtras(true, true, true, "procedural extras");
                ctx.PollSource = null;
                ctx.Check();
                if (ex.Length > 0) { ctx.Log(ex); res.Info["extras"] = ex; }
                ctx.Report(0.97f, "saving");
                if (!SaveTo(outPath)) throw new JobException(Cli.ExitFailed, "saving the map failed (see the log)");
                MapFile = outPath;
                res.Info["prefabs"] = PmExistingPrefabs().Count; res.Info["paths"] = _world.paths.Count;   // as saved
            }
        }
        finally { _genRunning = false; GenSetValues(keep); }
        res.Path = outPath;
        return res;
    }
}
