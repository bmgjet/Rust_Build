extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using WGen = wg::RustWorldGen;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// AI assistant tools (Mcp.cs): Rust's own world-setup steps on the OPEN map (Tools ▸ Generation ▸ Rerun Generation Steps,
// ProcManager.cs) and the underground rail builder (UndergroundRailRebuild.cs). Settings given here only count for the run:
// the generator window's own values are put back. Buildings already on the map become keep-out areas (KeepOut), and new roads,
// rails and power lines join the paths that are there.
public partial class Main
{
    List<WGen.KeepOutArea> _mcpKeepOuts; bool _mcpJoinPaths; HashSet<string> _mcpOnlyPaths;
    void McpStepsConfig(WGen.WorldGenConfig cfg)   // Hook (GenApplyP)
    {
        if (_mcpKeepOuts != null) cfg.KeepOuts.AddRange(_mcpKeepOuts);
        cfg.JoinExistingPaths = _mcpJoinPaths; cfg.OnlyPaths = _mcpOnlyPaths;
    }

    static string McpStepFolder(WGen.PipelineEntry e) => e.Parameters.TryGetValue("ResourceFolder", out var f) ? f as string : null;

    void McpSetGen(JsonObject set, Dictionary<string, string> old)
    {
        if (set == null) return;
        foreach (var kv in set) if (!_genValues.ContainsKey(kv.Key) && !GenKeepKey(kv.Key)) throw new McpArgException($"Unknown generator setting '{kv.Key}' (see procgen_settings).");
        foreach (var kv in set)
        {
            string v = kv.Value is JsonValue jv && jv.TryGetValue(out string s) ? s : kv.Value?.ToJsonString() ?? "";
            if (v is "True" or "False") v = v.ToLowerInvariant();
            old[kv.Key] = _genValues.TryGetValue(kv.Key, out var o) ? o : null;
            _genValues[kv.Key] = v;
        }
    }
    void McpRestoreGen(Dictionary<string, string> old) { foreach (var kv in old) if (kv.Value != null) _genValues[kv.Key] = kv.Value; else _genValues.Remove(kv.Key); }

