using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RustBuild;

// How an AI assistant learns the editor (Mcp.cs): the initialize instructions point at the guide; get_guide / help tools,
// MCP resources (rustbuild://guide/…, rustbuild://reference/commands, live rustbuild://map/…) and prompts (build_full_map,
// review_map, island_from_scratch). The command reference is generated from the live tool definitions.
public partial class Main
{
    static readonly string[] McpGuideTopics = { "overview", "coordinates", "terrain", "layers", "monuments", "generator", "paths", "prefabs", "towns", "buildings", "entities", "checks", "limits", "examples", "commands" };

    string McpInstructions() =>
        "Rust Build is a map editor for the game Rust. You can build a whole map with these tools. " +
        "FIRST call get_guide with topic \"overview\" (or read the resource rustbuild://guide/overview): it explains the workflow, coordinates and rules. " +
        "Coordinates are metres, origin at the map centre, x east, z north, y up, sea level 0. Every command is one undo step (undo tool). " +
        "Commands that run longer than ~20 s return a job_id: call job_wait. Look at your work often with render_map (top-down) and screenshot (3D). " +
        "Save with map_save and a full path. help(tool) shows a command's arguments.";

    string McpGuide(string topic)
    {
        topic = (topic ?? "overview").Trim().ToLowerInvariant();
        if (topic == "commands") return McpCommandReference();
        if (!McpGuideText.TryGetValue(topic, out var t)) return $"Unknown topic '{topic}'. Topics: {string.Join(", ", McpGuideTopics)}.";
        return t + (topic == "overview" ? "\n\nOther topics: " + string.Join(", ", McpGuideTopics.Where(x => x != "overview")) + "." : "");
    }

