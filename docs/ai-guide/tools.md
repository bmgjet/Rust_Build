# All commands by purpose

Arguments and examples: `help` {tool}, or `get_guide` {topic: "commands"}. **Bold** arguments are required.

## Editor, files, undo

| Command | What it does | Arguments |
| --- | --- | --- |
| `editor_status` | Short status of the editor: version, whether a map is open (file, size, prefab and path counts), read-only mode, co-op role, busy state and undo depth | none |
| `map_new` | Create a new empty map (replaces the open map; unsaved changes are lost) | **size**, base_height |
| `map_open` | Open a .map file (replaces the open map; unsaved changes are lost) | **path** |
| `map_save` | Save the map | path, overwrite |
| `map_info` | Everything about the open map: size, terrain resolutions, height range and land share, grid (cells and cell size), prefab count and most used prefabs, monuments (name, position, grid cell), paths (name, type, nodes, length), file | details |
| `map_statistics` | The editor's Map Statistics text (prefab counts by category, entities, paths, terrain layer coverage) | none |
| `grid_convert` | Convert between map grid cells and coordinates | cell, x, z |
| `undo` | Undo the last command(s) | steps |
| `redo` | Redo undone command(s) | steps |
| `undo_history` | The undo history (oldest first) and the current position | none |
| `get_log` | Recent lines of the editor's log (Help ▸ Console): what commands did, warnings and errors | lines, level, contains |
| `quit` | Close the editor cleanly after the current command | none |
| `get_guide` | READ THIS FIRST. The guide to building a Rust map with this editor | topic |
| `help` | Full description and argument list of one tool | **tool** |
| `job_wait` | Wait until a long-running command finishes and return its result | **job_id**, timeout_seconds |
| `job_list` | List running and recently finished jobs (id, command, state, progress, seconds) | none |

## Generator

