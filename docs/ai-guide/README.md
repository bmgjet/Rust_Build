# Building Rust maps through Rust Build's MCP server

Rust Build is a map editor. While it runs it can offer its commands over MCP. Every command changes the map that is open in
the editor and is one undo step. This file says how to work well with it; the exact arguments are in the tools themselves
(`help` {tool}, or [tools.md](tools.md) for a list of all of them by purpose).

## 1. Connect

1. The user switches it on in **Edit > Preferences > AI Assistant** and copies the setup text. It holds the address
   (default `http://127.0.0.1:28160/mcp`) and a token.
2. Paste that text into the assistant's MCP settings. The page has it ready for the common assistants; [AI assistant](../ai-assistant.md) explains each kind.
3. The token is a password. Never write it into a script, a repository or a message; read it from an environment variable.

Scripts can speak to it directly, which is the best way to send big grids and to work with thousands of prefabs: POST JSON-RPC
(`initialize`, then `tools/call`) with the `Authorization` header. The text of a result is JSON for most tools.

## 2. First calls in every session

1. `editor_status`: which map is open, is it busy, are there unsaved changes.
2. `get_guide` {topic: "overview"}, then the topic you need: coordinates, terrain, layers, monuments, generator, paths, prefabs,
   towns, buildings, entities, checks, limits, examples.
3. `map_save` under a **new** file name before you change a map the user made. Never save over their file unasked.

## 3. Facts that cause most mistakes

- Metres, origin in the map centre. x = east, z = north, y = up, sea level = 0. Yaw is clockwise from north.
- Grids (`heightmap_set`, `terrain_sample`, `paint` masks, `layer_sample`) have row 0 in the **north**. Rows inside the .map file
  start in the south.
- Topology is a set of flags (many per spot). Splat and biome are weights that share 100 %. Alpha is holes.
- Prefab ids last only until the map is opened again. Afterwards find prefabs by path and position.
- Commands longer than about 20 s return `job_id`: call `job_wait` until it is done. While a job runs other edits are refused.
- `prefab_query` returns at most 1000: use `offset` / `next_offset`, or ask per area.
- `surface_height` takes at most 500 points per call, `prefab_place` 2000 items.
- `screenshot` with an explicit camera height is absolute: read the ground first, or the camera is under the terrain.
  For many pictures pass `fov` and `draw_distance` "editor": they are drawn off screen in well under a second once the area is loaded. Take each
  picture twice, or wait until `editor_status` counts all prefabs: a map that is still loading shows empty places.

## 4. Order of work

Later steps read what earlier ones left. Doing them out of order costs the most time.

1. Land shape, then sea and beaches (`ocean_and_beach_topology`), then rivers and lakes.
2. Textures and biomes. Use `paint` with a `mask` for natural patches; plain circles look artificial.
3. Your own towns and landmarks, as custom prefabs (section 5).
4. Forest, Field, Building, Tier and Mainland topology (section 7).
5. Monuments, rails, tunnels, roads, power lines, rocks with the generator steps (section 6).
6. Bridges, then road and rail textures and topology.
7. Checks (section 8), pictures, save.

Save before each big group. Compare heights before and after a terrain step: sample a grid, run the step, sample again, and look at
what moved under buildings and roads.

## 5. Hand-made buildings and place names

- Build a landmark once, save it with `custom_prefab_save`, place it with `custom_prefab_place`.
- Fit the ground to the building, not the other way round: flat over the footprint plus 2-4 m, then a soft slope. Give each house
  its own small pad on a hillside; one big pad makes cliffs. Sink foundations 0.2-0.5 m.
- Rust's wooden cabins (`wooden_cabin_a` to `f`) are open frames without a floor. Level the ground to 5 cm above the cabin's origin under
  the whole footprint, or add one `cabin_floor_a` scaled 2 x 1 x 3 at the same place, plus steps where the door is over 0.25 m up. Check
  with rays straight down inside every room.
- Boats: `vehicle_add` with `rowboat.prefab` or `tugboat.prefab` at y 0. The `_static` rowboats and `tugboat_a` are scenery and do not
  move with the waves. A tugboat needs about 25 x 9 m of water, 3 m deep.
- `cargo_ship_crew_building` is an empty shell: use solid blocks, or close every door. `white_cube` glows bright white: take
  `concrete_cube` unless that is wanted.