    static readonly Dictionary<string, string> McpGuideText = new()
    {
        ["overview"] = @"# Building a Rust map with Rust Build — overview

A Rust map is: a square terrain (height + 4 painted layers), placed prefabs (monuments, rocks, buildings, props), and paths (roads, rivers, rails, power lines). The server spawns trees, bushes, ores, barrels and animals itself, using the painted layers — you don't place those, you paint where they may appear.

## Workflow (do the steps in this order)
1. `editor_status` — is a map open? read-only? busy?
2. Start a map:
   - quickest complete map: `procgen_generate` {size, seed, settings} (Rust's own generator; returns a job → `job_wait`), then customise it; or
   - on a landscape you already have: shape and paint it, then let the generator add monuments, rails and roads step by step with `procgen_run_steps` (guide topic generator); or
   - from scratch: `map_new` {size, base_height: -25} (open ocean) and shape the land yourself.
3. Shape the terrain (from scratch): `heightmap_set` with a coarse grid for the big shapes (islands, mountains, bays), then `terrain_modify` (raise / set / smooth / noise) for details. Keep the outer ~200 m of the map under water (-20 m or deeper). Check with `terrain_sample` and `render_map` {layer: ""height""}.
4. Water: `ocean_and_beach_topology` (Ocean / Offshore / Oceanside / Beach topology + sand on beaches; players spawn on Beach).
5. Textures and climate: `auto_texture`, then `paint` biomes (e.g. Arctic on high ground, Arid in the south), Forest / Field topology, special splat.
6. Monuments: `monument_list` {available: true} → `monument_place` (fits the land to the monument; one of each). Harbors on the coast, oil rigs offshore, the rest on flat dry land.
7. Paths: `path_create` roads between monuments (apply fits the terrain), rivers from high land to the sea, rails between rail monuments (`rail_snap` the ends).
8. Details: `prefab_search` + `prefab_place` (rock formations, props), `npc_spawner_add`, `vehicle_add`, loot / vending profiles.
9. Check: `validate` (layout, double_check, ch47, cargo, save), `render_map`, `screenshot`. Fix what it reports.
10. `map_save` {path: ""C:/…/name.map""}. Re-open with `map_open` to confirm if you like.

## Rules of thumb
- Map size 1000-6000 m (3000-4500 typical for servers; 1500-2500 for small / test maps).
- Look before and after big changes (`render_map` is cheap; `screenshot` shows 3D).
- Every command = one undo step; `undo` reverts a bad step.
- If a command errors, read its message: it says what to change. `get_log` shows the editor's log.
- Destructive commands (new / open / generate map, deleting many prefabs) may wait for the user to click Allow in the editor.",

        ["coordinates"] = @"# Coordinates, units, grid
- Units: metres. Origin (0, 0) = map centre. **x = east (+) / west (−), z = north (+) / south (−), y = up.** x and z run from −size/2 to +size/2.
- Heights: metres; **sea level is 0** (the ocean surface is always at 0 and cannot be moved). Terrain range −500…+500. Typical: sea bed −20…−60, beaches 0…3, lowland 5…40, hills 40…120, mountains 120…300.
- Rotations: yaw in degrees **clockwise from north** (0 = facing north, 90 = east). Full rotations `rotation {x, y, z}` are Rust/Unity euler angles in degrees, as Unity's Quaternion.Euler: the prefab turns **first by z about the world z (north) axis, then by x about the world x (east) axis, then by y about the world up axis** (quaternion q = qY · qX · qZ; the same as y, then x, then z about the prefab's own turned axes). y is the yaw clockwise from north; positive x tips the prefab's front (north side at yaw 0) down; positive z tips its top towards the west (at yaw 0). Read-backs (prefab_query, prefab_export) give every angle in 0…360 (−30 comes back as 330), x always in 0…90 or 270…360; an x outside that comes back as the same rotation written another way (x 120, y 0, z 0 reads 60, 180, 180).
- Grid (the in-game map grid): square cells of size/floor(size/146.3) ≈ 146 m. Columns A, B, … Z, AA, AB … from west to east; rows 0, 1, 2 … from north to south. A0 = north-west corner. `grid_convert` converts both ways.
- Images from `render_map`: row 0 = north, column 0 = west; metres_per_pixel = size / image width.
- Resolutions: heightmap 2049² samples below 8192 m and 4097² from there on, splat / biome / topology / alpha 2048² from 2050 m up, less on smaller maps. One height step is size/2048 m: 3.9 m at 8000, 1.5 m at 3000.
- Prefab ids: ""m<number>"" for prefabs that came from the map file, ""<n>:<n>"" for new ones; valid until the map is re-opened.",

        ["terrain"] = @"# Terrain
Tools: `terrain_sample`, `terrain_info` (everything stored at one point), `heightmap_set`, `terrain_modify`, `heightmap_import_png`, `procgen_generate`.
- Big shapes: `heightmap_set` with a grid you design (9×9 … 65×65 is plenty), rows north → south, values in metres. It is smoothly interpolated (Catmull-Rom). Border values ≤ −25 make sure the map edge is sea.
- Details: `terrain_modify` ops — raise/lower (amount), set (height), flatten (height, strength), smooth (smooth_radius, iterations), noise (amplitude, noise_scale, octaves, seed), clamp (min/max). Areas: circle (x, z, radius, falloff) / rect (x0, z0, x1, z1) / map. Falloff = soft edge in metres.
- Natural look: big gentle shapes + noise with amplitude 5-20 m and noise_scale 150-600 m, then smooth (radius 6-12 m, 1-2 iterations). Avoid cliffs steeper than ~60° unless you want cliffs.
- Islands: coastlines with gentle slopes (beach 0-3 m over 30-80 m) give good beaches; deep water (−30 m and lower) 200-500 m off the coast for oil rigs and the cargo ship.
- Monuments need flat ground: `monument_place` flattens it for you (terrain stamp). For other buildings use `terrain_modify` op set with a falloff.
- Rivers and roads also change the terrain when created with apply true.
- The ocean surface is fixed at 0. Lakes need terrain below their water and River/Lake topology; the editor shows water where ocean topology is set.",

        ["layers"] = @"# Painted layers (what they mean in the game)
Paint with `paint` {layer, value, area, rules}. Rules (min/max height, min/max slope in degrees) limit painting to matching ground. `layer_sample` reads a layer back as a grid. `mask` (a grid of 0-1 strengths over the area) paints patches and gradients in one call.

## splat — ground texture (8 blended layers)
Dirt, Snow, Sand, Rock, Grass, Forest, Stones, Gravel. Looks, footstep sounds, and part of the server's spawn filters (e.g. grass / forest ground for vegetation, rock / stones for ore nodes). `auto_texture` fills it from height + slope: Sand at the coast, Grass / Forest on flat land, Rock / Stones on slopes, Snow above the snow line.

## biome — climate (5 layers)
Arid (desert: sand, cacti, palms, hot), Temperate (green, deciduous trees), Tundra (cold, conifers, brownish), Arctic (snow, cold, frozen), Jungle (dense jungle vegetation). Decides which trees and plants spawn, ambient colours, temperature. Typical layout: Arid in one part (often the south), Temperate in the middle, Tundra and Arctic in the north / on high ground.

## topology — gameplay flags (on/off per texel, many at once)
Most used:
- Ocean / Offshore / Oceanside — sea, deep sea, shore band (`ocean_and_beach_topology` sets them).
- Beach / Beachside — **player spawn points are on Beach**; no Beach = players can't spawn sensibly.
- Forest / Forestside, Field — where tree and grass populations spawn densely / open fields.
- Road / Roadside, Rail / Railside, River / Riverside, Lake / Lakeside — set by paths; roadside loot (barrels) and other spawns use them.
- Monument — monument grounds (set by the monument terrain stamp).
- Cliff / Cliffside, Summit, Hilltop, Mountain — terrain features.
- Tier0 / Tier1 / Tier2 — resource and loot tier zones (Tier0 = starter, Tier2 = best / most dangerous).
- Mainland, Swamp, Decor, Clutter, Building, Alt — used by spawn and decoration rules.
Buildings you place yourself: paint Building under them (grass and trees stay away) and take Forest and Field off there. Roadside / Railside are bands of about 6 texels beside the path; check their share of the land with `layer_sample` when loot spawns in odd places.
Paint Forest on large temperate / tundra areas you want wooded; leave Field for open ground.

## alpha — terrain holes
mode paint cuts a hole (cave or bunker entrances that come with prefabs), erase fills it. Monuments that need holes set them through their terrain stamp.",

        ["monuments"] = @"# Monuments
Tools: `monument_list` {available: true, query}, `monument_place`, `prefab_query`.
- `monument_place` places the monument and applies its terrain stamp (flattens / raises the ground under it, paints its textures, biome, topology and alpha). One undo step.
- **No doubles**: place each monument once (the tool refuses a second copy unless allow_duplicate). Different sizes / variants (e.g. small and large harbor, oil rig small and large) are different monuments.
- Placement rules:
  - Coast / sea: harbors (cargo ship docks there; 1-2 per map), fishing villages, lighthouses, ferry terminal, oil rigs (offshore in water deeper than ~25 m, 300+ m from the coast, at least ~400 m from other rigs).
  - Flat dry land (≥ 5 m above sea): Launch Site, Airfield, Military Tunnels, Power Plant, Train Yard, Water Treatment, Dome, Satellite Dish, Junkyard, Sewer Branch, Outpost (safe zone), Bandit Camp (safe zone, likes swamp / forest), Ranch / Barn, gas stations, supermarkets, warehouses, mining outposts, quarries.
  - Keep big monuments 150-300 m apart and ≥ 150 m from the map edge; small ones ≥ 60 m apart. Turn them (yaw) so entrances face roads.
- Recommended set for a 3000 m map: 1-2 harbors, Outpost + Bandit Camp, Launch Site, Airfield or Military Tunnels, Power Plant / Train Yard / Water Treatment (1-2 of them), Satellite Dish / Dome, 1-2 oil rigs, 2-3 lighthouses or fishing villages, 4-8 small monuments (gas station, supermarket, warehouse, mining outposts), 2-3 quarries.
- After placing, connect them with roads (`path_create`), then `validate` {checks: [""layout"", ""double_check""]}.",

        ["generator"] = @"# Rust's generator on a map you already have
`procgen_generate` makes a NEW map. `procgen_run_steps` runs chosen steps of the same generator on the OPEN map, so a hand-made landscape can get monuments, rails, tunnels, roads, power lines, cliffs and rocks like a procedural map.

Tools: `procgen_steps` (list with index, what it places, what is already there), `procgen_run_steps`, `bridges_build`, `underground_rail`, `procgen_settings` (keys for settings).

## Order (indices from procgen_steps; they can change with the game, so look them up by description)
1. Save under a new name. `procgen_steps` {}.
2. Water monuments (harbors, fishing villages), then big land monuments, then smaller ones. One call per group, `render_map` after each; `undo` and try another seed when a place is bad.
3. Tunnel entrances, ring rail, tunnels, rail layout, branches and sidings. Run the tunnel step together with the rail layout step if you want tunnel exits up to the surface rails. For tunnels alone: `underground_rail`.
4. Rail terrain. Then tiny monuments, swamps, ruins, ice lakes.
5. Road layout and trails, roadside monuments, road terrain (`paths` = only the new roads), `bridges_build`.
6. Road and rail topology, road and rail texture (`paths` again), road objects, power lines.
7. Caves, underwater labs, cliffs, rocks, decor, offshore things, clutter topology last.
8. Paint your own Forest / Field / Tier / Building topology before the decor and rock steps (they read it), and check it again afterwards.

## Things to know
- Hand-placed prefabs are kept clear (keep_built). Add keep_out areas for free ground you want to keep, e.g. a whole island.
- settings count for that run only. Useful: mon.nodouble (one of each), mon.every (every monument at least once), mon.unique (groups counted as one: '' allows both harbors), mon.more.fishing + .count + .islands, mon.more.stables + .count + .islands, island.multi + island.max + island.rails, rail.grade.on + rail.maxgrade.
- The road / rail Terrain steps reshape the ground along EVERY path of that kind. Without `paths` they also move ground under towns built next to older roads.
- A monument that did not fit is listed in the job's result. Place it with `monument_place`, then connect it with `path_create`.
- Monuments without a road are not reported: compare `prefab_query` ""autospawn/monument"" with the road nodes of `path_list` {nodes: true}.",

        ["paths"] = @"# Roads, rivers, rails, power lines
Tools: `path_create`, `path_edit`, `path_apply`, `path_delete`, `path_list`, `rail_snap`.
- Nodes: list of {x, z} (y optional, default ground) 20-60 m apart; the path is a smooth spline. The name prefix decides the type in the game (""Road 0"", ""River 1"", ""Rail 0"", ""Powerline 0"").
- Roads (width 10 main, 8 side; trails width 4): connect monuments; a ring road around an island plus side roads is classic. Keep slopes under ~15°, avoid water (or cross rivers at right angles), end roads at monument entrances. apply flattens and paints the road and sets Road / Roadside topology.
- Rivers (width 10-40): start inland on higher ground (20-80 m), end in the sea below 0 m. apply runs the generator's river steps: carves the bed downhill, widens downstream, paints and sets River / Riverside. Give them gentle meanders, 15-40 nodes.
- Rails (width 4): very gentle curves (radius ≥ 150 m) and grades (< 3°); connect train stations / rail monuments; `rail_snap` the start and end onto track ends.
- Rivers under roads and rails: `bridges_build` after the terrain is fitted.
- Power lines: straight segments between nodes along roads; no terrain footprint.
- The ocean (cargo ship) route is made by the editor's cargo check / generator; APC routes come with procedural maps.",

        ["prefabs"] = @"# Prefabs
Tools: `prefab_search` (library), `prefab_place` (batch, ≤ 2000 per call), `prefab_query`, `prefab_transform`, `prefab_duplicate`, `prefab_delete`, `prefab_snap` (ground / water / surface), `surface_height`, `prefab_sockets`, `raycast`, `custom_prefab_list` / `custom_prefab_place` / `custom_prefab_save`.
- The user's selection: `selection_get` (""these"", ""the selected ones""), `selection_set` to show them what you mean. `prefab_hide_lock` hides or locks prefabs while you work (editor only). A locked prefab refuses edits by id (move, delete, block_set, snap, group); area / query deletes skip hidden and locked prefabs.
- Names and markers (for a layout converter: player starts, NPC waypoints, spawn spots, ""the boss door""): `prefab_name` {items: [{id, name}]} names a placed prefab; `marker_add` {items: [{name, tag, x, z, y or on_surface, yaw}]} adds a point that is not a prefab (ids ""mk:3""), `marker_list` {tag, name, area}, `marker_move`, `marker_delete`. Tags are free text: spawn, waypoint and npc have their own colours. Both are saved in the RustBuild data of the map, not in the game's prefab list, and `prefab_query` / `prefab_export` show names (`prefab_export` also lists the markers). Names may repeat (waypoint chains: wp_1, wp_2); a warning says so.
- Signs: `text_place` {text, x, y, z, facing, letter_height, both_sides}. White one-sided letters on a dark board; facing points to the reader.
- Place names on the in-game map: `prefab_place` assets/bundled/prefabs/modding/volumes_and_triggers/monument_marker.prefab with `map_category` = the name; `prefab_set_category` {items: [{id, map_category}]} renames it. map_category is the category text of any prefab in the map file (normally Decor); custom prefabs keep the categories they were saved with.
- Many matches: `prefab_query` gives next_offset when there are more than limit; pass it as offset.
- Groups: `group_create`, `group_list`, `group_ungroup`, `group_rename`. In the editor a click on a member selects the whole group; over MCP move, turn or snap a group as one with `prefab_transform` items {""group"": 3, ...} (an `id` item moves that member alone). Building blocks: see topic buildings.
- Search with words in any order (""rock formation"", ""cliff"", ""barrel"", ""sign""); categories: Monument, Rock / Cliff, Vegetation, Prop / Structure, Loot, Spawner, IO, Building, Deployable, Vehicle, Volume, Sign, Effect / Sound, NPC / Animal, Item, Entity.
- Placement: y defaults to the ground; height_offset lifts; yaw clockwise from north; align_to_terrain tilts with the slope; scale (uniform or xyz).
- Copies: `prefab_duplicate` {ids or group} makes an array (count copies, each k × dx / dy / dz further and k × rotate_by degrees turned about the set's pivot) or a mirror image (mirror {axis: ""x"", at: 100} flips east-west across x = 100, yaw → −yaw; axis ""z"" flips north-south, yaw → 180 − yaw; pitch and roll are reflected too). Copies keep grade, skin, wallpapers, entity settings, IO settings and the wires between copied prefabs; a whole group's copies become a new group ""<name> copy"". Handed pieces (L / U / spiral stairs, left / right parts) can't be mirrored by turning them: notes names them (and the game's other-hand prefab when there is one). One undo step; returns the new ids.
- Building on prefabs (dungeons and arenas on admin rocks or foundations above the terrain): the terrain height is wrong there. `surface_height` {points} gives the first solid surface straight down (a prefab top or the terrain, with its slope and the prefab hit); `prefab_place` items with `on_surface: true` stand on it (height_offset lifts, from_y starts the ray under a roof or upper floor); `prefab_snap` {to: ""surface""} drops placed prefabs onto what is below them (ignoring themselves and their group). Surfaces are the drawn shapes of prefabs with walkable colliders; trigger volumes and invisible collider shapes don't count.
- Good decor: rock formations and cliffs on slopes and coasts (partly buried: height_offset −1…−3), ice sheets in Arctic water, props near monuments. Don't place trees by hand in large numbers — the server spawns trees from biome + topology.
- Sizes: `prefab_search` {with_size: true} gives each prefab's model size (x, y, z m at scale 1); `prefab_query` {with_bounds: true} gives placed prefabs' world boxes (bounds min / max / size, with their rotation and scale). Both measure at most 20 new prefabs per call (size_uncached / bounds_uncached say how many are left: call again).
- Volumes (prevent_building, water volumes…) are boxes: their scale is their size in metres.
- Entities: `prefab_search` and `prefab_query` results carry entity: true for server entities (building blocks, doors, deployables, loot containers, IO, turrets…), the prefabs a plugin can spawn at run time; false is static map decor (rocks, cliffs, static building parts, props), which only exists in the map file. `prefab_search` {entity: true} lists only entities.
- Export: `prefab_export` {ids, or an area as prefab_query, path} writes placed prefabs as JSON for tools outside the editor (position, Unity euler rotation, scale, prefab id, entity flag, group, block grade / skin / wallpapers, entity settings, IO outputs by target id). Without path the JSON is the reply (≤ 2000 prefabs); with a .json path it is written to that file.
- `validate` double_check finds floating / buried prefabs.
- Seeing around a point: `raycast` casts rays in any direction (up to 5000 per call, compact true for just distances) and returns the first prefab or terrain each hits. Use it for what pictures and height samples can't tell you: is there a wall or a closed door between two points (cast sideways at about 0.2 m and 1 m above the floor, both ways), how much headroom a floor has (cast up), whether a ring of cliffs, rocks or fence around an area is closed (cast outward every metre or so at a few heights), what is under a roof or bridge (cast down with ignore_ids for the roof), how far a prefab is from a wall. back = the ray started inside the shape it hit (inside a rock or foundation), so a point with a back hit is not open space.",

        ["towns"] = @"# Towns, landmarks and houses to walk into
Made from props and the cubes under assets/bundled/prefabs/modding/cubes/ (1 m at scale 1: scale = size in metres).
- One region per round: ground, landmarks, houses, streets, signs, pictures, `map_save` under a new name. Pick the few landmarks people recognise a place by, keep their directions to each other, shrink the distances.
- Look for a Rust prop first (`prefab_search` {with_size: true}): one truck, crane, boat or cabin replaces dozens of cubes. Vary height, material and roof from a short list per town.
- Fit the ground to each building: flat over the footprint plus 2-4 m, then a soft slope. On a hillside each house gets its own pad. Everything touches the ground or something that stands on it.
- Rooms: four walls, floor and ceiling, never one solid block with furniture in it. Door openings of at least 1.2 x 2.2 m, 2.7 m of height. Test with `raycast` at 0.5, 1 and 1.5 m above the floor: from outside to every piece of furniture, again after joining or removing cubes.
- Doors and other entities are drawn at scale 1 in the game whatever their scale in the map: build the opening to fit them.
- Furniture: measure once where the backrest is (rays from above). chair_a, decorative_bench_b and bulky_apartment_sofa have it at local -z. Backs go to the wall, chairs to their desk.
- Flicker: two visible faces in one plane, looking the same way, need at least 0.01 m between them (0.005 m is not enough), glass and equal materials too. Never place a prefab twice in one spot.
- Signs: `text_place`; rays 6 m out from the letters must meet nothing. Place names: monument_marker with map_category.
- Rocks (rock_formation_*, cliff_*) are shells, open at the back and the bottom. Every edge of the opening goes into the ground, also on the downhill side: lean the rock with the slope and lower it. Check again after every change of the ground.
- Rivers are drawn at their node height: give them a bed, banks up to the water's edge and a level in the water map. Waterfalls stand in front of the cliff.
- Building topology under the town, no Forest or Field there. Then look at it from eye height in every street, and go through every door.",

        ["buildings"] = @"# Building blocks (foundations, walls, floors, roofs, stairs…)
Tools: `block_skins`, `block_info`, `block_set`, `block_sockets`, `block_attach`; `prefab_place` items take grade / skin / colour too.
- Build with the planner's sockets instead of working out offsets: place the first foundation (prefab_place), then `block_sockets` {id} lists its attach points (index, name, side north / east / top…, position, free, attachable: the blocks that fit) and `block_attach` {to_id, socket, path: ""wall"", grade, skin} builds the next block on one exactly as the in-game planner would, re-joining trims and corner caps of it and its neighbours. Walls go on a foundation's wall-female sockets, floors on a wall's top, stairs on a foundation's or floor's block-female socket. A taken socket or a block that doesn't fit is refused with the planner's reason (""Socket occupied"", ""Not enough space (…)"", ""Too deep in terrain""); ignore_rules true snaps without the rules (foundations off the ground). rotate turns blocks the planner turns with R; from {x, y, z} is where the builder stands, which decides the facing of blocks the planner points at the aim.
- Place the block entities from `assets/prefabs/building core/…` (e.g. wall/wall.prefab, foundation/foundation.prefab) on the 3 m building grid; the editor draws each block with its grade's model.
- Grades: twig, wood, stone, metal, toptier. Skins belong to one grade (Wood: Frontier, Gingerbread; Stone: Adobe, Brick, Brutalist, Jungle, Crypt; Metal: Shipping Container with a colour; Top Tier: Space Station) — `block_skins` lists them, `block_info` shows what one block can take.
- `block_set` {ids, grade, skin} changes many blocks in one undo step; set the grade and skin together when the skin belongs to another grade.
- Wallpapers: wallpaper_soft (inside) / wallpaper_hard (outside) on walls, floors and ceilings: ""none"", ""plain"" or a wallpaper from `block_skins` {wallpapers: true}.
- The grade is saved with the block; skins, colours and wallpapers are saved in the RustBuild data and applied on a server by the RustBuildHelper plugin.",

        ["entities"] = @"# Entities (spawners, vehicles, loot, vending, IO)
- `npc_spawner_add` {x, z, type: Scientist|Peacekeeper|HeavyScientist|JunkpileScientist|Bandit|Murderer|Scarecrow, respawn_min/max seconds}.
- `vehicle_add` {path (""list"" lists them), x, z, yaw} — minicopters, boats (y 0 on water), cars, trains.
- `loot_profile_set` / `vending_profile_set` store profiles in the map; `profile_assign` gives placed loot containers / vending machines a profile (applied on the server by the helper plugin).
- IO: `io_slots` {id} lists inputs / outputs; `io_connect` wires an output to an input (same type: power / fluid / industrial).
- Per-entity settings (the Entity Data window and the IO panel): `entity_info` {ids} shows them and which ones a prefab takes (settable); `entity_set` changes them in one undo step:
  - skin: workshop skin id of any entity (building blocks use `block_set`);
  - code: a code lock's 4-digit code ("""" = no code, unlocked);
  - respawn_min / respawn_max: minutes until a loot container or vending machine comes back (0 = the game's time);
  - images: sign pictures per slot from image_path (a local PNG / JPG / GIF / WebP / BMP) or image_url (saved with the map, downloaded by the editor and the server plugin), with fit (crop / fit / stretch) and rotation (degrees clockwise); remove true clears a slot;
  - io: IO settings for the entity's class: timer_length, frequency, branch_amount, door_effect, access_level, counter_target, counter_passthrough, floors, power_time, power_amount, unlimited_ammo, peacekeeper, turret_weapon, rc_identifier, phone_name, bookmarks, static.
  The server's RustBuildHelper plugin applies skins, images, codes and respawn times; IO settings are saved in the map's IO data.",

        ["checks"] = @"# Checking your map
- `validate` checks: layout (duplicates, monuments in water / at the edge, missing harbor / safe zone / beach / ocean topology, roads), double_check (floating and buried prefabs, alpha holes; fix true repairs), ch47 (Chinook landing at oil rigs), cargo (cargo ship route to every harbor), apc (Bradley route), save (save + reload round trip).
- `render_map` — top-down picture with grid and monument names (layer height / biome / topology to inspect layers; topology_layer ""Beach"" shows one layer).
- `screenshot` — 3D view; move the camera with look_at + distance + pitch. It has the editor window's shape (often a wide strip) unless you give image_height, aspect (""16:9"", ""1:1"") or fov (vertical, degrees): then it is rendered off screen at that size (≤ 1920 × 1920) with the same camera, lighting and water, e.g. {""width"": 1280, ""height"": 720}.
- `map_info`, `map_statistics`, `get_log`.
- Towns and landmarks: what players see up close (walk-in rooms, flicker, signs, seats, open rocks) is in topic towns.
- A new check of your own counts only after it has found a fault you know is there. When the user reports one fault, look for all others with the same cause.",

        ["limits"] = @"# Limits and performance
- Map size 1000-6000 m (larger needs the server helper plugin). Bigger maps make every whole-map operation slower (4000 m ≈ 4× the work of 2000 m).
- Prefabs: procedural maps have ~10k (2000 m) to ~60k (4500 m). Over ~150k is heavy for players. prefab_place takes ≤ 2000 per call.
- Paths ≤ 5000 nodes each. Heightmap grids ≤ 513 × 513 values.
- Long commands (procgen 20-90 s, opening big maps, checks) return a job: `job_wait` {job_id}. While one runs, other edits wait (""Busy"").
- Read-only mode (set by the user) allows only reading tools. Co-op viewers can't edit.
- Commands that replace the map or delete many prefabs may need the user's OK in the editor (2 min timeout).",

        ["examples"] = @"# Worked examples

## A. 3000 m island with 2 harbors, roads and a river (from scratch)
1. `map_new` {""size"": 3000, ""base_height"": -30}
2. `heightmap_set` {""grid"": 9×9 rows, border −35, coast ring −5…2, inland 15…60, a ridge 90-140 in the north}
3. `terrain_modify` {""op"": ""noise"", ""shape"": ""map"", ""amplitude"": 12, ""noise_scale"": 400, ""octaves"": 4, ""seed"": 3} then {""op"": ""smooth"", ""shape"": ""map"", ""smooth_radius"": 8, ""iterations"": 1}
4. `render_map` {""layer"": ""height""} — look at the coastline; adjust with terrain_modify.
5. `ocean_and_beach_topology` {""beach_height"": 4}
6. `auto_texture` {""snow_line"": 150}; `paint` {""layer"": ""biome"", ""value"": ""Tundra"", ""shape"": ""rect"", ""x0"": -1500, ""z0"": 500, ""x1"": 1500, ""z1"": 1500, ""falloff"": 300}; `paint` {""layer"": ""topology"", ""value"": ""Forest"", ""shape"": ""circle"", ""x"": -400, ""z"": 200, ""radius"": 350, ""rules"": {""min_height"": 8, ""max_slope"": 25}}
7. `monument_list` {""available"": true, ""query"": ""harbor""} → `monument_place` harbor 1 on the west coast and harbor 2 on the east coast (x, z where the ground is about 0 m, yaw so the dock faces the sea); then Outpost, Launch Site, a gas station, a supermarket on flat land.
8. `path_create` {""type"": ""Road"", ""nodes"": [...harbor 1 … outpost … launch site … harbor 2]}
9. `path_create` {""type"": ""River"", ""nodes"": [from the northern ridge (~60 m) winding south-east to the sea]}
10. `validate` {""checks"": [""layout"", ""double_check"", ""cargo""]}, fix issues.
11. `render_map` {} and a few `screenshot`s; `map_save` {""path"": ""C:/maps/island3000.map""}.

## B. Quick complete map, then customise
1. `procgen_settings` {""filter"": ""island""} to see options.
2. `procgen_generate` {""size"": 2000, ""seed"": 42, ""settings"": {""island.multi"": ""true"", ""island.max"": ""3""}} → `job_wait`.
3. `map_info` {} / `render_map` {} — then move, add or remove monuments, add rails, paint biomes.
4. `validate` {} and `map_save` {""path"": ""…""}.

## C. Fix up an existing map
`map_open` → `validate` → for each issue: prefab_transform / prefab_delete / terrain_modify / paint → `validate` again → `map_save` with a new path.",
    };

    string McpToolDoc(McpTool t, bool full)
    {
        var sb = new StringBuilder();
        sb.Append("### ").Append(t.Name).Append(" — ").Append(t.Title);
        var flags = new List<string>(); if (t.Edit) flags.Add("edits the map"); if (t.Destructive) flags.Add("may ask the user"); if (t.NeedsMap) flags.Add("needs an open map");
        if (flags.Count > 0) sb.Append("  (").Append(string.Join(", ", flags)).Append(')');
        sb.Append('\n').Append(t.Desc).Append('\n');
        var props = t.Schema["properties"] as JsonObject;
        var req = (t.Schema["required"] as JsonArray)?.Select(x => (string)x).ToHashSet() ?? new HashSet<string>();
        if (props != null && props.Count > 0)
        {
            sb.Append("Arguments:\n");
            foreach (var kv in props)
            {
                var s = kv.Value as JsonObject;
                string type = (string)s?["type"] ?? (s?["oneOf"] != null ? "number|object" : "any");
                if (type == "array") type = "list";
                sb.Append("- ").Append(kv.Key).Append(" (").Append(type).Append(req.Contains(kv.Key) ? ", required" : "").Append(')');
                if (s?["enum"] is JsonArray en) sb.Append(" one of ").Append(string.Join("|", en.Select(e => (string)e)));
                if (s?["default"] != null) sb.Append(" default ").Append(s["default"].ToJsonString());
                if (full || s?["description"] != null) { var d = (string)s?["description"]; if (!string.IsNullOrEmpty(d)) sb.Append(": ").Append(d); }
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    string McpCommandReference()
    {
        var sb = new StringBuilder("# Command reference (generated from the live tool list)\n\nEvery command also accepts wait_seconds (0-120): how long to wait before returning a job id (default 20).\n");
        foreach (var g in _mcpTools.GroupBy(t => t.Cat))
        {
            sb.Append("\n## ").Append(g.Key).Append('\n');
            foreach (var t in g) sb.Append('\n').Append(McpToolDoc(t, false));
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- resources
    JsonArray McpResourceList()
    {
        var arr = new JsonArray();
        foreach (var t in McpGuideTopics)
            arr.Add(new JsonObject { ["uri"] = "rustbuild://guide/" + t, ["name"] = "guide-" + t, ["title"] = "Guide: " + t, ["description"] = t == "overview" ? "Start here: how a Rust map is built, step by step." : $"Map-building guide: {t}.", ["mimeType"] = "text/markdown" });
        arr.Add(new JsonObject { ["uri"] = "rustbuild://reference/commands", ["name"] = "command-reference", ["title"] = "Command reference", ["description"] = "Every tool with its arguments (generated from the live tool list).", ["mimeType"] = "text/markdown" });
        arr.Add(new JsonObject { ["uri"] = "rustbuild://map/info", ["name"] = "map-info", ["title"] = "Open map", ["description"] = "Live information about the open map (size, heights, monuments, paths).", ["mimeType"] = "application/json" });
        arr.Add(new JsonObject { ["uri"] = "rustbuild://editor/status", ["name"] = "editor-status", ["title"] = "Editor status", ["description"] = "Live editor status.", ["mimeType"] = "application/json" });
        arr.Add(new JsonObject { ["uri"] = "rustbuild://map/render", ["name"] = "map-render", ["title"] = "Map image", ["description"] = "Top-down map image (1024 px PNG) of the open map.", ["mimeType"] = "image/png" });
        return arr;
    }

    JsonObject McpResourceRead(string uri)
    {
        if (uri == null) return null;
        JsonObject Text(string mime, string text) => new() { ["uri"] = uri, ["mimeType"] = mime, ["text"] = text };
        if (uri.StartsWith("rustbuild://guide/")) { string t = uri.Substring("rustbuild://guide/".Length); return McpGuideTopics.Contains(t) ? Text("text/markdown", McpGuide(t)) : null; }
        if (uri == "rustbuild://reference/commands") return Text("text/markdown", McpCommandReference());
        if (uri == "rustbuild://map/info" || uri == "rustbuild://editor/status")
        {
            var r = McpOnMain(() => Task.FromResult(McpResult.Of(uri == "rustbuild://map/info" ? McpMapInfo(true) : McpStatusJson())));
            if (!r.Wait(30000)) return Text("application/json", "{\"error\":\"editor busy\"}");
            return Text("application/json", r.Result.Structured?.ToJsonString(McpJsonOpts) ?? "{}");
        }
        if (uri == "rustbuild://map/render")
        {
            var r = McpOnMain(async () =>
            {
                if (_world == null) return McpResult.Err("no map");
                var o = new RmOpts { Res = 1024 };
                var snap = RmSnapshot(o, o.Res);
                var img = await Task.Run(() => RmRender(snap, o));
                return new McpResult().AddImage(McpEncode(img, 1024, "png", out _), "image/png");
            });
            if (!r.Wait(60000) || r.Result.IsError) return Text("text/plain", "no map open");
            return new JsonObject { ["uri"] = uri, ["mimeType"] = "image/png", ["blob"] = (string)r.Result.Content[0]["data"] };
        }
        return null;
    }

    // ---------------------------------------------------------------- prompts
    JsonArray McpPromptList() => new(
        new JsonObject
        {
            ["name"] = "build_full_map", ["title"] = "Build a complete map",
            ["description"] = "Plan and build a complete, playable Rust map from scratch with the editor's tools.",
            ["arguments"] = new JsonArray(
                new JsonObject { ["name"] = "size", ["description"] = "Map size in metres (1000-6000), e.g. 3000", ["required"] = true },
                new JsonObject { ["name"] = "theme", ["description"] = "Style / idea, e.g. \"two islands, snowy north, desert south\"", ["required"] = false },
                new JsonObject { ["name"] = "save_path", ["description"] = "Where to save the .map file", ["required"] = false }),
        },
        new JsonObject
        {
            ["name"] = "review_map", ["title"] = "Review the open map",
            ["description"] = "Check the open map (validation, images, layout rules) and report or fix problems.",
            ["arguments"] = new JsonArray(new JsonObject { ["name"] = "fix", ["description"] = "\"yes\" to fix the problems found, \"no\" to only report", ["required"] = false }),
        },
        new JsonObject
        {
            ["name"] = "procedural_then_customise", ["title"] = "Generate, then customise",
            ["description"] = "Generate a procedural map with chosen settings, then customise it.",
            ["arguments"] = new JsonArray(
                new JsonObject { ["name"] = "size", ["description"] = "Map size in metres", ["required"] = true },
                new JsonObject { ["name"] = "changes", ["description"] = "What to change after generating", ["required"] = false }),
        });

    JsonObject McpPromptGet(string name, JsonObject args)
    {
        string A(string k, string d) => args?[k] is JsonNode n ? ((string)n ?? d) : d;
        string text;
        switch (name)
        {
            case "build_full_map":
                text = $"Build a complete, playable Rust map of {A("size", "3000")} m with the Rust Build tools. Theme: {A("theme", "your choice — a natural-looking main island with smaller islands")}.\n" +
                       "1. Call get_guide with topics overview, terrain, layers, monuments and paths, and editor_status.\n" +
                       "2. Write a short plan: land shape, biome layout, the monument list with positions, road network, rivers, rails.\n" +
                       "3. Build it step by step (map_new → heightmap_set / terrain_modify → ocean_and_beach_topology → auto_texture + paint → monument_place → path_create → details).\n" +
                       "4. After each stage look at render_map (and a screenshot now and then) and correct mistakes (undo is one step per command).\n" +
                       "5. Run validate and fix its issues.\n" +
                       $"6. Save with map_save to {A("save_path", "a path the user gives you (ask if none)")} and report what you built.";
                break;
            case "review_map":
                text = "Review the open Rust map. Call get_guide topic checks, then map_info, validate (all checks) and render_map; take screenshots of problem areas. " +
                       "List the problems by importance (gameplay first: spawns, monument placement, roads, cargo / CH47 routes, then looks). " +
                       (A("fix", "no").StartsWith("y", StringComparison.OrdinalIgnoreCase) ? "Then fix them one by one, re-running validate at the end, and save with map_save to a new file name." : "Only report; don't change the map.");
                break;
            case "procedural_then_customise":
                text = $"Generate a {A("size", "3000")} m procedural map: read procgen_settings, choose a seed and settings, run procgen_generate and job_wait. " +
                       $"Then look at it (map_info, render_map) and customise it: {A("changes", "improve the road network and add a few extra monuments where there is room")}. Validate and save with map_save.";
                break;
            default: return null;
        }
        return new JsonObject
        {
            ["description"] = name,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } }),
        };
    }
}
