<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Full Feature List](features.md) · [How-to contents](README.md) · [What's new](whats-new.md) →

# Getting started

Rust Build is one Windows program (there are Windows on ARM, Linux, Linux ARM64 and Android builds too). It needs a Rust install on the same PC: everything you see in the editor is read from Rust's own files, so it always matches the game version you have.

<i>How Rust Build works: it reads your Rust install, builds the world in the editor and writes .map files</i>

- [Download](#download)
- [First run](#first-run)
- [Load Height Map](#start-heightmap)
- [Open .dem / .sav](#start-open)
- [Monument Breaker](#start-monument)
- [Custom Prefab Editor](#start-cpe)
- [CopyPaste Editor](#start-copypaste)
- [Skin Editor (items)](#start-skins)
- [RustBuildData folder](#data-folder)
- [Report a bug](#report-bug)
- [Graphics &amp; first start](#graphics-first)

<a name="download"></a>

## Download and install

One zip with one exe. No installer, nothing written outside the folder you put it in. It is the whole editor: every tool and window in this how-to.

#### Windows 64-bit

File: <code>RustBuildEditor-1.0.0-beta-win64.zip</code>

#### Windows on ARM (64-bit)

File: <code>RustBuildEditor-1.0.0-beta-winarm64.zip</code>

For Windows laptops with an ARM processor (Snapdragon X and similar). Runs natively, so it is faster than the 64-bit version under emulation. Procedural generation needs a 64-bit Intel/AMD PC.

#### Linux x86&#95;64

File: <code>RustBuild-linux-x86&#95;64.tar.gz</code>

#### Linux ARM64

File: <code>RustBuild-linux-arm64.tar.gz</code>

For 64-bit ARM Linux: Raspberry Pi 5-class boards (8 GB RAM recommended), ARM laptops and ARM servers/desktops with a Vulkan or OpenGL driver. Procedural generation needs a 64-bit Intel/AMD PC.

#### Android arm64

File: <code>RustBuild-arm64.apk</code>

1. Open the <a href="https://github.com/bmgjet/Rust_Build/releases">releases page</a> and download <code>RustBuildEditor-1.0.0-beta-win64.zip</code> (under <b>Assets</b>).
2. Make a folder you can write to, for example <code>Documents&#92;RustBuild</code>, and extract the zip there. <b>Avoid Program Files</b>: the editor keeps its settings next to the exe.
3. Make sure Rust is installed through Steam (the client is enough; no server needed). A Ferrite client (Rust's new engine, with <code>data&#92;content&#92;</code> instead of <code>Bundles&#92;</code>) works too, as a prototype.
4. Double-click <code>RustBuildEditor.exe</code>.

> **Tip:** The release notes list the SHA-256 of every file, so you can check the download: <code>certutil -hashfile RustBuildEditor-1.0.0-beta-win64.zip SHA256</code> in a command prompt.

> **Note:** Windows SmartScreen may warn about an unknown publisher the first time (the exe is not code-signed). Click <i>More info</i> then <i>Run anyway</i>.

<a name="first-run"></a>

## First run: splash, Rust folder, start screen

What happens the first time you start Rust Build, and how to point it at your Rust install.

<i>First run: splash, find the Rust folder, load the bundles, start screen</i>

1. The animated splash plays for about 3 seconds (any key or click skips it). Its picture stays up as the loading screen, with the progress panel along the bottom.
2. Rust Build looks for the Rust client: first the folder you picked last time, then your Steam libraries (<code>steamapps&#92;common&#92;Rust</code> in every Steam library folder).
3. Shortcut: put <code>RustBuildEditor.exe</code> straight into your Rust folder (next to <code>Bundles&#92;</code>) and it uses that Rust install without asking. Its settings folder <code>RustBuildData</code> is then created there too.
4. If it can't find one, a folder picker opens: choose the folder that <b>contains <code>Bundles&#92;</code></b> (or <code>data&#92;content&#92;</code> on a Ferrite client; normally <code>Program Files (x86)&#92;Steam&#92;steamapps&#92;common&#92;Rust</code>) and click <b>Use this folder</b>.
5. The progress panel shows the steps (asset bundles, game objects, string pool, interface). The first start takes longest.
6. On the very first start Rust Build tests your PC for a few seconds and picks graphics settings for it (see <a href="getting-started.md#graphics-first">Graphics on the first start</a>).
7. The <b>Start screen</b> appears with a big button for every way to start: a procedural map, a <code>.map</code>, a height map, a demo, a server save, PNG to Prefab, Monument Breaker, the Custom Prefab Editor, the CopyPaste Editor, the Skin Editor, the Bundle Explorer, co-op, the relay server, Settings and Upload Map; next to them a new empty map and your recent maps below it (click once to select, again to open). <b>Set Client Folder…</b> and <b>Quit</b> are at the bottom.

| Control | What it does |
| --- | --- |
| New Procedural Map | Rust's own generator, see <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a> |
| Open Map | open a <code>.map</code> file |
| Load Height Map | a picture or height file becomes a playable map, see <a href="getting-started.md#start-heightmap">Load Height Map</a> |
| Open Demo (.dem) / Open Server Save (.sav) | opens the file and finds or makes its map for you, see <a href="getting-started.md#start-open">Demos, saves and PNGs from the start screen</a> |
| PNG to Prefab | a blank 1000 m map with the <a href="tools-prefabs-sub.md#tp-png">Create Prefabs from PNG</a> window |
| Monument Breaker | a game monument broken into its parts on a new map, see <a href="getting-started.md#start-monument">Monument Breaker</a> |
| Custom Prefab Editor | open a custom prefab or monument on a map of its own and change every part of it, see <a href="getting-started.md#start-cpe">Custom Prefab Editor</a> |
| CopyPaste Editor | edit a CopyPaste / Raidable Bases base, or generate a random raidable base, see <a href="getting-started.md#start-copypaste">CopyPaste Editor</a> |
| Skin Editor | every item and its skins like the game's skin screen, your own custom skins, sprays and wallpapers, see <a href="getting-started.md#start-skins">Skin Editor</a> |
| Bundle Explorer | every file inside the Rust client's bundles, to look at and extract, see <a href="tools-util-sub.md#tu-bundles">Bundle Explorer</a> |
| Connect to Co-op | join someone else's session |
| Relay Server (admin) | watch and run a live server, see <a href="menu-file.md#file-relay">Relay Server</a> |
| New empty map: Size / Base height / Create | a flat map (300–8000 m, up to 100,000 m with <code>--no-map-limit</code>; Rust servers accept 1000–6000) at that ground height (<kbd>Ctrl</kbd>+<kbd>N</kbd>) |
| Recent maps | first click selects, second click opens |
| Settings | open the Preferences (Rust folder, graphics, keys, camera, co-op) before you load a map |
| Upload Map | put a map on the web for a server to download, see <a href="menu-help.md#help-upload">Upload Map</a> |
| Set Client Folder… | choose another Rust install (bottom left) |
| Back to Map | close the start screen (only when a map is open) |
| Quit | close Rust Build straight away (your settings are saved first) |

> **Tip:** The start screen comes back from <b>File ▸ Start Screen…</b>, and automatically when a map fails to load (the error is shown in red at the top).

> **Tip:** Keyboard: arrow keys or <kbd>Tab</kbd> move between the buttons and <kbd>Enter</kbd> opens one; the number keys <kbd>1</kbd>–<kbd>9</kbd> open the first nine big buttons straight away (the others by click or <kbd>Tab</kbd>), <kbd>Esc</kbd> goes back to the open map. On a narrow window or a phone the buttons stack in one column and the page scrolls.

> **Tip:** Quitting is instant: <b>File ▸ Quit</b>, the window's ✕ or the start screen's <b>Quit</b> save your preferences and close in under a second. Save your map first: Quit does not ask.

<img src="anim/splash.webp" alt="The splash (3 s); its art stays up as the loading screen">

<sub>The splash (3 s); its art stays up as the loading screen</sub>

<img src="../help/img/start_screen.webp" alt="The start screen: every way to start plus Settings and Upload Map, a new empty map and the recent maps">

<sub>The start screen: every way to start plus Settings and Upload Map, a new empty map and the recent maps</sub>

<img src="anim/start_procedural.webp" alt="New Procedural Map: type the size, Find seed with land, Generate New Map; the loading screen shows the map picture while it is made">

<sub><b>New Procedural Map</b>: type the size, <b>Find seed with land</b>, <b>Generate New Map</b>; the loading screen shows the map picture while it is made</sub>

<img src="anim/start_openmap.webp" alt="Open Map: click the file, then Open; the map picture shows while it loads">

<sub><b>Open Map</b>: click the file, then <b>Open</b>; the map picture shows while it loads</sub>

<img src="anim/start_newmap.webp" alt="New empty map: click the size, Ctrl+A, type 2000, Enter, then Create">

<sub><b>New empty map</b>: click the size, <kbd>Ctrl</kbd>+<kbd>A</kbd>, type 2000, <kbd>Enter</kbd>, then <b>Create</b></sub>

<a name="start-heightmap"></a>

## Load Height Map: a playable map from a height map

Turn a height map into a map in a few steps: terrain, topology, biomes, ground textures and water; then add rivers, rocks and beaches with the generator.

1. On the start screen click <b>Load Height Map</b> and pick the file: PNG (8 or 16-bit, grey or a coloured topographic map), RAW / R16 (16-bit, square), TIFF (grey 8 / 16 / 32-bit or float heights; uncompressed, LZW, Deflate or PackBits), terrain data (<code>.redata</code> height layer) or a topographic colour picture as JPG or BMP.
2. A blank map is made and the <a href="menu-import.md#imp-heightmap">Import Heightmap</a> window opens straight away with a live 2-D and 3-D preview: the land share and the lowest and highest point, blue is under the sea (sea level is 0 m). Set the <b>Map size</b> at the top (a different size makes a new blank map of that size when you click Import), the <b>Mode</b> (<i>Island</i> shapes the coast and sea floor, <i>Raw</i> maps grey to height, <i>As is</i> uses the file exactly) and the other options. Float TIFFs suggest their own height range.
3. Click <b>Import</b>.
4. <b>Set Up the Terrain</b> opens next. Tick what to paint and press <b>Run</b>: <i>Topology</i> (ocean, beach, cliffs, mainland and the monument tiers with their shares and a <b>Loot (tier) angle</b>: the compass direction of the hardest tier), <i>Biomes</i> (arid, temperate, tundra, arctic and jungle weights, a <b>Biome angle</b>: the compass direction of the cold side, plus snow above a height you choose), and <i>Ground textures</i> (Rust's own textures by biome, slope and height, or simply by height and slope with a snow line). Both angles can come from the seed like in the game (<b>From seed</b>) or be set from 0 to 360° (0° = north, 90° = east); an arrow on the Topology and Biomes previews shows the direction.
5. The preview switches between Height, Topology, Biomes and Textures. Change a setting or the seed and press <b>Run Again</b>: the last run is replaced. <b>Undo Run</b> goes back to the imported terrain. <b>Done</b> closes the window; save with <b>File ▸ Save Map As…</b>.
6. Set Up the Terrain only sets up the ground. For rivers and lakes, cliffs, rocks and decor, spawn beaches, roads and monuments, run <a href="tools-gen-sub.md#gen-manager">Rerun Generation Steps</a> (<b>Tools ▸ Generation</b>) on the map next, or use <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a>: they are made once there, not twice.

> **Tip:** The painting uses Rust's own generator steps, so the result looks like a procedural map; it needs the Rust client folder (the height-and-slope textures work without it).

> **Tip:** <b>File ▸ Import ▸ Heightmap</b> reads every one of these files too and opens Set Up the Terrain after the import (untick <b>Then set up the terrain</b> to skip it).

> **Tip:** World Creator or other terrain tools: export a 16-bit PNG, RAW / R16 or TIFF and pick <i>As is (no processing)</i>: the lowest value becomes −500 m and the highest +500 m (the game's own height range), float TIFFs keep their metres. Export at 2049 × 2049 px for a pixel-exact import; other sizes are resized.

<img src="../help/img/start_heightmap.webp" alt="Load Height Map opens Import Heightmap with the map size at the top">

<sub>Load Height Map opens Import Heightmap with the map size at the top</sub>

<img src="../help/img/heightmap_topo.webp" alt="A topographic colour map with its colour scale">

<sub>A topographic colour map with its colour scale</sub>

<img src="../help/img/start_setup.webp" alt="Set Up the Terrain: the biome angle turned to 170° puts the cold side (snow) in the south; the arrow on the preview shows it">

<sub>Set Up the Terrain: the biome angle turned to 170° puts the cold side (snow) in the south; the arrow on the preview shows it</sub>

<img src="anim/start_heightmap_nz.webp" alt="Step by step: Load Height Map, pick the picture, check the preview, Import, untick From seed and type the loot and biome angles, Run, look at the Biomes preview, Done">

<sub>Step by step: <b>Load Height Map</b>, pick the picture, check the preview, <b>Import</b>, untick <b>From seed</b> and type the loot and biome angles, <b>Run</b>, look at the Biomes preview, <b>Done</b></sub>

<a name="start-open"></a>

## Demos, server saves and PNGs from the start screen

Open a demo or a server save without making a map first: Rust Build opens or makes the right map for it.

1. <b>Open Demo (.dem)</b>: if the demo's map is in your Rust <code>maps</code> folder it opens; a demo recorded on a procedural map generates that map (same size and seed). Otherwise you choose: pick the <code>.map</code> file, or play the demo on a blank map of the same size (players and buildings in the right places, flat ground). Then the <a href="menu-file.md#file-demo">Demo Player</a> opens.
2. <b>Open Server Save (.sav)</b>: a save named <code>&lt;level&gt;.&lt;size&gt;.&lt;seed&gt;.&lt;version&gt;.sav</code> generates that procedural map; a save named after a custom map uses the newest matching <code>.map</code> next to the save, in the Rust maps folder or among your recent maps. If none is found you choose the map file or a blank map of the size the save's entities cover. Then the <a href="menu-serversave.md#sav-open">Server Save</a> panel opens.
3. <b>PNG to Prefab</b>: a blank 1000 m map is made and the <a href="tools-prefabs-sub.md#tp-png">Create Prefabs from PNG</a> window opens.

> **Tip:** Generating a procedural map for a demo or save takes as long as New Procedural Map; your own generator settings are used, with the file's size and seed.

> **Tip:** Keep a custom map next to its saves with the same name (<code>MyIsland.map</code> and <code>MyIsland.289.sav</code>): Open Server Save then opens the map without asking.

<img src="anim/start_dem.webp" alt="Open Demo (.dem): pick the demo; its map is not in the Rust maps folder, so Choose the .map file…, pick it, then press ▶ in the Demo Player">

<sub><b>Open Demo (.dem)</b>: pick the demo; its map is not in the Rust maps folder, so <b>Choose the .map file…</b>, pick it, then press ▶ in the Demo Player</sub>

<img src="anim/start_sav.webp" alt="Open Server Save (.sav): pick the save; the map with the same name next to it opens, then the Server Save window lists every entity">

<sub><b>Open Server Save (.sav)</b>: pick the save; the map with the same name next to it opens, then the Server Save window lists every entity</sub>

<img src="anim/start_png.webp" alt="PNG to Prefab: Select PNG…, set Scale X and Z to 1 (one metre per pixel), Place at screen centre: a 128 × 64 m sign made of cubes">

<sub><b>PNG to Prefab</b>: <b>Select PNG…</b>, set <b>Scale X</b> and <b>Z</b> to 1 (one metre per pixel), <b>Place at screen centre</b>: a 128 × 64 m sign made of cubes</sub>

<a name="start-monument"></a>

## Monument Breaker: make your own monument from a game one

Pick any game monument and get it in pieces on a new map, ready to change and save as your own custom prefab or monument.

1. On the start screen click <b>Monument Breaker</b>. Search the list by name or folder (each kind of monument has its own picture); double-click a monument, or select it and click <b>Break onto a New Map</b>.
2. A blank 1000 m map is made and the monument is placed in the middle with <b>its ground</b>: the height, textures, biome, topology, holes and water it brings in the game. Its no-building areas become <i>prevent building</i> volumes and a <b>map marker</b> carries its name (both can be unticked; <b>Ground height</b> sets the height of the blank map).
3. The monument is then broken into its parts (as <a href="tools-prefabs-sub.md#tools-break">Break Prefab into Parts</a>), grouped and selected. If some meshes have no exact prefab, you are asked which to use (the Airfield asks about 22 times: <b>Use selected</b> takes the best match; with <b>Remember this choice for the session</b> ticked the next break asks nothing). Click a part to select the whole group; double-click a part to select only that one.
4. The Monument Breaker panel offers the next step: <b>Create Custom Prefab</b> (draw a region and keep the ground too), <b>Save Selection as Custom Prefab</b> (the parts only, see <a href="tools-prefabs-sub.md#tp-custom">Custom prefabs</a>) or <b>Save Map As…</b>.

<img src="../help/img/start_monument.webp" alt="Monument Breaker: pick a monument">

<sub>Monument Breaker: pick a monument</sub>

<img src="../help/img/start_monument_done.webp" alt="The Gas Station in 592 parts with its ground and no-building volume">

<sub>The Gas Station in 592 parts with its ground and no-building volume</sub>

<img src="anim/start_monument_break.webp" alt="The Airfield step by step: search, pick it, untick No-building volumes for a clearer view, Break onto a New Map; double-click one hangar, Save Selection as Custom Prefab…, type a name, Save">

<sub>The Airfield step by step: search, pick it, untick <b>No-building volumes</b> for a clearer view, <b>Break onto a New Map</b>; double-click one hangar, <b>Save Selection as Custom Prefab…</b>, type a name, <b>Save</b></sub>

<a name="start-cpe"></a>

## Custom Prefab Editor: change every part of a custom prefab or monument

<b>File</b> ▸ <b>Custom Prefab Editor…</b>

Open a custom prefab (or a monument you broke into parts) on a blank map of its own and change everything in it with the normal tools: its prefabs, paths, height, splat, biome, alpha and topology, and the anchor it is placed by. Save puts it back in the same file.

1. On the start screen click <b>Custom Prefab Editor</b> (or <b>File ▸ Custom Prefab Editor…</b> with a map open).
2. Pick a custom prefab from the list (search by name), <b>Open File…</b> for a <code>.prefab</code> anywhere, <b>New Empty</b> to start from nothing, or <b>Break a Monument…</b> to start from a game monument. Set the <b>Ground height</b> of the blank map round it.
3. It is placed in the middle of a map just big enough for it, exactly as saved (every terrain layer texel for texel), with every part on its own: move, rotate, scale, sculpt, paint and add prefabs and paths as on any map.
4. The <b>Custom Prefab Editor</b> panel shows the <b>Anchor</b> (the orange pin: the point the prefab is placed by; type it, <b>Pick on Map</b> or <b>Centre on Prefabs</b>) and the <b>Region</b> that is saved (the cyan outline: its own outline or a width × depth rectangle, <b>Fit Region to Prefabs</b>), and how many prefabs are inside and outside it.
5. <b>Rotate about</b> sets the point the selected prefabs turn about with the rotate gizmo, the rotate key and the Rotate 90° buttons: <b>Selection centre</b> (one prefab turns in place, several about their middle), <b>The anchor</b>, or <b>A point</b>: type its x and z, <b>Pick on Map</b>, or select a prefab (a hinge, a corner) and click <b>At Selection</b>. The point is the pink marker; a single prefab then swings round it too.
6. Choose what is saved (Prefabs, Paths, Height, Splat, Biome, Alpha, Topology) and click <b>Save</b> (the same file) or <b>Save As…</b> (a new name in your custom prefabs folder).

> **Tip:** Opening another map ends the session; the panel's <b>Close Editor</b> keeps the map open without the panel.

> **Tip:** The rotation pivot only changes rotating: moving and scaling work as before, the gizmo stays on the selection, and the pivot is not saved in the prefab.

> **Tip:** Tilting (the red and blue rings) turns about the pivot at the selection's own height; a pivot set with <b>At Selection</b> uses that prefab's height.

<img src="../help/img/custom_prefab_editor.webp" alt="Pick the custom prefab to edit, or start a new one or from a monument">

<sub>Pick the custom prefab to edit, or start a new one or from a monument</sub>

<img src="../help/img/cpe_pivot.webp" alt="Rotate about: A point: the selected box turns about the pink marker instead of its own middle">

<sub><b>Rotate about: A point</b>: the selected box turns about the pink marker instead of its own middle</sub>

<a name="start-copypaste"></a>

## CopyPaste Editor: raidable bases, loot, locks, turrets and IO

<b>File</b> ▸ <b>CopyPaste Editor…</b>

Edit a base saved by the Oxide CopyPaste plugin (<code>oxide/data/copypaste/&#42;.json</code>, also what Raidable Bases loads) on a map of its own: grades and skins, doors and locks, the loot in every box, turrets, traps and IO wiring; or generate a random raidable base. Save writes the file back with every setting it does not change kept as it was.

1. On the start screen click <b>CopyPaste Editor</b> (or <b>File ▸ CopyPaste Editor…</b>). <b>Choose Folder…</b> once (for example your server's <code>oxide/data/copypaste</code>) and pick a base, or <b>Open File…</b>, <b>New Empty</b> or <b>Generate Random…</b>.
2. The base is pasted in the middle of a flat map exactly as in the file, with its IO wires; nothing outside the editor is added.
3. <b>Whole base</b>: set the <b>Grade</b> of the selected or of all building blocks, <b>Lock All Doors</b> with one 4-digit code (or <b>Remove All Locks</b>), pick a <b>Difficulty</b> and <b>Fill Loot</b> (every box gets random loot of that tier and the tool cupboard building resources) or <b>Clear Loot</b> (empty boxes: Raidable Bases fills them from its own loot tables), and <b>Arm Turrets &amp; Traps</b> (turrets get the chosen gun with a full magazine and ammo, shotgun traps handmade shells, flame turrets and generators low grade fuel, SAM sites rockets).
4. Click a part of the base: the <b>Selected</b> section shows what that entity can have: skin ID, flags (Open, On…), lock and code, the items in it (<b>Add Item…</b> any game item, amount, skin, slot, <b>Fill Random</b>, <b>Clear</b>), a turret's gun and authorised players, a sleeping bag's name, and <b>Edit JSON…</b> for every other field the plugin saves. With several selected: copy the loot of the first to the rest, lock the selected doors, one skin for all.
5. <b>IO Wiring…</b> opens the <a href="menu-import.md#imp-copypaste">IO window</a> to wire switches, generators, branches, turrets and door controllers; <b>Building Planner…</b> builds walls, floors and roofs that snap like the game.
6. <b>Save</b> writes the file (or <b>Save As…</b> a new one). Every change before that is one undo step.

| Control | What it does |
| --- | --- |
| Generate… | a new random base for a difficulty and a seed (the same seed gives the same base): rooms behind locked doors with the tool cupboard by the core's door and loot deepest inside, a stairwell, honeycomb on the harder tiers, embrasures, shotgun traps (half on the ceilings) and flame turrets watching the doors, turrets inside powered by small generators through a switch and a branch each, SAM sites on the roof and landmines at the entrance, sized like real bases of each tier. Untick the loot for a template, or the locks and arming. |
| Only spawnable prefabs | a CopyPaste base can only hold game entities, so while the editor is open the Prefab Library lists only those; monuments, rocks, decor, volumes and markers can't be placed, a custom prefab brings only its spawnable parts, and anything else in the base is shown in red and left out when you save (Select / Remove) |

> **Tip:** Opening a file and saving it again changes nothing: positions, rotations, grades, items, locks, flags, signs and IO wires are written back as they were.

> **Tip:** Entities the editor does not know (from a newer game version) are kept in the file untouched.

<img src="../help/img/copypaste_editor.webp" alt="A generated Hard base in the CopyPaste Editor with a loot box selected">

<sub>A generated Hard base in the CopyPaste Editor with a loot box selected</sub>

<img src="../help/img/base_generator.webp" alt="Generate a Raidable Base: difficulty, seed, size, honeycomb, turret gun, loot, arming and locks">

<sub>Generate a Raidable Base: difficulty, seed, size, honeycomb, turret gun, loot, arming and locks</sub>

<a name="start-skins"></a>

## Skin Editor: every item and its skins, and your own

<b>File</b> ▸ <b>Skin Editor…</b>

Look at every item of the game with its skins, like the game's skin screen, and make fully custom skins from your own pictures.

1. On the start screen click <b>Skin Editor</b> (or <b>File ▸ Skin Editor…</b> with a map open).
2. Pick a category (<i>Items with skins</i>, Weapon, Construction, Attire…) or search, and click an item: its model turns in the middle (drag to turn it, mouse wheel to zoom, double-click to reset).
3. Click a skin on the right: every approved skin the game ships is drawn on the model. For any Steam Workshop skin type or paste its ID or link into <b>Workshop</b>: its Workshop picture and name show (the game downloads its textures from Steam, so the model keeps the default look). <b>Copy Skin ID</b> copies it for loot, kits or the CopyPaste Editor.
4. <b>Fully custom skin</b>: choose a part of the model (its material), click <b>Picture…</b> and pick a PNG, JPG or WebP: the model shows it at once. <b>Save Workshop Folder…</b> writes a Rust Workshop item (manifest with the item's type, one texture per part, icon) for the game's Workshop uploader.
5. <b>Sprays, Wallpapers &amp; Icons…</b> opens the <a href="tools-entities-sub.md#tools-skineditor">picture editor</a> for your own sprays, wallpapers and item icons.

<img src="../help/img/skin_studio.webp" alt="The Skin Editor: the Assault Rifle with its Digital Camo skin on the model">

<sub>The Skin Editor: the Assault Rifle with its Digital Camo skin on the model</sub>

<a name="data-folder"></a>

## Where settings and caches are kept (RustBuildData)

The exe is portable: settings, caches, generated maps and custom prefabs go in a <code>RustBuildData&#92;</code> folder next to it.

1. Run the exe from a folder you can write to; <code>RustBuildData&#92;</code> is created next to it on the first start.
2. Open it from <b>Edit ▸ Preferences ▸ Folders ▸ Settings and caches ▸ Open</b>.
3. To move Rust Build to another PC, copy the exe <i>and</i> <code>RustBuildData&#92;</code>.

| Control | What it does |
| --- | --- |
| rustbuild&#95;prefs.cfg | all preferences, window positions, recent files |
| rustbuild&#95;client.cfg | the Rust folder you picked |
| newmaps&#92; | new and generated maps until you use Save As |
| customprefabs&#92; | your custom prefab library |
| worldgen&#95;cache&#92; | generator cache (built by the first procedural map) |
| procgen&#95;settings.json, procgen&#95;presets&#92; | generator settings and presets |
| benchmark&#92; | benchmark map, image and results.txt |
| prefab&#95;id&#95;history.tsv | every prefab id seen per Rust build (see Prefab ID History) |

> **Tip:** If the exe folder is read-only (for example Program Files) Rust Build falls back to <code>%APPDATA%&#92;Godot&#92;app&#95;userdata&#92;Rust Build</code>.

> **Tip:** Advanced: <code>RUSTBUILD&#95;DATA&#95;DIR</code> (environment) or <code>++ --data-dir=&lt;folder&gt;</code> on the command line choose another data folder.

<a name="report-bug"></a>

## Report a bug (test build)

Rust Build 1.0.0-beta is a test build. Every bug report helps; the log file tells what the editor was doing.

1. Note what you did just before the problem (menu item, tool, map size), and whether it happens again when you repeat it.
2. Find the log: <b>Help ▸ About RustBuild ▸ Report a bug</b> shows its path and <b>Open the log folder</b> opens it. It is <code>rustbuild.log</code> next to <code>RustBuildEditor.exe</code>.
3. After a crash there is also a <code>rustbuild&#95;crash.log</code> in the same folder.
4. Post the description, <code>rustbuild.log</code> (and the crash log, and the map if you can share it) on the <a href="https://discord.gg/ucs5r5mGhd">Rust Build Discord</a> (https://discord.gg/ucs5r5mGhd). The same link is in <b>Help ▸ About RustBuild</b>.

> **Tip:** Each start adds to the same log (a line <code>=== RustBuild start &lt;date&gt; ===</code> marks every start), so the newest session is at the end.

> **Tip:** If the exe folder is read-only the log goes to <code>%TEMP%</code> instead; Help ▸ About RustBuild shows the real path.

> **Tip:** The version is in the title bar and in Help ▸ About RustBuild (<b>RustBuild 1.0.0-beta</b>).

<a name="graphics-first"></a>

## Graphics on the first start: automatic tuning

The first time you start Rust Build it tests your PC for a few seconds and picks graphics settings that run smoothly on it, so a laptop with integrated graphics and a gaming PC both get a good start.

1. A window <b>Tuning the graphics for this computer</b> appears over the loading screen: it checks the hardware (graphics card, video memory, processor, memory, screen), then runs a short test scene for each preset. The scene is built like a big map full of monuments, so the result holds on large maps too.
2. It picks one step below the highest preset that would reach 60 FPS on a big, busy map (integrated graphics stay at Low or below), and also sets texture size, render scale, loading threads and the memory limit. A notice tells you the result, for example <i>Graphics set to Low for this computer (about 60 FPS expected)</i>.
3. Click <b>Skip</b> to stop the test and keep the current settings.
4. Run the same test any time with <b>Edit ▸ Preferences ▸ Graphics ▸ Detect &amp; tune…</b> (see <a href="preferences.md#prefs-graphics">Graphics</a>). There the result waits until you press <b>Apply</b>.

> **Tip:** It is easier to turn settings up than down: start from the tuned settings and raise what you care about (view distance, shadows, textures).

> **Tip:** If the window closes straight away on another PC, start it once with <code>RustBuildEditor.exe --rendering-driver d3d12</code>, or pick the driver in Preferences ▸ Graphics ▸ System.

> **Tip:** Keep maps around 1000–2000 m on laptops with integrated graphics; 4000 m maps with many monuments want a real graphics card.

#### When a map runs slowly

1. If the frame rate stays below 30 FPS (45 FPS on maps with many prefabs) for a while after a map has loaded, the <b>Low frame rate</b> window asks whether to lower the settings.
2. <b>Lower settings</b> goes one preset down straight away; <b>Detect &amp; tune…</b> opens Preferences ▸ Graphics and runs the test; <b>Not now</b> closes the window; <b>Don't ask again</b> switches the question off.
3. Switch it back on with <b>Offer lower settings when the frame rate stays low</b> on the Graphics page.

<img src="../help/img/gfx_tune.webp" alt="Tuning the graphics for this computer (first start)">

<sub>Tuning the graphics for this computer (first start)</sub>

<img src="../help/img/low_fps.webp" alt="The Low frame rate window">

<sub>The Low frame rate window</sub>

---

← [Full Feature List](features.md) · [How-to contents](README.md) · [What's new](whats-new.md) →