| Command | What it does | Arguments |
| --- | --- | --- |
| `procgen_settings` | List the procedural generator's settings (the Tools ▸ Generation ▸ New Procedural Map window): key, label, type, current value, default, range, tip | filter |
| `procgen_generate` | Generate a complete map with Rust's own world generator (terrain, biomes, textures, topology, monuments, roads, rivers, rails, power lines, decor) and open it | **size**, seed, settings |
| `procgen_steps` | The steps of Rust's own map generator in the order they run (index, type, what it does, prefab folder, count and spacing), and what each one already left on the open map | none |
| `procgen_run_steps` | Run chosen steps of Rust's own generator on the OPEN map: monuments, ring rail, rail lines, train tunnels, roads to the monuments, power lines, cliffs, rocks, decor, road / rail / cliff / clutter topology | **steps**, seed, settings, keep_built, margin, keep_out, join_paths, paths, rerun_rules |
| `bridges_build` | Find every road and rail that crosses a River path and put a bridge there (the generator's Bridges step): a deck on piers above the water, ramps, the river bed cut free again under it, the road split at the deck, the rail lifted onto it | roads, rails, clearance, style, paths |
| `underground_rail` | Build the train tunnels under the map with Rust's own tunnel generator: tunnels, a station under every tunnel entrance and the stairs up to it | seed, density, islands, sea_depth, sea_length, add_entrances, keep_built |

## Terrain and layers

| Command | What it does | Arguments |
| --- | --- | --- |
| `terrain_sample` | Read ground heights (m, sea level 0) | points, samples, decimals, shape, x, z, radius, x0, z0, x1, z1 |
| `terrain_info` | Read everything the map stores at one point, like the editor's Terrain Sampler: ground height and slope, water (underwater depth, water map), the 8 splat weights and the biome weights (0-1, sorted, highest first), every topology flag set, custom topology bits, alpha (hole or not), the nearest path (name, kind, width, distance to its centre line), nearest prefab and nearest monument, and the map cell of each layer | **x**, **z** |
| `layer_sample` | Read a painted layer over an area as samples × samples values, rows from north to south, columns from west to east (default: the whole map at 33 × 33) | **layer**, value, samples, shape, x, z, radius, x0, z0, x1, z1 |
| `terrain_modify` | Change ground height in a circle, rectangle or the whole map, with a soft edge (falloff, m) | **op**, shape, x, z, radius, x0, z0, x1, z1, falloff, amount, height, strength, smooth_radius, iterations, amplitude, noise_scale, octaves, seed, min_height, max_height |
| `heightmap_set` | Shape terrain from a small height grid you design: grid = rows of heights in metres, first row = north edge, first value of a row = west edge (2-513 values per side; it is smoothly interpolated onto the full heightmap) | **grid**, mode, shape, x, z, radius, x0, z0, x1, z1, falloff |
| `heightmap_import_png` | Import a heightmap picture (PNG, 8 or 16-bit greyscale, any size; black = min_height, white = max_height) over the whole map, the same as File ▸ Import ▸ Heightmap | **path**, min_height, max_height, mode, auto_texture, clear |
| `paint` | Paint one terrain layer in an area, optionally only where height / slope rules match | **layer**, **value**, mode, opacity, shape, x, z, radius, x0, z0, x1, z1, falloff, rules, mask |
| `auto_texture` | Texture the ground from height and slope (sand at the coast, grass and forest on flat land, rock on steep slopes, snow above snow_line), the same as Tools ▸ Terrain ▸ Auto-Texture | only_empty, snow_line, snow_ramp, shape, x, z, radius, x0, z0, x1, z1 |
| `ocean_and_beach_topology` | Mark the sea for the game from the current heights (run after the terrain is final) | offshore_depth, oceanside_height, beach_height, beach_max_slope, paint_sand |

## Prefabs

| Command | What it does | Arguments |
| --- | --- | --- |
| `prefab_search` | Search the Rust prefab library (every prefab the game has) | query, category, limit, offset, entity, with_size |
| `prefab_place` | Place one or many prefabs (up to 2000 per call, one undo step) | **items**, stamp_terrain |
| `prefab_query` | List prefabs placed on the map, filtered by area (circle / rect / map), path words and/or category | query, category, shape, x, z, radius, x0, z0, x1, z1, limit, offset, map_category, with_bounds, name |
| `prefab_transform` | Move, rotate or scale placed prefabs by id (one undo step) | **items** |
| `prefab_duplicate` | Copy placed prefabs, one undo step; returns the new ids | ids, group, count, dx, dy, dz, rotate_by, mirror |
| `prefab_snap` | Put prefabs' origins on the ground (terrain or sea bed), on the water surface (sea, lakes, rivers, prefab pools), like the Inspector's snap buttons, or on the surface below them (to surface: the first prefab top or terrain under the origin, as surface_height; the prefab itself and the other members of its group are ignored, and the ray starts 1 m above the origin unless from_y is given); one undo step | ids, to, from_y, height_offset |
| `text_place` | Write a sign with Rust's letter prefabs: dark board, chosen facing and letter height, copy on the back | **text**, **x**, **y**, **z**, **facing**, letter_height, both_sides, board, board_depth |
| `prefab_set_category` | Set the category text placed prefabs carry in the map file (one undo step) | **items** |
| `prefab_name` | Give placed prefabs a name that is saved with the map (the RustBuild data, not the game's prefab list) and shows in prefab_query and prefab_export, for example the door a layout converter should lock ("boss_door") | **items** |
| `prefab_delete` | Delete prefabs (one undo step): by ids, or every prefab in an area / matching query words / category (at least one filter) | ids, query, category, shape, x, z, radius, x0, z0, x1, z1 |
| `prefab_export` | Export placed prefabs as JSON for tools outside the editor (a layout converter): by ids, by area (shape circle / rect, as prefab_query) or the whole map (default), optionally filtered by query words / category | ids, query, category, shape, x, z, radius, x0, z0, x1, z1, path, overwrite |
| `prefab_components` | What a prefab from the library is made of: nodes, colliders, triggers, lights, particle systems with their values and their place from the root; filters by node name, class and value. For prefabs without a model |
| `prefab_sockets` | Join points of modular prefabs (rail pieces, sewer tunnels, underwater lab modules, train tunnel cells and stairs), as View ▸ Show Sockets draws them: name, type, male / female, position and forward direction | id, path |
| `prefab_hide_lock` | Hide prefabs (invisible, can't be clicked) or lock them (visible, can't be selected, moved or deleted), like Edit ▸ Hide / Lock | ids, all, hidden, locked |
| `surface_height` | Height of the first solid surface straight down at each point: the top of a prefab (foundation, floor, rock, cliff, deployable…) or the terrain, whichever is higher (up to 500 points) | **points**, from_y, ignore_ids |
| `raycast` | Cast rays in any direction and return the first solid each one hits (up to 5000 rays per call) | **rays**, ignore_ids, only_ids, terrain, compact |

## Monuments and custom prefabs

| Command | What it does | Arguments |
| --- | --- | --- |
| `monument_list` | Monuments: the ones placed on this map (id, name, position, grid cell) and, with available true, every monument prefab you can place (path + map name, e.g | available, query, with_size |
| `monument_place` | Place a monument and fit the land to it (its terrain stamp: flattens / raises the ground, paints its textures, biome, topology, alpha holes), one undo step | path, name, **x**, **z**, yaw, y, terrain, allow_duplicate |
| `custom_prefab_list` | List the custom prefab files (.prefab) in the editor's custom prefabs folder (groups of prefabs, optionally with terrain, saved by users) | none |
| `custom_prefab_place` | Place a custom prefab (a saved group, with its terrain if it has one) at x, z, one undo step | **file**, **x**, **z**, yaw, apply, height_mode |
| `custom_prefab_save` | Save prefabs as a custom prefab file in the custom prefabs folder (Save Selection as Custom Prefab / Create Custom Prefab), so custom_prefab_place can place copies | **name**, ids, region, copy, group, overwrite |

## Paths

| Command | What it does | Arguments |
| --- | --- | --- |
| `path_list` | Roads, trails, rivers, rails and power lines on the map (name, type, node count, length, width, ends); with nodes true also every node | nodes, name |
| `path_create` | Create a road, trail, river, rail or power line from nodes (one undo step, including the terrain fit) | width, inner_padding, outer_padding, inner_fade, outer_fade, terrain_offset, **type**, **nodes**, name, apply, river |
| `path_edit` | Change a path's nodes (replace the whole list) and/or its width and shoulders (one undo step) | width, inner_padding, outer_padding, inner_fade, outer_fade, terrain_offset, **name**, nodes, apply |
| `path_delete` | Delete a path by name (one undo step; the terrain it already changed stays — undo the creation instead to remove that too) | **name** |
| `path_apply` | Fit the terrain to an existing path (Path Tools ▸ Apply to Terrain; rivers: Apply River) | **name**, height, splat, topology, river |
| `rail_snap` | Snap the start or end node of a rail path to the nearest rail connection within 250 m: another rail's node, the track end of a rail prefab (train station, rail monument) or a monument's rail connection point, with the server's join rules (within 0.1 m / 10°) | **name**, node, align |

## Groups, selection, markers

| Command | What it does | Arguments |
| --- | --- | --- |
| `group_create` | Make prefabs one named group (as Save Selection ▸ Group them together): clicking any member selects all of them, so they move, turn and scale as one | ids, **name** |
| `group_list` | Groups on the map (made with group_create, Group them together, or by placing a custom prefab): group number, name, member count and, with members true, the member ids | members |
| `group_ungroup` | Split a group back into separate prefabs (Ctrl+Shift+G), one undo step | **group** |
| `group_rename` | Give a group a new name (saved in the map) | **group**, **name** |
| `selection_get` | The prefabs selected in the editor (what the user clicked or box-selected), primary (gizmo) one first: id, path, position, rotation, scale, group | full, limit |
| `selection_set` | Select prefabs in the editor so the user sees them (the gizmo goes to the first) | **ids**, mode |
| `marker_add` | Add named points that are not prefabs (player starts, NPC waypoints, spawn spots), saved with the map in the RustBuild data and listed by prefab_export | **items** |
| `marker_list` | Markers on the map (marker_add): id, name, tag, x, y, z, rotation | tag, name, shape, x, z, radius, x0, z0, x1, z1 |
| `marker_move` | Change markers by id ("mk:3") or by name (every marker with that name) | **items** |
| `marker_delete` | Delete markers by ids ("mk:3"), by tag (every marker with it) or by name (every marker with that name) | ids, tag, name |

## Building blocks

| Command | What it does | Arguments |
| --- | --- | --- |
| `block_skins` | Building block grades and the DLC skins of each grade (id, name, whether it takes a Shipping Container colour), the number of container colours, and with wallpapers true the wallpaper skins per kind (wall, flooring, ceiling) | wallpapers |
| `block_info` | Grade, skin, container colour and wallpapers of building blocks, and the skins each block can take at its grade | ids |
| `block_set` | Change building blocks, one undo step: grade (twig, wood, stone, metal, toptier or 0-4), skin (id or name from block_skins; 0 or "default" = the grade's own look), colour (Shipping Container skin only: 1-N, 0 = random as in the game), wallpaper_soft / wallpaper_hard ("none", "plain", or a wallpaper id or name) | items, ids, grade, skin, colour, wallpaper_soft, wallpaper_hard |
| `block_sockets` | Sockets of a placed building block, from the building planner: index, name, kind (socket class), male / female, world position x, y, z and forward direction, side (compass side of the block it sits on, or top / bottom / centre), used (another block joins there) with used_by ids, free (a new block can go there: a female attach point that is not taken) and attachable (the blocks the planner can put there) | **id**, all, attachable |
| `block_attach` | Build a new block on a socket of a placed building block with the building planner's own placement, as clicking that socket in the planner does: the block joins exactly (no offsets to work out), then it and its neighbours are re-joined (trims, corner caps, roof joins) | **to_id**, **socket**, **path**, grade, skin, rotate, from, ignore_rules |

## Entities

| Command | What it does | Arguments |
| --- | --- | --- |
| `npc_spawner_add` | Add an NPC spawner (saved in the map's NPC data; spawns that NPC type on the server) | **x**, **z**, type, respawn_min, respawn_max |
| `vehicle_add` | Add a vehicle spawn point (saved in the map's vehicle data) | **path**, x, z, yaw, height_offset, y |
| `loot_profile_set` | Create or replace a custom loot profile stored in the map (used by the server helper plugin for loot containers assigned to it with profile_assign) | **name**, **items**, spawn_min, spawn_max, respawn_min, respawn_max |
| `vending_profile_set` | Create or replace a vending machine profile stored in the map | **name**, **items** |
| `profile_assign` | Give placed loot containers (kind loot) or vending machines (kind vending) a profile made with loot_profile_set / vending_profile_set; profile "" removes it | **ids**, **kind**, **profile** |
| `io_slots` | Inputs and outputs of an electric / IO prefab (index, name, type) and what they are connected to | **id** |
| `io_connect` | Connect an output slot of one IO prefab to an input slot of another (same slot type), one undo step — like wiring in the game | **from_id**, **output**, **to_id**, **input** |
| `entity_info` | Per-entity settings of placed prefabs, as the Entity Data window and the IO panel show them: skin (workshop skin id), code (code locks), respawn_min / respawn_max (minutes; loot containers and vending machines; 0 = the game's time), sign (paintable signs: kind, texture size, slots, and the images per slot with fit, rotation and url or bytes), io (IO entities: timer length, RF frequency, branch amount, door controller action… for its class), and settable (the entity_set fields that apply) | ids |
| `entity_set` | Change per-entity settings (one undo step), as the Entity Data window and the IO panel do: skin (workshop skin id or link; 0 = default), code (code locks: 4 digits, "" = no code, unlocked), respawn_min / respawn_max (minutes, loot containers and vending machines; 0 = the game's time), images (signs: per slot an image_path to a local picture or an image_url, with fit and rotation, or remove true), io {…} (IO entities: timer_length, frequency, branch_amount, door_effect, access_level, counter_target, … — entity_info lists the ones a prefab takes) | items, ids, skin, code, respawn_min, respawn_max, images, io |

## Cut scenes (Rust Royale)

| Command | What it does | Arguments |
| --- | --- | --- |
| `scene_open` | Open a cut scene (.json) in the Scene Creator, or start a new one at what the view shows; returns the shots and what is wrong in the file | path, new |
| `scene_get` | The JSON of the open scene, the shot and second that are shown, and its problems | none |
| `scene_set` | Replace the whole scene, or the part at a JSON path ($.shots[0].camera); one undo step | path, **value** |
| `scene_preview` | Show a shot at a second, through the scene's camera or not, or play it; then take a `screenshot` | shot, second, camera, play, select |
| `scene_save` | Write the scene and copy its sounds beside it | path, overwrite |

## Checks and pictures

| Command | What it does | Arguments |
| --- | --- | --- |
| `validate` | Run the editor's checks and return the results: layout (monument duplicates / placement, beaches for spawning, roads, paths off the map, missing key monuments), double_check (floating / buried prefabs, alpha holes; fix true repairs them), ch47 (Chinook landing clearance at every oil rig), cargo (cargo ship route to every harbor), apc (Bradley route), save (save + reload round trip) | checks, fix |
| `camera_set` | Move the editor camera (what the user sees and what screenshot captures) | x, z, height, y, heading, pitch, look_at, distance, top_down |
| `screenshot` | Take a picture of the 3D view (optionally move the camera first with the camera_set arguments) | width, image_height, aspect, fov, draw_distance, format, include_ui, x, z, height, y, heading, pitch, look_at, distance, top_down |
| `render_map` | Render the top-down map picture (File ▸ Export ▸ Render Map): terrain colours with water, roads, rails, rivers, monuments with names and the grid with labels | size, layer, topology_layer, grid, monuments, prefabs, paths, format |