- Fx, volumes and sounds have no model, so nothing on the map can measure them: `prefab_components` {path, query, fields} reads their size.
  `assets/scenes/release/hapisislandterrain/waterfall/waterfall.prefab` falls 37 m and is 20 m wide, flowing towards its own +x from its origin at the lip.
- Players can build inside a prefab when a thin `invisible_collider` (a 1 m cube: scale = size in metres) lies on the floor. In a cargo ship that is the
  three rooms in the deck block, 18 x 18 m behind the side doors, floor at y 12; at scale 1 they are 3 m high, so stretch the ship's height by 1.2.
- The cargo ship hull has four open doorways, at local x 2.25 and 18.75 on both sides (z +-11.95, y 9): close them with `door.hinged.cargo_ship_side`
  (yaw 90 / -90, dark side out). Behind them belongs `cargo_ship_hull_interior`, placed at the hull's own origin, with its floor at y 6. The raised cargo
  decks are at local y 15, x -25..-10, 2..17 and 29..44, z -9..9: put containers there lengthwise, crosswise they stick out over the side.
- Ladder props can't be climbed by themselves: put a `ladder_trigger` (a 1 m cube: scale = size) over them.
- `entrance_bunker_*` is a low dome with a ladder shaft at local x -1.6..2, z -5..-2. Level the ground to its y for 13 m around, make holes only in the
  alpha cells the shaft touches, and cover what is left of the holes beside the dome with flat `terrain_blend_cube` pieces.
- Two cubes with a face in the same plane flicker, glass and equal materials too, and so does the same prefab placed twice. Keep every pair of visible faces at least
  0.01 m apart; 0.005 m still flickers. Where several cubes cross in one spot (a round roof from turned slabs), give each its own height.
- Before you put colliders on a model that has none, measure it: `raycast` with `only_ids` hits drawn models without colliders. The stairs in
  `cargo_ship_hull_interior` (and `_b`, which has no collider at all) rise 3 m over 3 m, from 5.4 to 8.4 m beside the centre line, at x -30.7 / 8.3 and
  (`_b`, own origin) -20.7 / 12.3. A ramp must follow the step edges down to the floor. Close the doorways in the end walls with `ship_door_static`.
- Terrain holes on a big map are coarse (8 km: 3.9 m per cell) and are read bilinearly with a limit of 0.5, so a manhole or bunker hatch near a cell
  edge can be covered by ground after placing a monument. Check every ladder shaft (`prefab_components` query `TriggerLadder`, from_root) whose foot is
  under the ground: the bilinear alpha over the whole opening should be below 0.4, and the cells beside it should have a floor under them.
- Leave door openings of at least 1.2 x 2.2 m and floors with 2.7 m of room if people should walk in. Test with `raycast`.
- Place names on the in-game map: place `assets/bundled/prefabs/modding/volumes_and_triggers/monument_marker.prefab` with
  `map_category` = the name.
- Signs: `text_place`. The letters are white and one-sided, so give them a dark board, face them to the reader, and use
  `both_sides` for signs that stand free. The small letters can look
  ragged in screenshots; judge size and direction there, not sharpness.
- Paint **Building** topology under them and erase Forest and Field there, so grass and trees do not spawn inside.

### Towns and cities

