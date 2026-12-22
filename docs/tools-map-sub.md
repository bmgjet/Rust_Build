<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Path Tools, Train Tunnels](tools-paths-sub.md) · [How-to contents](README.md) · [Tools ▸ Generation](tools-gen-sub.md) →

# Tools ▸ Map

Size, crop, rotation, merging and statistics.

- [Resize Map](#tm-resize)
- [Crop Map](#tm-crop)
- [Map Size (fix the size value)](#tm-size)
- [Rotate Map 90°](#tm-rotate)
- [Raise / Lower Whole Map](#tm-shift)
- [Merge Map](#tm-merge)
- [Map Statistics and Go To Coordinate](#tm-stats)
- [Tropical map](#tm-tropical)
- [Spawn populations](#tm-spawnpop)
- [Map Data](#tm-data)

<a name="tm-resize"></a>

## Resize Map

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Resize Map…</b>

Change the map size by scaling, extending or cutting the edges (1000–6000 m).

1. Type the <b>New Map Size</b> and choose the <b>Resize Mode</b>: Scale, Extend Edges or Cut Edges.
2. Choose the height and alpha resolution, smoothing and interpolation.
3. Click <b>RESIZE</b>. Problems (same size, invalid size, extending to a smaller size) are shown in the status line.

<a name="tm-crop"></a>

## Crop Map

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Crop Map…</b>

Cut a smaller square map out of the open map and re-centre it on 0, 0 while keeping every terrain layer and everything inside the rectangle.

1. Open <b>Tools ▸ Map ▸ Crop Map…</b>.
2. Set the <b>Crop centre X</b> and <b>Z</b> (game coordinates; 0, 0 is the current map centre), the <b>New map size</b> (1000–6000 m), and if needed the <b>Height res</b> and <b>Alpha res</b>. <b>Use view centre</b> puts the rectangle under the camera, <b>Map centre</b> resets it, and <b>Half size</b> halves the current map and picks matching resolutions.
3. The line under the fields shows the current map and the exact X / Z rectangle. The rectangle must stay inside the current map and the new size must be smaller than it.
4. Click <b>CROP MAP</b>. Terrain, water, ground textures, biomes, holes, topology and custom topology, prefabs, paths, NPC / vehicle / IO records and AI zones inside the rectangle are kept and moved to the new centre; anything outside is removed. The whole crop is one undo step.
5. Press <kbd>F5</kbd> or use <b>File ▸ Save Map As…</b> to save the cropped map.

| Control | What it does |
| --- | --- |
| Crop centre X / Z | game-space position of the new centre; 0, 0 is the old centre |
| New map size | width and depth of the new square map, 1000–6000 m |
| Height res / Alpha res | resolution of the cropped height map and the splat, biome, alpha and topology layers; Half size picks the matching preset |
| Use view centre / Map centre / Half size | quick ways to place and size the crop rectangle |

> **Tip:** The crop rectangle must stay inside the current map; the status line turns orange when it does not.

> **Tip:** Everything is re-centred on 0, 0, so the map grid moves with it; prefabs and paths outside the rectangle are removed.

> **Tip:** Save with a new name if you want to keep the original larger map.

<a name="tm-size"></a>

## Map Size (fix the size value)

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Map Size (fix size value)…</b>

Change only the map's size number without resampling anything (fixes maps saved with a wrong size).

1. Type the new size or click a preset, then <b>Apply</b> (<kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes).

> **Tip:** Sizes go from 256 to 65,536 m, or to 100,000 m when the editor was started with <code>--no-map-limit</code>.

<a name="tm-rotate"></a>

## Rotate Map 90°

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Rotate Map CW (90°) · Rotate Map CCW (90°)</b>

Turn the whole map with everything on it: every layer, prefab, path and route, NPCs, vehicles, IO, signs, AI zones, dig areas, markers and camera paths.

1. Rotating builds the map again and clears the undo history. Your unsaved changes stay; to go back, rotate the other way.
2. Choose CW or CCW.

<a name="tm-shift"></a>

## Raise / Lower Whole Map

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Raise / Lower Whole Map…</b>

Move the whole map up or down while the sea stays where it is. The sea surface is always at 0 m, so this is how you get more (or less) land above the water: the terrain and everything on it move by the same metres and keep their places on the ground.

1. Open <b>Tools ▸ Map ▸ Raise / Lower Whole Map…</b>. The window shows the lowest and highest terrain and how many objects move with it.
2. Type the <b>Shift</b> in metres, or click <b>1 m</b>, <b>10 m</b> or <b>100 m</b>.
3. Click <b>Raise map</b> or <b>Lower map</b>. It is one undo step (<kbd>Ctrl</kbd>+<kbd>Z</kbd>).
4. Save the map.

> **Tip:** Moved together: the height map, every prefab and imported 3D model, boats, building blocks, the nodes of roads, rivers, rails and other paths, APC and CH47 routes, NPC spawners, vehicle spawns, IO entities, AI zones and the entities a map made in another editor keeps in its entity data. Ocean paths (the cargo ship route) stay at sea level.

> **Tip:** The terrain can't go above or below Rust's height limits: land pushed past them is flattened there.

<a name="tm-merge"></a>

## Merge Map

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Merge Map…</b>

Copy an area of another map (or of this one) into the open map.

1. Pick the <b>Source map…</b>.
2. Set the source centre, the destination centre and the size in metres. X and Z are game coordinates (map centre 0, 0), as in the position read-out.
3. Tick what to copy: height, splat, biome, topology, alpha, prefabs, paths.
4. Click <b>MERGE</b>.

<a name="tm-stats"></a>

## Map Statistics and Go To Coordinate

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Map Statistics… / Go To Coordinate…</b>

A text report of the map (sizes, counts per type) and a quick jump to X / Z coordinates.

1. <b>Map Statistics…</b> then <b>Refresh</b>.
2. <b>Go To Coordinate…</b>: type X and Z and click <b>Go</b>. X / Z are game coordinates (map centre 0, 0), the same numbers as the Inspector and the position at the bottom of the view. Tick <b>Height</b> to fly at that height above sea level, otherwise the camera goes 120 m above the ground.
3. Clicking the camera position at the top right opens the same window filled in with where the camera is.

<a name="tm-tropical"></a>

## Tropical map

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Tropical Map</b>

Gives the whole map the look of the game's tropical islands: white sand on beaches and snowy ground, clear light-blue water over the shallows, a bluer sea and brighter light. The map is marked as tropical, and on your server the game shows it the same way to every player.

1. Choose <b>Tools ▸ Map ▸ Tropical Map</b>. The view changes at once; choose it again to turn it off. It is one undo step, and in co-op everyone sees the change.
2. Save the map. The setting is saved in the map, in the same place the other map editor keeps it, so the map opens tropical in both editors.
3. On your server, the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a> turns the game's tropical look on (the server setting <code>deepsea.terrain&#95;everywhere</code>) when the map is tropical, and turns it off again when the plugin is removed. The Server Plugin window ticks <b>Tropical map</b> for you. A server that runs the other editor's server extension may already turn it on by itself; the plugin then leaves it as it is.

> **Tip:** Only the look changes: the terrain, splat and prefabs are not touched, so you can switch back at any time.

> **Tip:** Trees, rocks and buildings keep their normal look. In game the tropical look also changes the small plants on the ground.

<img src="../help/img/tropical_map.webp" alt="The same coast with Tropical Map off (left) and on (right)">

<sub>The same coast with Tropical Map off (left) and on (right)</sub>

<a name="tm-spawnpop"></a>

## Spawn populations and full-grown trees

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Spawn Populations and Trees…</b>

The game keeps your map filled with trees, bushes, ores, hemp, mushrooms, logs, barrels and more. Here you choose, for this map, that saplings, dead trees and small trees come up full-grown, which spawn folders the game uses, and how many of each kind it keeps on the map. The <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> does it on your server.

1. Open <b>Tools ▸ Map ▸ Spawn Populations and Trees…</b>.
2. <b>Amount</b>: how many the game keeps on the map compared with normal, for <b>Trees and bushes</b>, <b>Ores</b>, <b>Hemp, mushrooms, berries…</b> and <b>Logs, driftwood, barrels…</b> (1 = normal, 2 = twice as many, 0 = none).
3. Tick <b>Full-grown trees</b>: the list shows, for every biome (arctic, tundra, temperate, arid, jungle, tropical), which sapling, dead or small tree becomes which full-grown tree. Untick a row to keep that tree as it is, or pick another full-grown tree on the right. <b>Biome</b> shows one biome only; <b>All On</b>, <b>All Off</b> and <b>Defaults</b> change the rows shown.
4. <b>Resource folder swaps</b>: <b>Add Swap</b> and pick two folders: the game spawns from the second one wherever it would spawn from the first (for example arctic saplings become arctic forest). <b>Add the Example Swaps</b> adds two such swaps for snowy areas.
5. Save the map and put the <a href="tools-entities-sub.md#te-plugin">server plugin</a> on your server (the Server Plugin window ticks <b>Spawn populations and trees</b> for you). Every change here is one undo step.

> **Tip:** The list only offers trees your Rust version has; anything a game update removed is left out.

> **Tip:** Trees placed in the map from a swapped tree become full-grown too.

> **Tip:** Beach birches are off by default: full-grown trees there turn a beach into a forest.

> **Tip:** On a running server, trees already standing change when they grow back; a restart changes them all.

> **Note:** These settings are part of the Rust Build data in the map: the game ignores them without the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a>, and saving the map in another map editor removes them.

<img src="../help/img/spawn_populations.webp" alt="Full-grown trees on, with more trees and ores than normal">

<sub>Full-grown trees on, with more trees and ores than normal</sub>

<a name="tm-data"></a>

## Map Data: look inside the map file

<b>Tools</b> ▸ <b>Map</b> ▸ <b>Map Data (stored data, images, profiles)…</b>

See every piece of data stored in the open map, with its size: the game's terrain layers, prefabs and paths, other map editors' data (building blocks, IO entities and wires, vending and loot profiles, NPC and vehicle spawns, ocean, APC and anchor paths, custom topology, custom monuments) and Rust Build's own data (sign images, skins, entity scale, camera paths).

1. Open the window. The list on the left groups the data: <b>Rust map</b>, <b>Other map editors' data</b>, <b>Rust Build data</b> and anything unknown, each with its size. <b>Overview</b> lists everything.
2. Click an entry to see it as a table: vending shops and what they sell, loot profiles and their items, building blocks by type and grade, IO entities with their wires and settings, paths with type, node count and length, skin IDs, entity scales, sign images with thumbnails. Unknown data is shown as text or bytes.
3. Click a row to go there: building blocks, IO entities, signs, vending machines and containers are selected and the camera flies to them; a vending or loot profile selects every machine or container that uses it; a path row selects the path.
4. Type in <b>Filter…</b> to show only matching rows (an item name, a skin ID, a prefab name…).
5. <b>Copy as Text</b> copies the rows that match the filter. <b>Export…</b> saves the data to a file (Rust Build data can be saved unpacked as XML), or the table as a text file.
6. Sign images: click one to preview it (GIFs play) and <b>Save Image…</b> to keep a copy as PNG (animations as numbered frames).
7. Sign images and skins can be removed here: select a row and click <b>Remove Image</b> / <b>Remove Skin</b>, or <b>Remove All…</b> (asks first). They leave the file when you save; <kbd>Ctrl</kbd>+<kbd>Z</kbd> brings them back.
8. <b>Import…</b> adds your own data: type the <b>Field name</b> (the name a plugin reads), then <b>Choose File…</b> or paste the data (tick <b>The pasted text is base64</b> to store the bytes it stands for, e.g. a data field copied from a map's JSON). The window shows the size and the base64 of the data field. <b>Store the name like other map editors</b> (on by default) encrypts the name with the prefab count like other map editors do, so it is listed under <b>Other map editors' data</b> and plugins that read map editor data find it; off, the name is stored as typed. Click <b>Import</b>: an entry with the same name is replaced, it is saved with the map, and <kbd>Ctrl</kbd>+<kbd>Z</kbd> takes it out.

> **Tip:** The window shows the map as it was opened or last saved. Changes you make afterwards show up once you save (the <b>Editor</b> column of sign images, skins and scale already compares with the open map).

> **Tip:** Very big data shows the first rows only: use the filter to find the rest. Copy and Export always include everything.

> **Tip:** Other map editors keep their own data but drop Rust Build's when they save the map: check here after editing a map elsewhere.

> **Tip:** The map password is never shown here: see <a href="menu-file.md#file-password">Map Password</a>.

> **Tip:** Names the editor writes itself (the terrain layers, IO, loot, vending, NPC and vehicle data, building blocks, Rust Build data) can't be imported: those are rebuilt from the editor's own windows when you save.

<img src="../help/img/map_data_import.webp" alt="Import…: a field name and pasted XML, with the size and the base64 of the data field">

<sub><b>Import…</b>: a field name and pasted XML, with the size and the base64 of the data field</sub>

---

← [Path Tools, Train Tunnels](tools-paths-sub.md) · [How-to contents](README.md) · [Tools ▸ Generation](tools-gen-sub.md) →
