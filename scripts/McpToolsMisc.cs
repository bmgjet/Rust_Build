using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RustBuild;

// AI assistant tools (Mcp.cs): NPC spawners, vehicles, loot / vending profiles, IO wiring, checks (Double Check, CH47,
// cargo ship, APC, save + reload, layout review), camera, screenshots and the Render Map image (so the model can see the map),
// guide and help.
public partial class Main
{
    void McpToolsMisc()
    {
        // ---------------- entities
        McpRegSync("npc_spawner_add", "entities", "Add an NPC spawner",
            "Add an NPC spawner (saved in the map's NPC data; spawns that NPC type on the server). type: " + string.Join(", ", NpcTypeNames) + ". " +
            "respawn times in seconds. Example: {\"x\": 100, \"z\": 50, \"type\": \"Scientist\", \"respawn_min\": 1200, \"respawn_max\": 1800}.",
            McpS.Obj(new[] { "x", "z" }, ("x", McpS.Num("x (m)")), ("z", McpS.Num("z (m)")), ("type", McpS.Str("NPC type.", "Scientist", NpcTypeNames)),
                ("respawn_min", McpS.Int("Seconds (default 1200).", 1, 86400, 1200)), ("respawn_max", McpS.Int("Seconds (default 1800).", 1, 86400, 1800))), "edit map", a =>
            {
                float x = a.F("x"), z = a.F("z"); McpInMap(x, z);
                int t = Array.FindIndex(NpcTypeNames, n => n.Equals(a.Str("type", "Scientist"), StringComparison.OrdinalIgnoreCase));
                if (t < 0) throw new McpArgException("type must be one of " + string.Join(", ", NpcTypeNames));
                var keep = (_npcType, _npcRespawnMin, _npcRespawnMax);
                try
                {
                    _npcType = t; _npcRespawnMin = a.Int("respawn_min", 1200); _npcRespawnMax = Math.Max(_npcRespawnMin, a.Int("respawn_max", 1800));
                    int ix = EntAddNpc(McpG(x, McpGroundY(x, z), z));
                    var id = ix >= 0 && _npcProx.Count > 0 ? NetIdOf(_npcProx[^1].Ins) : null;
                    return McpResult.Of(new JsonObject { ["npc_spawner"] = ix, ["id"] = id, ["type"] = NpcTypeNames[t], ["total"] = _npc.Count });
                }
                finally { (_npcType, _npcRespawnMin, _npcRespawnMax) = keep; }
            });

        McpRegSync("vehicle_add", "entities", "Add a vehicle spawn",
            "Add a vehicle spawn point (saved in the map's vehicle data). path = one of the vehicle prefabs (minicopter, scrap heli, rowboat, rhib, tugboat, sedan, modular cars, " +
            "snowmobile, bikes, workcart, locomotive, wagons…; call with path \"list\" to get the list). Example: {\"path\": \"assets/content/vehicles/minicopter/minicopter.entity.prefab\", \"x\": 0, \"z\": 0, \"yaw\": 90}.",
            McpS.Obj(new[] { "path" }, ("path", McpS.Str("Vehicle prefab path, or \"list\".")), ("x", McpS.Num("x (m)")), ("z", McpS.Num("z (m)")), ("yaw", McpS.Num("Yaw (deg clockwise).", null, null, 0)),
                ("height_offset", McpS.Num("Above the ground (m); boats: use y 0 for the sea surface.")), ("y", McpS.Num("Absolute height (m)."))), "edit map", a =>
            {
                string p = a.Str("path").Trim().ToLowerInvariant();
                if (p == "list") return McpResult.Of(new JsonObject { ["vehicles"] = McpJArr(VehicleCatalog) });
                if (!IsVehiclePath(p)) throw new McpArgException("Not a vehicle prefab. Call with path \"list\".");
                float x = a.F("x"), z = a.F("z"); McpInMap(x, z);
                float y = a.Has("y") ? a.F("y") : McpGroundY(x, z) + a.F("height_offset", 0.5);
                int ix = EntAddVehicle(p, new Transform3D(new Basis(UnityEulerToGodot(0, a.F("yaw", 0), 0)), McpG(x, y, z)));
                if (ix < 0) return McpResult.Err("No prefab id for " + p);
                return McpResult.Of(new JsonObject { ["vehicle"] = ix, ["id"] = _vehProx.Count > 0 ? NetIdOf(_vehProx[^1].Ins) : null, ["total"] = _vehicle.Count });
            });

        McpRegSync("loot_profile_set", "entities", "Set a loot profile",
            "Create or replace a custom loot profile stored in the map (used by the server helper plugin for loot containers assigned to it with profile_assign). " +
            "items: shortname (Rust item short name, e.g. \"scrap\", \"rifle.ak\", \"ammo.rifle\"), min, max, blueprint. Example: {\"name\": \"military\", \"items\": [{\"shortname\": \"rifle.ak\", \"min\": 1, \"max\": 1}]}.",
            McpS.Obj(new[] { "name", "items" }, ("name", McpS.Str("Profile name.")), ("items", McpS.Arr(McpS.Obj(new[] { "shortname" }, ("shortname", McpS.Str(null)), ("min", McpS.Int(null, 0, null, 1)), ("max", McpS.Int(null, 0, null, 1)), ("blueprint", McpS.Bool(null, false))), "Items.", 1, 500)),
                ("spawn_min", McpS.Int("Items per spawn, min (default 1).", 1, 100, 1)), ("spawn_max", McpS.Int("Items per spawn, max (default 1).", 1, 100, 1)),
                ("respawn_min", McpS.Int("Respawn minutes min (default 1).", 1, 10000, 1)), ("respawn_max", McpS.Int("Respawn minutes max (default 1).", 1, 10000, 1))), "edit map", a =>
            {
                string name = McpProfName(a.Str("name"));
                var c = new LootContainer { filename = name, spawnAmountMin = a.Int("spawn_min", 1), spawnAmountMax = a.Int("spawn_max", 1), respawnRateMin = a.Int("respawn_min", 1), respawnRateMax = a.Int("respawn_max", 1) };
                foreach (var n in a.Arr("items")) { var it = a.Sub(n); c.items.Add(new LootItem { shortname = it.Str("shortname"), minimum = it.Int("min", 1), maximum = Math.Max(it.Int("min", 1), it.Int("max", 1)), blueprint = it.Bool("blueprint", false) }); }
                bool changed = LootPutInMap(c, "AI: loot profile " + name);
                return McpResult.Of(new JsonObject { ["profile"] = name, ["items"] = c.items.Count, ["changed"] = changed });
            });

        McpRegSync("vending_profile_set", "entities", "Set a vending profile",
            "Create or replace a vending machine profile stored in the map. items: sell (item short name), sell_amount, currency (short name, e.g. \"scrap\"), currency_amount, optional sell_bp / currency_bp. " +
            "Assign it to vending machines with profile_assign. Example: {\"name\": \"shop\", \"items\": [{\"sell\": \"wood\", \"sell_amount\": 1000, \"currency\": \"scrap\", \"currency_amount\": 20}]}.",
            McpS.Obj(new[] { "name", "items" }, ("name", McpS.Str("Profile name.")), ("items", McpS.Arr(McpS.Obj(new[] { "sell", "currency" }, ("sell", McpS.Str(null)), ("sell_amount", McpS.Int(null, 1, null, 1)), ("sell_bp", McpS.Bool(null, false)),
                ("currency", McpS.Str(null)), ("currency_amount", McpS.Int(null, 1, null, 1)), ("currency_bp", McpS.Bool(null, false))), "Offers.", 1, 200))), "edit map", a =>
            {
                string name = McpProfName(a.Str("name"));
                var c = new VendContainer { filename = name };
                foreach (var n in a.Arr("items")) { var it = a.Sub(n); c.items.Add(new VendItem { sellItem = it.Str("sell"), sellAmount = it.Int("sell_amount", 1), sellBP = it.Bool("sell_bp", false), currency = it.Str("currency"), currencyAmount = it.Int("currency_amount", 1), currencyBP = it.Bool("currency_bp", false), weight = 1 }); }
                bool changed = VendPutInMap(c, "AI: vending profile " + name);
                return McpResult.Of(new JsonObject { ["profile"] = name, ["items"] = c.items.Count, ["changed"] = changed });
            });

        McpRegSync("profile_assign", "entities", "Assign a loot / vending profile",
            "Give placed loot containers (kind loot) or vending machines (kind vending) a profile made with loot_profile_set / vending_profile_set; profile \"\" removes it. Example: {\"ids\": [\"0:5\"], \"kind\": \"loot\", \"profile\": \"military\"}.",
            McpS.Obj(new[] { "ids", "kind", "profile" }, ("ids", McpS.Arr(McpS.Str(null), "Prefab ids.")), ("kind", McpS.Str("loot or vending.", null, "loot", "vending")), ("profile", McpS.Str("Profile name (\"\" = none)."))), "edit map", a =>
            {
                bool vend = a.Str("kind") == "vending";
                var byId = McpInstById(); var targets = new List<Inst>(); var errs = new JsonArray();
                foreach (var n in a.Arr("ids"))
                {
                    string id = (string)n;
                    if (!byId.TryGetValue(id, out var ins)) { errs.Add($"{id}: no such prefab"); continue; }
                    // A locked prefab is locked so it can't be changed by accident; the AI assistant could still change its
                    // loot / vending profile. It now gets the same refusal as the editor's own tools.
                    if (_selLocked.Contains(ins)) { errs.Add($"{id}: locked (unlock it first)"); continue; }
                    string p = InstPath(ins);
                    if (vend ? !IsVendingPath(p) : !IsLootPath(p)) { errs.Add((JsonNode)$"{id}: {p} is not a {(vend ? "vending machine" : "loot container")}"); continue; }
                    targets.Add(ins);
                }
                int k = targets.Count > 0 ? AssignProfile(targets, vend, a.Str("profile", "")) : 0;
                var o = new JsonObject { ["assigned"] = k }; if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpRegSync("io_slots", "entities", "IO slots of a prefab",
            "Inputs and outputs of an electric / IO prefab (index, name, type) and what they are connected to. Example: {\"id\": \"0:7\"}.",
            McpS.Obj(new[] { "id" }, ("id", McpS.Str("Prefab id."))), "map", a =>
            {
                if (!McpInstById().TryGetValue(a.Str("id"), out var ins)) throw new McpArgException("no such prefab");
                var def = GetIODef(InstPath(ins));
                if (def == null || (def.Inputs.Count == 0 && def.Outputs.Count == 0)) return McpResult.Err(InstPath(ins) + " has no IO slots.");
                var rec = _io.FirstOrDefault(r => r.Inst == ins);
                JsonArray Slots(List<IOSlotDef> l, List<IOConn> conns) => McpJArr(l.Select((s, i) =>
                {
                    var o = new JsonObject { ["index"] = i, ["name"] = s.Name, ["type"] = s.Type == 0 ? "power" : s.Type == 1 ? "fluid" : s.Type == 2 ? "industrial" : s.Type.ToString() };
                    var c = conns != null && i < conns.Count ? conns[i] : null;
                    if (c != null) { var other = _io.ElementAtOrDefault(_io.FindIndex(r => r.fullPath == c.fullPath && Math.Abs(r.ux - c.x) < 0.05f && Math.Abs(r.uz - c.z) < 0.05f)); o["connected_to"] = other?.Inst != null ? NetIdOf(other.Inst) : c.fullPath; o["other_slot"] = c.connectedTo; }
                    return (JsonNode)o;
                }));
                return McpResult.Of(new JsonObject { ["id"] = a.Str("id"), ["class"] = def.Class, ["inputs"] = Slots(def.Inputs, rec?.inputs), ["outputs"] = Slots(def.Outputs, rec?.outputs) });
            });

        McpRegSync("io_connect", "entities", "Wire IO",
            "Connect an output slot of one IO prefab to an input slot of another (same slot type), one undo step — like wiring in the game. Slots by index or name from io_slots. " +
            "Example: {\"from_id\": \"0:7\", \"output\": 0, \"to_id\": \"0:8\", \"input\": \"Power In\"}.",
            McpS.Obj(new[] { "from_id", "output", "to_id", "input" }, ("from_id", McpS.Str("Source prefab id.")), ("output", McpS.Str("Output slot index or name.")), ("to_id", McpS.Str("Target prefab id.")), ("input", McpS.Str("Input slot index or name."))), "edit map", a =>
            {
                var byId = McpInstById();
                if (!byId.TryGetValue(a.Str("from_id"), out var src) || !byId.TryGetValue(a.Str("to_id"), out var dst)) throw new McpArgException("unknown prefab id");
                // Wiring changes both ends' IO records, so it was an edit of a locked prefab that the lock didn't stop. Refuse it.
                if (_selLocked.Contains(src) || _selLocked.Contains(dst)) throw new McpArgException($"{(_selLocked.Contains(src) ? a.Str("from_id") : a.Str("to_id"))} is locked (unlock it first)");
                var ds = GetIODef(InstPath(src)); var dd = GetIODef(InstPath(dst));
                if (ds == null || ds.Outputs.Count == 0) throw new McpArgException("the source has no outputs");
                if (dd == null || dd.Inputs.Count == 0) throw new McpArgException("the target has no inputs");
                int Slot(List<IOSlotDef> l, string v, string what) { if (int.TryParse(v, out int i)) { if (i < 0 || i >= l.Count) throw new McpArgException($"{what} slot {i} does not exist"); return i; } int k = l.FindIndex(s => s.Name.Equals(v, StringComparison.OrdinalIgnoreCase)); return k >= 0 ? k : throw new McpArgException($"no {what} slot '{v}' (have: {string.Join(", ", l.Select(s => s.Name))})"); }
                int so = Slot(ds.Outputs, a.Str("output"), "output"), si = Slot(dd.Inputs, a.Str("input"), "input");
                if (ds.Outputs[so].Type != dd.Inputs[si].Type) throw new McpArgException("slot types differ (power / fluid / industrial)");
                int ra = EnsureRec(src), rb = EnsureRec(dst);
                if (ra < 0 || rb < 0) throw new McpArgException("not IO entities");
                bool ok = IOConnect(ra, so, rb, si, -1, -1);
                return ok ? McpResult.Of(new JsonObject { ["connected"] = $"{a.Str("from_id")} {ds.Outputs[so].Name} → {a.Str("to_id")} {dd.Inputs[si].Name}" }) : McpResult.Err("could not connect (see get_log)");
            });

        // ---------------- checks
        McpReg("validate", "checks", "Check the map",
            "Run the editor's checks and return the results: layout (monument duplicates / placement, beaches for spawning, roads, paths off the map, missing key monuments), " +
            "double_check (floating / buried prefabs, alpha holes; fix true repairs them; also lists flying rail lines and roads, paths below their own bridge, steep rail, steps at bridge ends, rocks whose hollow inside shows from the ground or from below, z-fighting (cube faces in one plane, doubled prefabs), rivers in the air and rivers without a water map), ch47 (Chinook landing clearance at every oil rig), cargo (cargo ship route to every harbor), " +
            "apc (Bradley route), save (save + reload round trip). Default: all. Some checks take a while: may return a job. Example: {\"checks\": [\"layout\", \"double_check\"]}.",
            McpS.Obj(("checks", McpS.Arr(McpS.Str(null, null, "layout", "double_check", "ch47", "cargo", "apc", "save"), "Checks to run (default all).")), ("fix", McpS.Bool("double_check: fix what it finds (default false).", false))),
            "map", async (ctx, a) =>
            {
                if (a.Bool("fix", false) && (_mcpReadOnly || CoopViewOnly)) throw new McpArgException("fix is an edit: not allowed in read-only mode / as a co-op viewer.");
                if (McpBusy() is string busy) throw new McpArgException("Busy: " + busy);
                var want = a.Has("checks") ? a.Arr("checks").Select(n => (string)n).ToHashSet() : new HashSet<string> { "layout", "double_check", "ch47", "cargo", "apc", "save" };
                var o = new JsonObject();
                if (want.Contains("layout")) { ctx.Report(0.05f, "layout"); o["layout"] = McpLayoutCheck(); }
                if (want.Contains("double_check"))
                {
                    ctx.Report(0.15f, "double check");
                    string s = await DcRunAsync(a.Bool("fix", false), false);
                    o["double_check"] = new JsonObject { ["summary"] = s, ["issues"] = McpJArr(_dcIssues.GroupBy(i => i.Kind).SelectMany(g => g.Take(60)).Select(i => (JsonNode)new JsonObject { ["kind"] = i.Kind, ["name"] = i.Name, ["amount_m"] = R2(i.Amount), ["x"] = R2(i.At.X), ["z"] = R2(-i.At.Z), ["fixed"] = i.Fixed })), ["issue_count"] = _dcIssues.Count };
                }
                if (want.Contains("ch47"))
                {
                    ctx.Report(0.4f, "CH47 clearance");
                    _rigCratesOn = true; _rigScanT = 0; RigCratesTick(0f);
                    var rigs = new JsonArray();
                    foreach (var c in _rigCrates.Values.ToList())
                    {
                        string v = Ch47ColCheckStart(c, true);
                        var run = _simOilRigClearanceLast;
                        var p = c.Xf.Origin;
                        rigs.Add(new JsonObject { ["rig"] = InstPath(c.Ins), ["x"] = R2(p.X), ["z"] = R2(-p.Z), ["verdict"] = v, ["clear"] = run?.Clear ?? false,
                            ["problems"] = McpJArr((run?.Hits ?? new List<ChinookHit>()).Where(h => h.Sev <= 1).Take(10).Select(h => (JsonNode)$"{(h.Sev == 0 ? "crash" : "bump")}: {h.Name} {h.Part}")) });
                        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    }
                    o["ch47"] = rigs.Count > 0 ? rigs : (JsonNode)"no oil rigs on this map";
                }
                if (want.Contains("cargo")) { ctx.Report(0.6f, "cargo ship"); o["cargo"] = CargoCheck(); await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
                if (want.Contains("apc"))
                {
                    ctx.Report(0.75f, "APC");
                    var arr = new JsonArray();
                    for (int i = 0; i < _apcVizes.Count; i++) arr.Add(new JsonObject { ["route"] = i, ["verdict"] = ApcCheckStart(i, true), ["warnings"] = McpJArr(_apcLastWarn ?? new List<string>()) });
                    o["apc"] = arr.Count > 0 ? arr : (JsonNode)"no APC route on this map (procedural maps make one; it is optional)";
                }
                if (want.Contains("save"))
                {
                    ctx.Report(0.9f, "save + reload");
                    if (_status != null) _status.Text = "";
                    VerifyMap();
                    o["save"] = _status?.Text is string st && st.Length > 0 ? st : _statusLast;
                }
                return McpResult.Of(o);
            });

        // ---------------- camera / pictures
        McpRegSync("camera_set", "view", "Move the camera",
            "Move the editor camera (what the user sees and what screenshot captures). Either position x, z, height (m above the ground at x, z; or y absolute) with heading " +
            "(deg: 0 north, 90 east) and pitch (deg, -90 straight down … 0 level), or look_at {x, z} from distance metres away at pitch, or top_down true (whole map from above). " +
            "Example: {\"look_at\": {\"x\": 200, \"z\": -100}, \"distance\": 300, \"pitch\": -35, \"heading\": 45}.",
            McpS.Obj(("x", McpS.Num(null)), ("z", McpS.Num(null)), ("height", McpS.Num("Above the ground (m, default 60).")), ("y", McpS.Num("Absolute height (m).")),
                ("heading", McpS.Num("Compass heading the camera faces (deg, default 0 = north).")), ("pitch", McpS.Num("Pitch (deg, default -30).", -90, 89)),
                ("look_at", McpS.Obj(("x", McpS.Num(null)), ("z", McpS.Num(null)), ("y", McpS.Num(null))).Desc("Point to look at.")), ("distance", McpS.Num("Distance from look_at (m, default 250).", 5, 20000)),
                ("top_down", McpS.Bool("Whole map from straight above.", false))), "map", a => McpResult.Of(McpCamera(a)));

        McpReg("screenshot", "view", "Screenshot",
            "Take a picture of the 3D view (optionally move the camera first with the camera_set arguments). Returns the image so you can see the map. " +
            "width 256-1920 (default 1024), format jpeg (default, smaller) or png; include_ui false hides the editor's windows. " +
            "The picture has the shape of the editor's 3D view unless image_height, aspect (\"16:9\", \"1:1\" or a number) or fov (vertical field of view, degrees) is given: then it is " +
            "rendered off screen at that size (at most 1920 × 1920) from the same camera, world, lighting and water, without the editor's windows. " +
            "Prefabs are drawn as far as in the game whatever the editor's graphics settings are (draw_distance editor = as the user sees them, where low settings hide far prefabs). " +
            "Example: {\"look_at\": {\"x\": 0, \"z\": 0}, \"distance\": 600, \"pitch\": -40, \"image_height\": 720, \"width\": 1280}. (height is the camera's height above the ground, as in camera_set.)",
            McpS.Obj(("width", McpS.Int("Image width (px).", 256, 1920, 1024)), ("image_height", McpS.Int("Image height (px): renders off screen at width × image_height.", 64, 1920)),
                ("aspect", McpShotAspectSchema), ("fov", McpS.Num("Vertical field of view (degrees, 10-120) of an off-screen render. Default: the editor camera's.", 10, 120)),
                ("draw_distance", McpS.Str("game (default): prefabs show as far as in the game; editor: the user's graphics settings.", "game", "game", "editor")),
                ("format", McpS.Str("jpeg or png.", "jpeg", "jpeg", "png")), ("include_ui", McpS.Bool("Keep the editor UI in the picture (default false).", false)),
                ("x", McpS.Num(null)), ("z", McpS.Num(null)), ("height", McpS.Num(null)), ("y", McpS.Num(null)), ("heading", McpS.Num(null)), ("pitch", McpS.Num(null)),
                ("look_at", McpS.Obj(("x", McpS.Num(null)), ("z", McpS.Num(null)), ("y", McpS.Num(null)))), ("distance", McpS.Num(null)), ("top_down", McpS.Bool(null, false))), "map", async (ctx, a) =>
            {
                JsonObject cam = null;
                if (a.Has("x") || a.Has("look_at") || a.Bool("top_down", false) || a.Has("heading") || a.Has("pitch")) cam = McpCamera(a);
                WaterFlush();   // WaterBuild.cs: no picture of water that is still being worked out
                if (a.Has("image_height") || a.Has("aspect") || a.Has("fov")) return await McpScreenshotOffscreen(a);   // McpToolsShot.cs
                var img = await McpWithGameDistances(McpShotGameDistances(a), () => McpCaptureView(!a.Bool("include_ui", false)));   // McpToolsShot.cs
                if (img == null) return McpResult.Err("capture failed");
                var bytes = McpEncode(img, Math.Clamp(a.Int("width", 1024), 256, 1920), a.Str("format", "jpeg"), out string mime);
                var p = _cam.GlobalPosition;
                var info = new JsonObject { ["width"] = img.GetWidth(), ["height"] = img.GetHeight(), ["camera"] = McpPos(p), ["heading"] = Math.Round(Mathf.PosMod(-Mathf.RadToDeg(_yaw), 360f), 1), ["pitch"] = Math.Round(Mathf.RadToDeg(_pitch), 1), ["grid"] = McpGrid(p.X, -p.Z) };
                var r = McpResult.Of(info); r.AddImage(bytes, mime);
                return r;
            });

        McpReg("render_map", "view", "Render the map image",
            "Render the top-down map picture (File ▸ Export ▸ Render Map): terrain colours with water, roads, rails, rivers, monuments with names and the grid with labels. " +
            "Image row 0 = north, left = west. layer terrain (default), height, splat, biome, topology (topology_layer = name to show one layer), alpha. size 256-2048 px (default 1024). " +
            "Example: {\"size\": 1024, \"grid\": true}.",
            McpS.Obj(("size", McpS.Int("Image size (px).", 256, 2048, 1024)), ("layer", McpS.Str("Base layer.", "terrain", "terrain", "height", "splat", "biome", "topology", "alpha")), ("topology_layer", McpS.Str("Topology layer name (layer topology).")),
                ("grid", McpS.Bool("Grid lines + labels (default true).", true)), ("monuments", McpS.Bool("Monument icons + names (default true).", true)), ("prefabs", McpS.Bool("Dots for other prefabs (default false).", false)),
                ("paths", McpS.Bool("Roads, rails, rivers (default true).", true)), ("format", McpS.Str("png or jpeg (default png).", "png", "png", "jpeg"))), "map", async (ctx, a) =>
            {
                var o = new RmOpts { Res = Math.Clamp(a.Int("size", 1024), 256, 2048), Margin = false };
                o.Base = a.Str("layer", "terrain") switch { "height" => 1, "splat" => 2, "biome" => 3, "topology" => 4, "alpha" => 5, _ => 0 };
                if (a.Opt("topology_layer") is string tl) { int ti = Array.FindIndex(TopologyLayerNames, n => n.Equals(tl, StringComparison.OrdinalIgnoreCase)); if (ti < 0) throw new McpArgException("unknown topology layer " + tl); o.TopoLayer = ti; }
                bool g = a.Bool("grid", true); o.Grid = g; o.GridLabels = g;
                o.Monuments = a.Bool("monuments", true); o.Names = o.Monuments; o.Prefabs = a.Bool("prefabs", false);
                bool p = a.Bool("paths", true); o.Roads = p; o.Rails = p; o.Rivers = p; o.Power = p;
                var snap = RmSnapshot(o, o.Res);
                var img = await Task.Run(() => RmRender(snap, o));
                if (img == null) return McpResult.Err("render failed");
                var bytes = McpEncode(img, img.GetWidth(), a.Str("format", "png"), out string mime);
                var r = McpResult.Of(new JsonObject { ["width"] = img.GetWidth(), ["height"] = img.GetHeight(), ["metres_per_pixel"] = R2(_heightSize / (double)img.GetWidth()), ["north"] = "top", ["note"] = "pixel (px, py) ↔ x = -size/2 + px·m, z = size/2 - py·m" });
                r.AddImage(bytes, mime);
                return r;
            });

        // ---------------- learning
        McpRegSync("quit", "help", "Quit Rust Build",
            "Close the editor cleanly after the current command. The crash marker is removed, so the next start does not report an unexpected close.",
            McpS.Obj(), "", a =>
            {
                GetTree().CreateTimer(0.35).Timeout += () => FastQuit("MCP");
                return McpResult.Text("Closing Rust Build.");
            });
        McpRegSync("get_guide", "help", "Map-building guide",
            "READ THIS FIRST. The guide to building a Rust map with this editor. topic: overview (start here: the workflow), coordinates, terrain, layers (splat / biome / topology / alpha meanings), " +
            "monuments, paths (roads / rivers / rails), prefabs, towns (landmarks, houses to walk into, furniture, signs, rocks and water around them), entities, checks, limits, examples (worked example workflows), commands (reference of every tool). Example: {\"topic\": \"overview\"}.",
            McpS.Obj(("topic", McpS.Str("Guide topic (default overview).", "overview", McpGuideTopics))), "", a => McpResult.Text(McpGuide(a.Str("topic", "overview"))));
        McpRegSync("help", "help", "Help for one command",
            "Full description and argument list of one tool. Example: {\"tool\": \"terrain_modify\"}.",
            McpS.Obj(new[] { "tool" }, ("tool", McpS.Str("Tool name."))), "", a =>
            {
                if (!_mcpToolMap.TryGetValue(a.Str("tool"), out var t)) throw new McpArgException("No such tool. Names: " + string.Join(", ", _mcpTools.Select(x => x.Name)));
                return McpResult.Text(McpToolDoc(t, true));
            });
    }

    static string McpProfName(string n)
    {
        n = (n ?? "").Trim();
        if (n.Length == 0 || n.Contains(':') || n.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) throw new McpArgException("profile names can't be empty or contain : / \\ and similar characters");
        return n;
    }

    JsonObject McpCamera(McpArgs a)
    {
        if (_cam == null) throw new McpArgException("no camera");
        _captured = false;
        if (a.Bool("top_down", false)) { DebugTopDown(); return new JsonObject { ["camera"] = McpPos(_cam.GlobalPosition), ["view"] = "top down" }; }
        float pitch = a.F("pitch", -30), heading = a.F("heading", 0);
        Vector3 pos;
        if (a.Obj("look_at") is JsonObject lo)
        {
            var l = new McpArgs(lo); float lx = l.F("x"), lz = l.F("z");
            float ly = l.Has("y") ? l.F("y") : McpGroundY(Math.Clamp(lx, -McpHalf, McpHalf), Math.Clamp(lz, -McpHalf, McpHalf));
            float dist = a.F("distance", 250);
            var target = McpG(lx, ly, lz);
            float yaw = -Mathf.DegToRad(heading), pr = Mathf.DegToRad(Math.Clamp(pitch, -89.5f, 89f));
            var fwd = new Vector3(-MathF.Sin(yaw) * MathF.Cos(pr), MathF.Sin(pr), -MathF.Cos(yaw) * MathF.Cos(pr));
            pos = target - fwd * dist;
        }
        else
        {
            float x = a.F("x", _cam.GlobalPosition.X), z = a.F("z", -_cam.GlobalPosition.Z);
            float y = a.Has("y") ? a.F("y") : McpGroundY(Math.Clamp(x, -McpHalf, McpHalf), Math.Clamp(z, -McpHalf, McpHalf)) + a.F("height", 60);
            pos = McpG(x, y, z);
        }
        _cam.GlobalPosition = pos;
        _yaw = -Mathf.DegToRad(heading); _pitch = Mathf.DegToRad(Math.Clamp(pitch, -89.5f, 89f));
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0);
        return new JsonObject { ["camera"] = McpPos(pos), ["heading"] = heading, ["pitch"] = pitch, ["grid"] = McpGrid(pos.X, -pos.Z) };
    }

    async Task<Image> McpCaptureView(bool hideUi)
    {
        var hidden = new List<CanvasLayer>();
        Image img = null;
        try
        {
            if (hideUi)
            {
                void Hide(Node n) { foreach (var c in n.GetChildren()) { if (c is CanvasLayer cl && cl.Visible) { cl.Visible = false; hidden.Add(cl); } else Hide(c); } }
                Hide(GetTree().Root);
            }
            bool gz = _gzRoot != null && GodotObject.IsInstanceValid(_gzRoot) && _gzRoot.Visible, nt = _ntStack != null && GodotObject.IsInstanceValid(_ntStack) && _ntStack.Visible;
            void Quiet() { if (!hideUi) return; if (gz) _gzRoot.Visible = false; if (nt) _ntStack.Visible = false; }   // per-frame code re-shows the gizmo / notices
            RenderingServer.FramePreDraw += Quiet;   // after _Process (which shows the gizmo again), before drawing
            try
            {
                for (int i = 0; i < 4; i++) { Quiet(); await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
                Quiet();
                await ToSignal(RenderingServer.Singleton, RenderingServerInstance.SignalName.FramePostDraw);
                img = GetViewport().GetTexture().GetImage();
            }
            finally { RenderingServer.FramePreDraw -= Quiet; if (gz && GodotObject.IsInstanceValid(_gzRoot)) _gzRoot.Visible = true; if (nt && GodotObject.IsInstanceValid(_ntStack)) _ntStack.Visible = true; }
        }
        finally { foreach (var cl in hidden) if (GodotObject.IsInstanceValid(cl)) cl.Visible = true; }
        if (img == null || img.IsEmpty()) return null;
        img.Convert(Image.Format.Rgb8);
        return img;
    }

    static byte[] McpEncode(Image img, int width, string fmt, out string mime)
    {
        if (img.GetWidth() > width) img.Resize(width, Math.Max(1, (int)Math.Round(img.GetHeight() * width / (double)img.GetWidth())), Image.Interpolation.Lanczos);
        if (fmt == "png") { mime = "image/png"; return img.SavePngToBuffer(); }
        if (img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgb8);
        mime = "image/jpeg"; return img.SaveJpgToBuffer(0.85f);
    }

    // Layout review: what a Rust map needs to play well.
    JsonObject McpLayoutCheck()
    {
        ScanMonuments();
        var mons = _monEntries.Where(e => MonEntryLive(e) && !e.Marker).ToList();
        var issues = new JsonArray(); var good = new JsonArray();
        float half = McpHalf;
        foreach (var g in mons.GroupBy(e => InstPath(e.Ins)).Where(g => g.Count() > 1))
            issues.Add((JsonNode)$"{MonEntryName(g.First().Ins)} is placed {g.Count()} times (Rust maps normally have each monument once)");
        foreach (var e in mons)
        {
            var p = e.Ins.Node.GlobalPosition; string nm = MonEntryName(e.Ins), path = InstPath(e.Ins) ?? "";
            bool sea = path.Contains("oilrig") || path.Contains("harbor") || path.Contains("lighthouse") || path.Contains("fishing") || path.Contains("ferry") || path.Contains("underwater") || path.Contains("iceberg") || path.Contains("/offshore") || path.Contains("dock");
            if (Math.Abs(p.X) > half - 100 || Math.Abs(p.Z) > half - 100) issues.Add((JsonNode)$"{nm} at ({p.X:F0}, {-p.Z:F0}) is within 100 m of the map edge");
            if (!sea && McpGroundY(p.X, -p.Z) < 1f) issues.Add((JsonNode)$"{nm} at ({p.X:F0}, {-p.Z:F0}) stands at or below sea level ({McpGroundY(p.X, -p.Z):F1} m)");
        }
        bool Has(string s) => mons.Any(e => (InstPath(e.Ins) ?? "").Contains(s));
        if (!Has("harbor")) issues.Add((JsonNode)"no harbor: the cargo ship has nowhere to dock (add 1-2 harbors on the coast)");
        if (!Has("oilrig")) issues.Add((JsonNode)"no oil rig: no CH47 / heavy scientist event (optional, offshore)");
        if (!Has("compound") && !Has("bandit")) issues.Add((JsonNode)"no safe zone (Outpost / Bandit Camp): players can't trade (recommended)");
        int beach = 0; if (_topo != null) for (int i = 0; i < _topo.Length; i += 7) if ((_topo[i] & (1 << 4)) != 0) beach++;
        if (beach == 0) issues.Add((JsonNode)"no Beach topology: players spawn on Beach texels; run ocean_and_beach_topology"); else good.Add((JsonNode)"beach topology present (spawn points)");
        int ocean = 0; if (_topo != null) for (int i = 0; i < _topo.Length; i += 7) if ((_topo[i] & (1 << 7)) != 0) ocean++;
        if (ocean == 0) issues.Add((JsonNode)"no Ocean topology: run ocean_and_beach_topology after shaping the terrain");
        var roads = _world.paths.Count(p => (p.name ?? "").StartsWith("Road")); var rivers = _world.paths.Count(p => (p.name ?? "").StartsWith("River")); var rails = _world.paths.Count(p => (p.name ?? "").StartsWith("Rail"));
        if (roads == 0) issues.Add((JsonNode)"no roads (connect monuments with path_create type Road)");
        foreach (var pd in _world.paths) if (pd.nodes != null && pd.nodes.Any(n => Math.Abs(n.x) > half || Math.Abs(n.z) > half)) issues.Add((JsonNode)$"path '{pd.name}' has nodes outside the map");
        int prefabs = instances.Count(InstAlive);
        if (prefabs > 150000) issues.Add((JsonNode)$"{prefabs} prefabs: very heavy for clients (procedural 4000 m maps have ~30-60k)");
        good.Add((JsonNode)$"{mons.Count} monuments, {roads} roads, {rivers} rivers, {rails} rails, {prefabs} prefabs");
        return new JsonObject { ["issues"] = issues, ["summary"] = good, ["ok"] = issues.Count == 0 };
    }
}