The [example in the how-to](../ai-assistant.md#ai-example) ([its prompt](new-zealand-prompt.md)), an 8 km New Zealand with some sixty towns and places, was made this way.

- Collect first: which landmarks make people recognise the place, where they stand to each other, where the water is. Shrink the distances, keep the directions, and leave out the rest.
- One region per round: ground, landmarks, houses, streets, signs, pictures, save under a new name. Then the next one.
- A town reads as a town through its edges: a dense centre of a few towers or shop fronts, then houses that thin out along the roads, on the slopes each with its own pad.
  Vary height, material and roof from a short list per town, so that towns differ from each other.
- Real buildings are hollow. Make a room from four walls, floor and ceiling, never from one block with furniture in it. Afterwards test it: on a grid at 0.5, 1 and 1.5 m
  height, walk from outside to every piece of furniture. Do this again after any step that joins or removes cubes: "gaps nobody can see" can be rooms.
- Furniture has a front. Find it once per model with rays from above: the tall edge of a bench, chair or sofa is the backrest. On `chair_a`, `decorative_bench_b` and `bulky_apartment_sofa` it lies
  at local -z, so with yaw 0 the back goes to a wall in the south. Chairs face their desk, rows face the front of the hall.
- A sign needs free air in front of its letters: shoot rays 6 m outward at three angles. Signs beside a round or turned building easily end up inside it.
- Doors, ladders and other entities are drawn at scale 1 in the game, whatever scale the map says. Build the opening to fit the door.
- Before a town is done, stand in its streets at eye height and look in all directions, then go through each door.

### Keep the prefab count down

Every prefab costs load time and memory. Count them with `editor_status`, and the most used ones with `prefab_query`.

- Look for a Rust prefab before you build a thing from cubes: `prefab_search`. One tugboat, F-15, wind turbine, truck, trailer,
  dump truck, cargo ship part, crane or wooden cabin replaces 10-90 cubes and looks better. It does not have to match exactly.
- Place the candidates in a row over the sea, take pictures with labels, read their size with `with_bounds`, choose, then delete the row.
- Join cubes of one material that touch into one longer cube. Drop cubes nobody can see. Glass is see-through: what is behind it counts as seen.
- Small generated rocks lie in clusters. Keep one rock per 10-12 m, scale it up to at most 1.8 times, delete the others. Leave the
  ones near roads, rails and buildings.
- Boats need water under the whole hull: compare the ground with the draught at several points, not only in the middle.

### Rocks and cliffs are open at the back

`rock_formation_*` and `cliff_*` meshes have no back and no bottom. Where one sticks out, players see into it. `raycast`
marks such hits with `back`: true: shoot at the rock from eye height all around it. Skip places where rays on all sides hit backs, because the
viewer is inside a rock there. Then test its neighbours again.

On a slope a rock that lies flat hangs over on its lower side, and people look up into it from below. The edge of the opening decides: every point of it has to be in the
ground, or behind something solid. Lean the rock with the slope (up to about 50 degrees) and lower it until that is so; if less than a tenth still shows, delete it.
Ground lowered later, for a rail, a road or a river, opens rocks that were closed: check again after every change of the ground.

### Water

- A river is drawn at the height of its nodes, as wide as its width says. It is not laid on the ground: it needs a bed under it and banks up to its edge, or it hangs in the air.
- Swimming and drinking read the water map. Where that has no level over the river bed, the river is only a picture.
- A waterfall goes in front of the cliff, not on its top: shoot rays down from where the water leaves the lip, they should meet nothing before the pool.
- Vines hang between two vine trees 9 to 45 m apart whose launch points face each other with nothing between them.

## 6. Monuments, rails and roads like a procedural map

Use Rust's own generator on the open map: `procgen_steps` lists the steps, `procgen_run_steps` runs some. Read
`get_guide` {topic: "generator"} first; [generator.md](generator.md) has the step table and settings that worked.

- Run one group at a time, look at `render_map`, and `undo` + another `seed` when something sits badly.
- Hand-placed prefabs are kept clear by themselves. Use `keep_out` for areas or islands a group must stay out of.
- `mon.nodouble` avoids repeats, `mon.every` asks for each monument once. Read the job's result: what did not fit is listed there.
  Place those with `monument_place` and connect them with a road.
- **Always pass `paths` to the road and rail Terrain and Texture steps** when older roads exist. Without it the ground is reshaped
  along every road, also in the middle of finished towns.
- Rails: curves of 25 m radius at the very least, 150 m where there is room; grades under 9 %. Look at the angle between
  neighbouring nodes; the ring rail can come out with a sharp corner.
- Every track end that joins another must have the same height as the track it joins, not only the same place. Compare the node heights
  after each terrain step: 2 m apart looks fine from above and no train can switch there.
- Longer lines of your own: find the way with a search over the height grid (cost for slope, cuts, roads, water, buildings), limit
  the height profile to 8 %, fix it at junctions and bridge decks, shape the bed from the profile, then ramp the crossing roads.
- Then shoot rays along the track at 1.2 and 3.4 m height: what they hit is in the way of trains.
- The Train Yard needs its track on the rail network, or no wagon reaches the unloader. `prefab_sockets` {id} lists its rail ends; the
  through track past the unloading tower has two (`rail end 1` and `rail end 6` on `trainyard_1`). Join both to the main line, start the
  curves along the socket's `forward`, then `rail_snap` start and end: it says "rail connection (0.01 m)". The rail step can leave them out.
- `rail_snap` joins the nearest track end. At a tunnel exit start close to the outer end or it takes the inner one.
- A tunnel exit to the surface needs ground at the height of its portal. Check that before you keep it; move it to another tunnel
  cell when the portal ends on a cliff.
- A road crossing a rail must meet it at the same height: ramp the road 30-40 m on both sides, never the rail.
- Rivers get shallow where roads and rails were fitted over them. Run `bridges_build`, then check the bed depth again.

## 7. Topology for spawns

| Topology | What it does | Where |
| --- | --- | --- |
| Beach | players spawn here | flat coast |
| Forest, Forestside | trees, bushes | large areas with soft irregular edges; never on roads, rails or buildings |
| Field | grassland spawns | open land |
| Building | keeps grass and trees away | under everything you built |
| Monument | keeps nature and player bases out | set by the monument's own terrain stamp |
| Road + Roadside | junk piles, barrels, road loot | set by the road topology step |
| Rail + Railside | rail loot | set by the rail topology step |
| Tier0, Tier1, Tier2 | loot and ore quality | every bit of land needs one |
| Mainland | general spawns | all main land |
| Cliff, Cliffside, Clutter, Decor | rocks and decoration | cliff and clutter topology steps |

Measure shares of the land after the last step. Roadside is around 5-12 %, Railside a few percent. A much larger share means a side
strip has spread. Versions before 1.0.1 widened it on every rerun of the topology step.

## 8. Checks before you call it done

1. `validate` {checks: ["layout", "double_check", "ch47", "save"]}; use `fix: true` for floating and buried prefabs, then run it again.
   Not while a monument is listed with many metres: that number comes from its anchor points, up to 380 m away from its centre. The land there has the
   wrong height, not the monument, and fixing may move the monument. Shape the land instead. `prefab_components` {query: "TerrainAnchor", max_nodes: 500} lists the points.
   After any change of the ground, compare old and new heights under everything that stands there and move it along.
2. Walk every road and rail with `surface_height` (every 5 m): a prefab hit more than 0.35 m above the ground is in the way.
   Bridge decks, tunnels and wires overhead are fine.
3. Every monument has a road or trail (oil rigs, labs, caves and lighthouses do not need one).
4. River beds stay below the water; roads and rails do not jump at crossings.
5. `prefab_query` "autospawn/monument": count each type per island against what the user asked for.
6. `render_map` of the whole map, and `screenshot` of each town and big monument from two sides.
7. Look at every landmark from close by; numbers miss things. Typical finds: wheels or legs in the air on one side, a house sunk into a slope, cubes that
   touch nothing, steps with air below. Measure the gap under all four corners of a prop with `raycast`, not only under its lowest point. Things on
   wheels are turned onto the slope, buildings get a solid base; thin poles under a floating thing look wrong.
8. Prove a check before you trust it: run it on a map where you know the fault is there. A check that has never found anything says nothing.
9. When the user reports one fault, look for every other place with the same cause, and add that cause to the checks at the end.
10. Say what you did not test. These checks do not replace loading the map on a Rust server.

## 9. Another size of the same map

- Read the size and the grids from `map_info`; never type them in. Between 2050 and 8191 m every map has 2049 x 2049 heights and 2048 x 2048 layer cells, so a cell is
  size / 2048 metres: a smaller map has finer ground, and holes copied from a bigger one need cutting again.
- Buildings and monuments keep their size. Shrink the land and the distances, then leave things out: a map half as wide has a quarter of the room.
  Decide the order first: big monuments, landmarks people know, important towns, then houses.
- Move a building together with the ground under it, its holes, textures and topology, and blend 10-60 m around it. Moving it alone means fitting everything again.
- When land is short: narrow the sea, push open coasts outward by 15-50 m, scale less important islands down more.
- Multiply heights by about the square root of the land's scale. With the full scale mountains turn into hills, without any the slopes get too steep for roads.
- Lay roads, rails, tunnels, rivers, power lines, rocks and forests anew. Scaled copies of the old ones miss the buildings.

## 10. Manners

- Look at a thing before you delete or overwrite it, and ask when it is the user's work.
- Tell the user the file name you saved to.
- When a tool is missing, say which one and why. The editor is open source, and new tools are in `scripts/McpTools*.cs`.
