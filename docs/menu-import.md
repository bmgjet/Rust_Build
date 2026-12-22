<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [File ▸ Server Save](menu-serversave.md) · [How-to contents](README.md) · [File ▸ Export](menu-export.md) →

# File ▸ Import

Bring height maps, terrain layers, layer data files, custom prefabs and Oxide CopyPaste bases into the open map. Every import is one undo step.

- [Import Heightmap (PNG / JPG)](#imp-heightmap)
- [Terrain Layers (PNG) and Terrain Data (.redata)](#imp-layers)
- [World Creator (XML)](#imp-worldcreator)
- [Custom Prefab (.prefab)](#imp-customprefab)
- [CopyPaste Building (.json)](#imp-copypaste)

<a name="imp-heightmap"></a>

## Import Heightmap (PNG / JPG)

<b>File</b> ▸ <b>Import</b> ▸ <b>Heightmap (PNG / JPG)…</b>

Turn a height map into terrain (PNG 8 / 16-bit, RAW / R16, TIFF, terrain data, or a topographic colour map as PNG / JPG / BMP), as an island, raw or exactly as the file is, with a live 2-D and 3-D preview. To start a whole new map from a height map, use <a href="getting-started.md#start-heightmap">Load Height Map</a> on the start screen.

1. Open the map you want to change (the result uses its resolution).
2. Choose <b>File ▸ Import ▸ Heightmap (PNG / JPG)…</b> and pick the image (a grey JPG works like a PNG; its compression noise is smoothed out).
3. Pick a <b>Mode</b>: <i>Island</i> builds coast, sea bed and beaches; <i>Raw</i> maps grey 0–255 straight to height; <i>As is (no processing)</i> turns every processing step off (no levels, invert, smoothing, coast or sea floor shaping): the file's values go straight into the map.
4. Adjust the settings while watching the preview and the stats line (land %, lowest and highest point).
5. Under <b>Clear the old map</b>, tick what should go with the old terrain (nothing is ticked at first; your choice is remembered).
6. Click <b>Import</b> (one undo step together with the clearing and the optional auto-texture) or <b>Cancel</b> to put the terrain back. With <b>Then set up the terrain</b> ticked, <a href="getting-started.md#start-heightmap">Set Up the Terrain</a> opens next to paint topology, biomes and textures from the new heights.
7. The window doesn't block the view: hold the right mouse button over the terrain and fly around to inspect the preview while it is open.

| Control | What it does |
| --- | --- |
| Min / Max height | height of black and white pixels |
| Normalize levels | stretch the image's darkest–brightest range to min–max |
| Invert / Flip vertically | image top = north by default |
| Water level, Ocean cuts | where the sea starts, and how many rings of sea floor are cut away from the shore |
| Offshore depth, Sea bed | depth just off the coast and far out |
| Soften coastline, Coast threshold, Coast blur radius | smooth beaches instead of steps |
| Edge fade | fade the map edge into the sea bed |
| Smooth passes | overall smoothing |
| As is (no processing) | lowest value = −500 m, highest = +500 m (the game's range), float TIFFs in metres; pixel-exact when the file is 2049 × 2049 px, the line under the preview says so |
| Topographic colours | only for colour pictures: the <b>Colour scale</b> (presets, or edit it: click a colour to change it, ▲ ▼ to reorder, ✕ to remove, <b>+ Add colour</b>; top = highest), <b>Scale</b> (contrast: the top colour's share of the height range), <b>Stretch to the full range</b>, <b>Smooth the coastline</b> with its threshold and radius |
| Preview on the 3-D terrain | live preview in the view |
| Then set up the terrain | open Set Up the Terrain after the import |
| Auto-texture after import | repaint the ground from height and slope |
| Clear splat (ground textures) | ground becomes Grass everywhere, as on a new map |
| Clear biome | biome becomes Temperate everywhere |
| Clear alpha | fills every terrain hole |
| Clear topology | removes all topology; Ocean and Offshore are marked again from the new heights, so the sea follows the new coast |
| Delete prefabs | deletes every prefab, NPC spawner and vehicle |
| Delete paths | deletes every road, river, rail and power line, and the ocean and APC paths |
| Defaults / Cancel / Import |  |

> **Tip:** <b>16-bit PNGs</b> (65,536 grey levels) keep their full detail, so smooth slopes stay smooth. 8-bit images have only 256 levels; Rust Build smooths the steps between them, so ramps come out as ramps instead of terraces. Use 16-bit when you can.

> **Tip:** Images smaller or larger than the map are resized smoothly: no crosshatch pattern of creases on the terrain, and auto-texture reads the full-detail heights, so no grid of stripes in the ground textures either.

> **Tip:** Topographic colour maps: every pixel is placed on the colour scale by its nearest colour (compared the way the eye sees colour), so the steps between colours become smooth slopes with full 16-bit detail, not 256 levels. The default scale runs pink peaks, red, orange, yellow, greens, cyan, blue sea; pick another preset or build your own for other maps. JPG noise is fine.

> **Tip:** A PNG exported by <i>Export ▸ Heightmap</i> is detected and re-imported byte-exact in Raw mode.

> **Tip:** Starting over on a new shape? Tick every <b>Clear</b> option to get a clean map with the new terrain; one Ctrl+Z brings the old terrain, textures, prefabs and paths back.

<img src="../help/img/heightmap_import.webp" alt="Import Heightmap: island mode with the preview, the imported map behind it and the Clear the old map options">

<sub>Import Heightmap: island mode with the preview, the imported map behind it and the Clear the old map options</sub>

<a name="imp-layers"></a>

## Terrain Layers (PNG) and Terrain Data (.redata)

<b>File</b> ▸ <b>Import</b> ▸ <b>Terrain Layers (PNG) · Terrain Data (.redata)…</b>

Edit splat, biome and alpha in an image editor, or move whole layers between maps as .redata files.

1. <b>Export ▸ Terrain Layers (PNG)</b> writes <code>splat&#95;0..7.png</code>, <code>biome&#95;&#42;.png</code>, <code>alpha&#95;0.png</code> and a manifest to <code>terrain&#95;export&#92;&lt;map&gt;&#92;</code> next to the exe (the status line shows the folder).
2. Edit the greyscale PNGs (keep their size).
3. <b>Import ▸ Terrain Layers (PNG)</b> reads that folder back (one undo step).
4. For .redata, open <b>Terrain Data (.redata)…</b>, choose the layer (Height, Splat, Biome, Topology or Alpha) and click <b>Export</b> (written next to the map) or <b>Import</b> (pick a file; the layer and map size must match).
5. With the <b>Height</b> layer chosen, the window shows the same <b>Clear the old map</b> options as Import Heightmap (another map's terrain without its textures, prefabs or paths); they are applied in the same undo step.

> **Tip:** Topology is not part of the PNG set; use .redata for it.

<a name="imp-worldcreator"></a>

## World Creator (XML)

<b>File</b> ▸ <b>Import</b> ▸ <b>World Creator (XML)…</b>

Build a map from a World Creator export (map.xml + heightmap.raw, optional splatmap TGAs).

1. Export from World Creator with a raw height map (8 or 16-bit, square) and, if you want, splatmap&#95;00/01.tga.
2. Choose <b>World Creator (XML)…</b> and pick <code>map.xml</code>.
3. The open map is replaced by the imported one (size clamped to 1000–6000 m); save it with Save Map As.

<a name="imp-customprefab"></a>

## Custom Prefab (.prefab)

<b>File</b> ▸ <b>Import</b> ▸ <b>Custom Prefab (.prefab)…</b>

Place a custom prefab group (prefabs, building blocks, IO and paths).

1. Pick the <code>.prefab</code> file. It is copied into your custom prefab folder (with its terrain image files, if it has them) and armed with a ghost preview that shows every member, its paths (road tan, river blue, rail grey, power yellow) and, for captured regions, the outline of the captured area.
2. The <a href="tools-prefabs-sub.md#tp-capture">Place Custom Prefab</a> window chooses what to apply and how to blend the terrain. Left-click to place it, <kbd>R</kbd> / <kbd>Shift</kbd>+<kbd>R</kbd> rotates by 15° (the terrain patch turns with it).
3. <kbd>Esc</kbd> or <kbd>Insert</kbd> disarms. A placed custom prefab acts as one group; use <a href="tools-prefabs-sub.md#tools-break">Break</a> to split it.

<a name="imp-copypaste"></a>

## CopyPaste Building (.json)

<b>File</b> ▸ <b>Import</b> ▸ <b>CopyPaste Building (.json)…</b>

Paste a base saved with the Oxide CopyPaste plugin (<code>oxide/data/copypaste/&#42;.json</code>).

1. Open the menu item and pick the .json file (or <b>Browse…</b> later).
2. Check the info line: entities, building blocks, IO, protocol version.
3. Choose <b>Placement</b> and <b>Rotation</b> and the options.
4. Click <b>Import</b>; with <i>At cursor</i>, click the terrain.
5. The base arrives selected and grouped, as one undo step.

| Control | What it does |
| --- | --- |
| Placement | at cursor (click terrain), at screen centre, below camera, or original coordinates (pasteback) |
| Rotation ° | <b>Original</b> = the file's rotation, <b>Camera yaw</b> = face the view |
| Height adj m / Auto height | lift the base, or put it 1 m above the highest ground under its foundations |
| Block coll. m | refuse the paste if another prefab is this close (0 = off) |
| Check placed | skip entities that already stand at the same spot |
| Deployables / Children / Group | include deployables, locks and attachments; group the result |

> **Tip:** Building grades, skins and IO wiring (timers, branches, counters, RF frequencies) are restored. Item contents, wallpaper and codes are not.

> **Tip:** Big bases import behind a progress window (the camera keeps flying); <b>Cancel</b> or <kbd>Esc</kbd> removes everything placed so far.

<img src="../help/img/copypaste_import.webp" alt="Import CopyPaste (Oxide): a large base pasted at the screen centre on a flat desert">

<sub>Import CopyPaste (Oxide): a large base pasted at the screen centre on a flat desert</sub>

---

← [File ▸ Server Save](menu-serversave.md) · [How-to contents](README.md) · [File ▸ Export](menu-export.md) →