    // The ground under everything built by hand (every prefab that is not the generator's own scenery and not a volume / marker):
    // 8 m cells, joined into rectangles.
    List<WGen.KeepOutArea> McpBuiltAreas(float margin)
    {
        const float C = 8f;
        float half = _heightSize / 2f; int n = (int)Math.Ceiling(_heightSize / C);
        var on = new bool[n, n];
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins);
            if (string.IsNullOrEmpty(p) || p.Contains("/autospawn/", StringComparison.OrdinalIgnoreCase) || p.Contains("volumes_and_triggers", StringComparison.OrdinalIgnoreCase)) continue;
            if (CvPrefabBox(p) is not Aabb b || b.Size.X > 500f || b.Size.Z > 500f) continue;
            var xf = ins.Node.GlobalTransform;
            float x0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, z1 = float.MinValue;
            for (int k = 0; k < 8; k++)   // Unity-local box -> Godot (z mirrored)
            {
                var q = xf * new Vector3((k & 1) == 0 ? b.Position.X : b.End.X, (k & 2) == 0 ? b.Position.Y : b.End.Y, -((k & 4) == 0 ? b.Position.Z : b.End.Z));
                x0 = Math.Min(x0, q.X); x1 = Math.Max(x1, q.X); z0 = Math.Min(z0, -q.Z); z1 = Math.Max(z1, -q.Z);
            }
            int i0 = Math.Max(0, (int)((x0 + half) / C)), i1 = Math.Min(n - 1, (int)((x1 + half) / C)), j0 = Math.Max(0, (int)((z0 + half) / C)), j1 = Math.Min(n - 1, (int)((z1 + half) / C));
            for (int i = i0; i <= i1; i++) for (int j = j0; j <= j1; j++) on[i, j] = true;
        }
        var res = new List<WGen.KeepOutArea>();
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                if (!on[i, j]) continue;
                int w = 1; while (i + w < n && on[i + w, j]) w++;
                int d = 1; for (bool ok = true; ok && j + d < n; ) { for (int k = 0; k < w && ok; k++) ok = on[i + k, j + d]; if (ok) d++; }
                for (int a = 0; a < w; a++) for (int c = 0; c < d; c++) on[i + a, j + c] = false;
                res.Add(McpKeepArea($"built {res.Count + 1}", (i + w / 2f) * C - half, (j + d / 2f) * C - half, w * C, d * C, 0f, margin));
            }
        return res;
    }

    static WGen.KeepOutArea McpKeepArea(string name, float x, float z, float w, float d, float yaw, float margin)
    {
        var a = new WGen.KeepOutArea { Name = name, Margin = margin };
        float s = Mathf.Sin(Mathf.DegToRad(yaw)), c = Mathf.Cos(Mathf.DegToRad(yaw));
        for (int k = 0; k < 4; k++)
        {
            float lx = (k == 0 || k == 3) ? -w / 2f : w / 2f, lz = k < 2 ? -d / 2f : d / 2f;
            a.X[k] = x + lx * c + lz * s; a.Z[k] = z - lx * s + lz * c;
        }
        return a;
    }

    void McpToolsSteps()   // Hook (McpToolsMap)
    {
        McpRegSync("procgen_steps", "procgen", "List generation steps",
            "The steps of Rust's own map generator in the order they run (index, type, what it does, prefab folder, count and spacing), and what each one already left on the open map. Run chosen ones on the open map with procgen_run_steps. Example: {}.",
            McpS.Obj(), "", a =>
            {
                var pipe = SbsPipe; var arr = new JsonArray();
                for (int i = 0; i < pipe.Count; i++)
                {
                    var e = pipe[i];
                    var o = new JsonObject { ["index"] = i, ["type"] = e.Type, ["description"] = e.Description, ["group"] = PmCategory(e.Type) };
                    if (McpStepFolder(e) is { Length: > 0 } f) o["folder"] = f;
                    foreach (var (k, name) in new[] { ("TargetCount", "count"), ("MinDistanceSameType", "spacing_same"), ("MinDistanceDifferentType", "spacing_other"), ("MinWorldSize", "min_map_size") })
                        if (e.Parameters.TryGetValue(k, out var v) && v != null) o[name] = JsonValue.Create(Convert.ToDouble(v));
                    if (!WGen.WorldGenerator.ComponentTypes.ContainsKey(e.Type)) o["available"] = false;
                    if (GeneratorRampsRocksStepState(i, null) is { } st) o["on_map"] = st.have;
                    arr.Add(o);
                }
                return McpResult.Of(new JsonObject { ["steps"] = arr, ["note"] = "count 0 = as many as fit. Layout steps make the paths; the Topology, Terrain and Texture steps after them work on every path of that kind, old ones too." });
            });

        McpReg("procgen_run_steps", "procgen", "Run generation steps on this map",
            "Run chosen steps of Rust's own generator on the OPEN map: monuments, ring rail, rail lines, train tunnels, roads to the monuments, power lines, cliffs, rocks, decor, road / rail / cliff / clutter topology. The map is kept; one undo step. " +
            "Everything built by hand is kept clear (keep_built), keep_out adds more areas. New roads, rails and power lines join the paths already there. settings (procgen_settings keys) only count for this run. " +
            "Useful: mon.nodouble, mon.every, mon.more.fishing(.count/.islands), mon.more.stables(.count/.islands), island.multi, island.max, island.rails, rail.grade.on, decor.density, wc.prefabblacklist. " +
            "Steps always run in pipeline order. The road / rail Terrain and Texture steps work on every path of that kind, also ones that were finished before: name the new ones in paths. " +
            "Returns a job (job_wait) with what was placed where. Example: {\"steps\": [17, 18, 21], \"seed\": 7, \"settings\": {\"mon.nodouble\": \"true\"}}.",
            McpS.Obj(new[] { "steps" },
                ("steps", McpS.Arr(McpS.Int("Step index from procgen_steps.", 0, 500), "Steps to run.", 1, 200)),
                ("seed", McpS.Int("Seed (default 1).", 1, 2147483647, 1)),
                ("settings", McpS.AnyMap("Generator settings for this run as {key: value}.")),
                ("keep_built", McpS.Bool("Keep the ground under hand-placed prefabs clear (default true).", true)),
                ("margin", McpS.Num("Free ground around keep-out areas (m, default 12).", 0, 200)),
                ("keep_out", McpS.Arr(McpS.Obj(new[] { "x", "z", "width", "depth" }, ("x", McpS.Num("Centre x (m).")), ("z", McpS.Num("Centre z (m).")), ("width", McpS.Num("Size along x (m).")), ("depth", McpS.Num("Size along z (m).")), ("yaw", McpS.Num("Turn clockwise (degrees).")), ("name", McpS.Str("Name in the report."))), "More areas nothing may be placed in.", 0, 5000)),
                ("join_paths", McpS.Bool("New roads, rails and power lines may end on paths already on the map (default true).", true)),
                ("paths", McpS.Arr(McpS.Str("Path name."), "Road / rail Terrain, Texture and Road Objects steps: work on these paths only (default: all).", 1, 5000)),
                ("rerun_rules", McpS.Bool("Like the editor window: skip path steps when the map has such paths, replace earlier rocks and decor (default false: every step runs and adds).", false))),
            "edit map", async (ctx, a) =>
            {
                var pipe = SbsPipe;
                var steps = (a.Arr("steps") ?? new JsonArray()).Select(v => (int)Convert.ToDouble(v.ToString(), System.Globalization.CultureInfo.InvariantCulture)).Distinct().OrderBy(i => i).ToList();
                foreach (int i in steps) if (i < 0 || i >= pipe.Count) throw new McpArgException($"There is no step {i} (0-{pipe.Count - 1}, see procgen_steps).");
                if (steps.Count == 0) throw new McpArgException("steps is empty");
                if (_genValues.Count == 0) LoadGenSettings();
                float margin = a.F("margin", 12f);
                var areas = a.Bool("keep_built", true) ? McpBuiltAreas(margin) : new List<WGen.KeepOutArea>();
                int built = areas.Count;
                if (a.Arr("keep_out", false) is { } ko)
                    foreach (var it in ko.OfType<JsonObject>().Select(j => new McpArgs(j)))
                        areas.Add(McpKeepArea(it.Str("name", $"area {areas.Count - built + 1}"), it.F("x"), it.F("z"), Math.Max(1f, it.F("width")), Math.Max(1f, it.F("depth")), it.F("yaw", 0f), margin));
                var only = a.Arr("paths", false)?.Select(v => v.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (only != null) foreach (string n in only) McpFindPath(n);
                var old = new Dictionary<string, string>();
                var have = new HashSet<Inst>(instances); int paths0 = _world.paths.Count, undo0 = _undoTop; var topOp = undo0 > 0 ? _undoStack[undo0 - 1] : null;
                bool rules = _rerunStepsRules, extras = _pmNoExtras; string msg;
                try
                {
                    McpSetGen(a.Obj("settings"), old);
                    _mcpKeepOuts = areas; _mcpJoinPaths = a.Bool("join_paths", true); _mcpOnlyPaths = only; _pmNoExtras = true; _rerunStepsRules = a.Bool("rerun_rules", false);
                    ctx.Poll = () => { string s = _pmLast ?? ""; int i = s.IndexOf('%'); return (i > 0 && int.TryParse(s.AsSpan(0, i), out int pc) ? pc / 100f : -1f, s); };
                    msg = await RunProcManagerAsync(steps, (uint)a.Int("seed", 1));
                }
                finally { ctx.Poll = null; McpRestoreGen(old); _mcpKeepOuts = null; _mcpJoinPaths = false; _mcpOnlyPaths = null; _pmNoExtras = extras; _rerunStepsRules = rules; }
                if (_pmStop.Length > 0 || !msg.Contains("step(s) in ")) return McpResult.Err("The steps did not run: " + msg);
                bool changed = _undoTop > 0 && _undoStack[_undoTop - 1] != topOp;
                var fresh = instances.Where(i => InstAlive(i) && !have.Contains(i)).Select(i => (i, p: InstPath(i) ?? "?")).ToList();
                var mons = fresh.Where(t => t.p.Contains("/autospawn/monument/") || t.p.Contains("/autospawn/tunnel-entrance") || t.p.Contains("/autospawn/unique_environment/") || t.p.Contains("/autospawn/mountain/")).ToList();
                var o = new JsonObject
                {
                    ["result"] = msg, ["changed"] = changed, ["keep_out_areas"] = areas.Count,
                    ["placed_by_folder"] = McpJMap(fresh.GroupBy(t => { string q = t.p.Replace("assets/bundled/prefabs/autospawn/", ""); int s = q.LastIndexOf('/'); return s > 0 ? q[..s] : q; }).OrderByDescending(g => g.Count()).Select(g => (g.Key, (JsonNode)g.Count()))),
                    ["monuments"] = McpJArr(mons.Take(400).Select(t => { var q = t.i.Node.GlobalPosition; return (JsonNode)new JsonObject { ["id"] = NetIdOf(t.i), ["path"] = t.p, ["x"] = R2(q.X), ["z"] = R2(-q.Z), ["y"] = R2(q.Y), ["grid"] = McpGrid(q.X, -q.Z) }; })),
                    ["new_paths"] = McpJArr(_world.paths.Skip(Math.Min(paths0, _world.paths.Count)).Select(p => (JsonNode)p.name)),
                };
                if (_pmLastReport is { } rep)
                {
                    o["steps"] = McpJArr(rep.Steps.Select(s => { var j = new JsonObject { ["index"] = s.Index, ["description"] = s.Description, ["status"] = s.Status, ["prefabs"] = s.PrefabsAdded, ["seconds"] = Math.Round(s.Seconds, 1) }; if (!string.IsNullOrEmpty(s.Error)) j["error"] = s.Error.Split('\n')[0]; return (JsonNode)j; }));
                    if (rep.Islands.Count > 0) o["islands"] = McpJArr(rep.Islands.Select(i => (JsonNode)new JsonObject { ["index"] = i.Index, ["area_km2"] = Math.Round(i.AreaKm2, 2), ["x"] = R2(i.CenterX), ["z"] = R2(i.CenterZ) }));
                    if (rep.EveryMonument.Count > 0) o["every_monument"] = McpJArr(rep.EveryMonument.Select(s => (JsonNode)s));
                }
                if (WGen.MoreMonumentsLog.LastLines.Count > 0) o["more_monuments"] = McpJArr(WGen.MoreMonumentsLog.LastLines.Select(s => (JsonNode)s));
                return McpResult.Of(o);
            });

        McpReg("bridges_build", "procgen", "Build bridges over rivers",
            "Find every road and rail that crosses a River path and put a bridge there (the generator's Bridges step): a deck on piers above the water, ramps, the river bed cut free again under it, the road split at the deck, the rail lifted onto it. " +
            "Crossings that already have a deck are kept; ones without room are listed. One undo step. Run it after the road and rail terrain steps. Returns a job. Example: {\"roads\": false, \"rails\": true}.",
            McpS.Obj(("roads", McpS.Bool("Road crossings (default true).", true)), ("rails", McpS.Bool("Rail crossings (default true).", true)), ("clearance", McpS.Num("Free height above the water (m, default 8).", 2, 40)), ("style", McpS.Str("girder or viaduct.", "girder", "girder", "viaduct")),
                ("paths", McpS.Arr(McpS.Str("Road or rail name."), "Only crossings of these roads / rails (default: all; bridges you built yourself from other parts are not recognised, so name the new ones).", 1, 5000))),
            "edit map", async (ctx, a) =>
            {
                if (_genValues.Count == 0) LoadGenSettings();
                if (_pmBusy || _genRunning) return McpResult.Err("Busy: wait for the running generation.");
                var old = new Dictionary<string, string>();
                void Set(string k, string v) { old[k] = _genValues.TryGetValue(k, out var o) ? o : null; _genValues[k] = v; }
                try
                {
                    Set("x26.bridges.roads", a.Bool("roads", true) ? "true" : "false"); Set("x26.bridges.rails", a.Bool("rails", true) ? "true" : "false");
                    Set("x26.bridges.clear", a.F("clearance", 8f).ToString(System.Globalization.CultureInfo.InvariantCulture)); Set("x26.bridges.style", a.Str("style", "girder") == "viaduct" ? "1" : "0");
                    if (a.Arr("paths", false) is { } pl) { _mcpOnlyPaths = pl.Select(v => v.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase); foreach (string n in _mcpOnlyPaths) McpFindPath(n); }
                    string r = await BridgesAsync();
                    return McpResult.Of(new JsonObject { ["result"] = r, ["built"] = BrLast.Count, ["skipped"] = McpJArr(BrSkipped.Select(s => (JsonNode)s)) });
                }
                finally { McpRestoreGen(old); _mcpOnlyPaths = null; }
            });

        McpReg("underground_rail", "procgen", "Build the underground rail network",
            "Build the train tunnels under the map with Rust's own tunnel generator: tunnels, a station under every tunnel entrance and the stairs up to it. Replaces train tunnels already there; one undo step. " +
            "add_entrances first places more entrance bunkers where there is room; place some yourself with prefab_place / procgen_run_steps to choose the spots. Tunnels only cross sea that is shallow and narrow enough (sea_depth, sea_length): islands further apart get their own networks. " +
            "Tunnel exits up to the surface rails are made by procgen_run_steps instead (tunnel step together with the rail layout step). Returns a job. Example: {\"seed\": 5, \"density\": 1}.",
            McpS.Obj(("seed", McpS.Int("Seed (default 1).", 1, 2147483647, 1)), ("density", McpS.Int("Extra loops, 0 = the game's layout (default 0).", 0, 10, 0)),
                ("islands", McpS.Bool("Also join islands under the sea and use every island (default true).", true)), ("sea_depth", McpS.Num("Deepest sea floor a tunnel passes under (m, default 30).", 5, 200)),
                ("sea_length", McpS.Num("Longest stretch under the sea (m, default 1300).", 216, 6000)), ("add_entrances", McpS.Bool("Place more tunnel entrances first (default false).", false)),
                ("keep_built", McpS.Bool("New entrances keep clear of hand-placed prefabs (default true).", true))),
            "edit map", async (ctx, a) =>
            {
                try
                {
                    _mcpKeepOuts = a.Bool("keep_built", true) && a.Bool("add_entrances", false) ? McpBuiltAreas(12f) : null;
                    ctx.Poll = () => (-1f, _pmLast ?? "");
                    string r = await UndergroundRailRebuildRun((uint)a.Int("seed", 1), a.Int("density", 0), a.Bool("islands", true), a.F("sea_depth", 30f), a.F("sea_length", 1300f), a.Bool("add_entrances", false));
                    if (!r.StartsWith("Built")) return McpResult.Err(r);
                    var (e, p, x) = UndergroundRailRebuildCounts();
                    TunScan(); int open = UndergroundRailRebuildBroken(out var cells);
                    return McpResult.Of(new JsonObject { ["result"] = r, ["entrances"] = e, ["pieces"] = p, ["exits_to_surface"] = x, ["pieces_not_joined"] = open });
                }
                finally { ctx.Poll = null; _mcpKeepOuts = null; }
            });
    }

    static JsonObject McpJMap(IEnumerable<(string, JsonNode)> l) { var o = new JsonObject(); foreach (var (k, v) in l) o[k] = v; return o; }
}
