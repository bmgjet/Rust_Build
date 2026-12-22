<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Selecting and moving prefabs](selection.md) · [How-to contents](README.md) · [Preferences](preferences.md) →

# Main windows

Every window has a title bar to drag and a ✕ to close. Drag any edge or corner to resize it (the cursor turns into a resize arrow; the bottom-right corner has a small grip): lists, trees, text and previews grow with the window. A window can be made much smaller than its content: the content then scrolls inside it. The <b>–</b> button rolls a window up to its title bar. Positions, sizes, rolled-up windows and open windows are remembered between sessions; <b>View ▸ Windows ▸ Reset All Windows</b> puts every window back to its first spot and size, and <b>Edit ▸ Preferences ▸ General ▸ Windows</b> resets one window at a time. Windows can also leave the editor and go onto another monitor (see <a href="windows.md#win-monitors">Windows on other monitors</a>).

- [Windows on other monitors](#win-monitors)
- [Roll up windows](#win-rollup)
- [Prefab Library](#win-library)
- [Imported 3D models](#win-models)
- [Scene Hierarchy](#win-hierarchy)
- [Inspector](#win-inspector)
- [Brush Options (advanced)](#win-brushopts)
- [Mini map and monument markers](#win-minimap)

<a name="win-monitors"></a>

## Windows on other monitors

Drag any tool window out of the editor and it becomes a window of its own that you can put anywhere on your desktop, also on a second monitor.

1. Hold the left mouse button on the window's title bar and drag it past the edge of the editor window: it turns into its own window and follows the mouse.
2. Let go where you want it, on any monitor. It stays above the editor and is minimised with it.
3. To dock it again, drag it by its title bar back over the editor and let go: it is a normal window inside the editor again.
4. The window keeps working as usual: ✕ closes it, the edges resize it, and the editor's keys still work while it has the focus.

> **Tip:** Rust Build remembers the monitor and the spot: on the next start the window comes back there. If that monitor is gone, the window opens inside the editor instead.

> **Tip:** <b>View ▸ Windows ▸ Reset All Windows</b> brings every window back into the editor.

> **Tip:** While you drag a window outside the editor it stays on a monitor: past the edge of the screen it stops at the edge.

> **Tip:** Windows stay inside the editor on the start screen.

<a name="win-rollup"></a>

## Roll a window up to its title bar

Every window has a <b>–</b> button next to the ✕. It shrinks the window to its title bar so you can see the view, without closing it or stopping anything: handy when you have several windows open (for example while wiring IO) but only use two of them at a time.

1. Press <b>–</b> on the title bar (or double-click the title): only the title bar is left.
2. Drag the bar anywhere; let go near the top or bottom edge of the editor and it snaps onto that edge.
3. Press <b>+</b> (or double-click the title) to open the window again at its size. A bar parked at the bottom edge opens upwards.
4. ✕ still closes the window (and ends what it runs, for example the Demo Player), as before.

> **Tip:** Rust Build remembers which windows are rolled up: they open that way next time.

> **Tip:** Rolled-up windows can also go onto another monitor (see <a href="windows.md#win-monitors">Windows on other monitors</a>).

> **Tip:** Need a window smaller but not rolled up? Drag its corner: windows shrink down to a small box and their content scrolls.

<img src="../help/img/win_rollup_shrink.webp" alt="IO Entity and Visibility Filter rolled up, Undo History made small (its content scrolls)">

<sub>IO Entity and Visibility Filter rolled up, Undo History made small (its content scrolls)</sub>

<a name="win-library"></a>

## Prefab Library

<b>View</b> ▸ <b>Windows</b> ▸ <b>Prefab Library</b> &nbsp; <kbd>Tab</kbd>

Every prefab of the game (and your custom prefabs) in a searchable tree, a list or a grid of rendered pictures, with a 3-D preview.

1. Press <kbd>Tab</kbd> and type in <b>Search prefabs…</b> (e.g. <i>barrel</i>, <i>gas&#95;station</i>). Several words match in any order: <i>static generator</i> finds the same as <i>generator static</i>.
2. Click <b>Filter by type ▸</b> and tick types to show only those: <b>Monument</b>, <b>IO</b>, <b>Entity</b>, <b>Sign</b>, <b>Item</b>, <b>Spawner</b>, <b>Loot</b>, <b>Rock / Cliff</b>, <b>Vegetation</b>, <b>Building</b>, <b>Deployable</b>, <b>Vehicle</b>, <b>NPC / Animal</b>, <b>Effect / Sound</b>, <b>Volume</b>, <b>Prop / Structure</b>, <b>Custom</b>, <b>Modding</b>. Ticked types add up; <b>Clear</b> clears the search box and unticks them all.
3. <b>Click</b> a row (or a picture in <b>View as ▸ Icons</b>) to arm it (ghost preview), then click the terrain to place, as often as you like. <kbd>Esc</kbd> stops.
4. <b>Double-click</b> places it where the camera looks.
5. <b>Drag</b> a row or picture into the 3-D view and drop it; <kbd>Esc</kbd> or <kbd>RMB</kbd> cancels.
6. <b>Right-click</b> a row or picture: place at view centre, go to a placed instance (again = next), select all placed, copy the path.

| Control | What it does |
| --- | --- |
| View as: Tree / List / Icons | <b>Tree</b> shows the prefabs in their folders, <b>List</b> shows every prefab in one alphabetical list (a name found in several folders shows its folder in brackets), and <b>Icons</b> shows them as a grid of rendered pictures with the name on hover. Rust Build remembers the choice; the picture size is <b>Preferences ▸ General ▸ Prefab icon size</b> |
| Custom | your custom prefabs (.prefab files) |
| 3D Models | your imported 3D models and <b>Import 3D Model…</b>, see <a href="windows.md#win-models">Imported 3D models</a> |
| Recent | the last 12 you used |
| Create Custom Prefab… / From Selection… | copy an area of the map as a custom prefab, or save the selected prefabs (asks for a name) |

> **Tip:** Placement uses the Brush Options snapping and, if on, the monument terrain stamp.

> **Tip:** The first time you tick IO, Entity, Sign, Spawner, Loot, Vehicle or NPC the library reads the prefabs' game scripts (<i>Reading prefab types… N%</i>); the result is kept for next time.

> **Tip:** The ↻ 90° button on the preview turns the selected prefab a quarter turn; its rotation is remembered for that prefab and used by its icon too.

> **Tip:** Icons are rendered once and cached in <code>prefab&#95;icons</code>, so later visits read the saved pictures in the background instead of drawing them again. Only the pictures on screen are rendered while scrolling, at most 512 icon textures are kept in video memory, and leaving Icons view or hiding the library releases them; a search or type filter shows every hit when there are up to 512.

> **Tip:** <kbd>R</kbd> / <kbd>Shift</kbd>+<kbd>R</kbd> turn the armed prefab's ghost 45° (the other way with Shift); with a custom group armed they turn it 15°, and with nothing armed they rotate the selection. Placing or cancelling resets the ghost rotation.

<img src="anim/library_drag.webp" alt="Dragging a prefab from the library into the view">

<sub>Dragging a prefab from the library into the view</sub>

<img src="../help/img/library.webp" alt="Prefab Library: the search crate with the Loot type ticked">

<sub>Prefab Library: the search crate with the Loot type ticked</sub>

<img src="../help/img/library_list.webp" alt="View as List: the search barrel as one alphabetical list">

<sub>View as List: the search barrel as one alphabetical list</sub>

<a name="win-models"></a>

## Imported 3D models (OBJ, glTF, FBX, Blender…)

<b>View</b> ▸ <b>Windows</b> ▸ <b>Prefab Library</b>

Bring your own 3D models into a map. For Rust itself the model is rebuilt from the game's cube prefabs, so every server and player sees it. For your own game or tool the real model is saved in the map's data, where Rust ignores it and your program can load it.

1. Click <b>Import 3D Model…</b> under the <b>Prefab Library</b> (<kbd>Tab</kbd>), or <b>3D Models ▸ Import 3D Model…</b> at the top of its list, or <b>File ▸ Import ▸ 3D Model…</b>.
2. Pick the file: <b>glTF / GLB</b>, <b>FBX</b>, <b>OBJ</b> (its .mtl and textures next to it are used), <b>STL</b> or <b>PLY</b>. With <a href="https://www.blender.org">Blender</a> installed also <b>.blend</b>, Collada (.dae), USD (.usd / .usdz), Alembic (.abc), X3D / VRML and 3DS: Rust Build runs Blender in the background to convert them.
3. Answer <b>What is this model for?</b> Rust and its servers can only show prefabs the game already has, so there are two ways to use a model.
4. <b>Rust (the game)</b>: set the <b>Number of cubes</b> and the <b>Cube</b> (its material) and click <b>Build from cubes</b>. The model's surface is divided into that many near-flat pieces and one of the game's cubes is stretched and turned to lie on each. The result is a custom prefab under <b>Custom ▸ models</b>, armed for placing: click on the map. It is made of ordinary prefabs, so it saves, loads and runs on a server like anything else you place.
5. <b>Another game or tool</b>: set the options and click <b>Import</b>. The real model is added under <b>3D Models</b> and armed: click on the map to place it, like any prefab.
6. Move, rotate, scale, copy, paste, delete and undo it with the normal tools. The models you imported stay in the library for every map.
7. Save the map: every placed real model goes in the map's data entry <b>rustbuild.models</b> (see it in <a href="tools-map-sub.md#tm-data">Map Data</a>), each model once however often it is placed. Opening the map again brings them back.

| Control | What it does |
| --- | --- |
| Number of cubes (Rust) | 20 to 20,000, 300 by default: about 100 gives the rough shape, 300 a good likeness, 3000 a smooth one; 20,000 (about as many as one area of a map takes) follows the model most closely. Every cube is a prefab on the map |
| Cube (Rust) | which of the game's cube prefabs to build from (concrete, metal, brick, glass, tiled ones and more): it gives the model its material |
| Rocks: On rounded parts (Rust) | the rounded parts of the model (a head, a shoulder, a ball) are made of one of the game's small rocks, stretched to fit, and the rest of cubes: one round rock stands where many flat cubes would have, and the cubes it saves go to the rest of the model. Pick the rock next to it (20 small rocks of the four biomes). Turning it on picks the <b>Rock 03 (tiled)</b> cube, which has the rocks' texture; any other cube can be chosen. A model without rounded parts gets no rocks |
| Flat faces: One cube each (Rust) | on by default: a large flat face of the model (a base slab, a wall, a table top) is one cube, as deep as the model is solid under it, so a slab or a block is a single cube however many cubes you ask for; those cubes go to the rest of the model. <b>flat within</b> is how far the face may be from a plane, as a share of the model's longest side (0.3 % of a 10 m model is 3 cm): raise it for slightly uneven faces. Only large faces count (0.4 % of the model's surface when truly flat, 2 % when only just within the tolerance), so gently curved parts keep their cubes. Off cuts flat faces into many cubes like the rest |
| Cube length (LOD) (Rust) | the game shows a cube in less detail, and stops showing it, from a distance that depends on its longest edge. Above 0 m, every cube whose longest edge is shorter is pushed deeper into the model, where it is not seen, until it is that long or the model ends there; it never comes out of the model. Thin parts (a wing, a tail) have no room for it and stay as they are, and rocks are not changed. 0 leaves the cubes alone |
| Scale | 1 = the file is in metres; 0.01 for centimetres, 0.001 for millimetres (STL and CAD); above 1 to make it bigger, for example 10 for a statue |
| Up axis | Y up (glTF, FBX, OBJ from Blender) or Z up (CAD, 3D printing; picked for STL) |
| Pivot: Bottom centre | the model stands on the ground where you place it; off keeps the file's own origin |
| Max texture size | bigger textures are scaled down (512 to 4096 px or as in the file): textures are stored in the map |
| Textures as | PNG (lossless, every glTF loader), WebP (much smaller, needs EXT&#95;texture&#95;webp) or JPEG (small, no transparency) |

> **Tip:** A progress window shows each import, and <b>Cancel</b> stops it at any point. Only models with a skeleton, or built from millions of triangles of repeated parts, have a last packing step that cannot be cancelled.

> **Tip:** When an OBJ's material file or textures are missing, the import window says so and <b>Fix in OBJ Editor…</b> opens it in the <a href="tools-util-sub.md#tu-objedit">OBJ Editor</a>.

> **Tip:** Every model is stored as glTF binary (meshes, materials and textures in one file) and the entry is a ZIP compressed with Deflate, on top of the map file's own LZ4 compression.

> **Tip:** Keep models light (a few thousand triangles, 1024–2048 px textures): players download the whole map file from the server.

> **Tip:** The format for your own game or tools: <a href="RustBuild_3D_Models_Format.md">RustBuild&#95;3D&#95;Models&#95;Format.md</a> (how to read the map file and the entry, the coordinate spaces, Unity / Godot / three.js placement) and the reader <a href="RustBuildModels.cs">RustBuildModels.cs</a> (C&#35;, no protobuf library).

> **Note:** Rust servers and players do not see imported models: they are for other programs that read the map. The map still loads in Rust as usual.

<img src="../help/img/import_model_choice.webp" alt="The import window asks what the model is for">

<sub>The import window asks what the model is for</sub>

<img src="../help/img/model_cubes.webp" alt="A 10 m statue (left) rebuilt from 18,400 of the game's concrete cubes (right)">

<sub>A 10 m statue (left) rebuilt from 18,400 of the game's concrete cubes (right)</sub>

<img src="../help/img/cube_rocks.webp" alt="A ball on a block from 200 rock cubes (left), and with Rocks on (right): 12 rocks make the ball">

<sub>A ball on a block from 200 rock cubes (left), and with <b>Rocks</b> on (right): 12 rocks make the ball</sub>

<img src="../help/img/imported_models.webp" alt="Imported models on a map: an OBJ with its texture, an STL, a PLY and a mesh">

<sub>Imported models on a map: an OBJ with its texture, an STL, a PLY and a mesh</sub>

<a name="win-hierarchy"></a>

## Scene Hierarchy

<b>View</b> ▸ <b>Windows</b> ▸ <b>Scene Hierarchy</b> &nbsp; <kbd>F1</kbd>

All prefab types on the map with their counts, or all paths (roads, rails, rivers, powerlines, trails, the cargo ship and APC paths). The list updates by itself whenever the map changes: delete, undo / redo, paste, duplicate, placing, co-op edits and loading a map.

1. Pick <b>Prefabs</b> or <b>Paths</b> at the top. Rust Build remembers the choice.
2. <b>Prefabs</b>: filter by name (several words in any order); sort A–Z, by distance, newest or oldest.
3. View <b>Grouped</b> (one row per prefab type, the default) or <b>List</b> (every prefab on its own row, nearest to the camera first; the distance is shown on the row and ↻ sorts again after you fly somewhere else; the nearest 5000 are listed). Rust Build remembers the choice.
4. Click a row to select every instance of that type; double-click to fly to one instance (again = next). In the List view a click selects that one prefab and flies to it.
5. <b>Select All</b> selects every prefab in the list (it follows the filter), and <b>Delete Selected</b> (or <kbd>Del</kbd>) deletes the selection as one undo step: for example filter <i>rock</i>, Select All, Delete Selected.
6. Filter <i>Hidden only</i> or <i>Locked only</i> to find hidden or locked prefabs; clicking a row (or Select All) brings them back.
7. More filters: <i>Grouped only</i> (prefabs in a group, see Edit ▸ Group), <i>Entities only</i> (prefabs that are entities in the game, such as loot crates, vending machines, doors, deployables and building blocks, or that carry entity data like a skin, sign picture, code or scale) and <i>World prefabs only</i> (everything else: monuments, rocks, cliffs, decor). Hover an entry for its description.
8. <b>Paths</b>: one row per path with its name, type and number of nodes (hover for length and width). Filter by name or type, e.g. <i>rail</i>.
9. Click a path to select it in <b>Path Tools</b> (it opens) and fly to it; <kbd>Ctrl</kbd>+click or <kbd>Shift</kbd>+click selects several.
10. <b>Select All</b> then <b>Delete Selected</b> (or <kbd>Del</kbd>) removes every listed path as one undo step, also in co-op. For example filter <i>road</i>, Select All, Delete Selected removes all roads. Deleting a path leaves the terrain it already shaped.

<img src="anim/hierarchy_filter.webp" alt="Filter the list, click a type to select it, double-click to fly to one">

<sub>Filter the list, click a type to select it, double-click to fly to one</sub>

<img src="../help/img/hierarchy.webp" alt="Scene Hierarchy: prefab types">

<sub>Scene Hierarchy: prefab types</sub>

<img src="../help/img/hierarchy_paths.webp" alt="Scene Hierarchy: the Paths list">

<sub>Scene Hierarchy: the Paths list</sub>

<img src="../help/img/hierarchy_list.webp" alt="The List view: one row per prefab, nearest to the camera first, with its distance">

<sub>The List view: one row per prefab, nearest to the camera first, with its distance</sub>

<a name="win-inspector"></a>

## Inspector and Components window

<b>View</b> ▸ <b>Windows</b> ▸ <b>Inspector</b>

Opens with the selection: name, category, exact transform and the tools for that prefab, in a narrow window at the side. The prefab's parts (its node and component tree) open in their own window.

1. Select a prefab; the title shows its name (hover for the full path) and the number of others selected. A short summary below it shows the file, position, rotation and scale. <b>Copy name</b> next to it copies the prefab's full path; <kbd>Shift</kbd>+click copies only its short name.
2. Click <b>Components…</b> to open the <b>Components</b> window with the prefab's whole node / component tree. Click a node or a component to see it on the prefab in the selection colour: a mesh is tinted and boxed, a collider shows its shape, a node shows everything under it. <kbd>Ctrl</kbd>+click selects more rows, double-click or <b>Frame</b> flies the camera to them, <b>Clear</b> (or closing the window) removes the highlight. <b>Copy</b> copies the path and the tree; big trees are shown in pages.
3. To change the category, click the <b>Category</b> line: it turns into a text box. Type the new category and press Enter (or <kbd>Esc</kbd> to cancel). With several prefabs selected, all of them get it, as one undo step.
4. Something flying or sunk? Click <b>Snap to ground</b> under the category: every selected prefab is put on the ground (its lowest point on the terrain; monuments by their own ground level). When the selection is over water the buttons are <b>Snap to sea bed</b> and <b>Snap to water</b>, which puts them on the water surface (the sea, a lake or river, or a pool under it). One undo step, also in co-op.
5. Type <b>Position / Rotation / Scale</b>: a value applies as soon as you press Enter or <kbd>Tab</kbd> or leave the box (there is no Apply button; <kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes it). The numbers are the game's own coordinates and rotation angles, the same as the game and other map editors show (on a 1000 m map the top-left corner is X -500, Z 500). Only the fields you changed are applied; the others keep their exact value.
6. The fields follow the prefab live while you move, turn or scale it with the gizmo, the arrow keys or R, and after undo / redo or a co-op edit; a field you are typing in is left alone.
7. <b>Transform tools ▸</b>: copy / paste position, rotation, scale; rotate 90° steps; move to cursor; hide; lock; snap steps.
8. The two switches on the title bar: <b>🔒 Lock</b> keeps the prefab where it is — it can't be moved or deleted, but stays selectable so you can still look at it here; <b>👁 Hide</b> stops drawing it (Edit ▸ Hide / Lock ▸ Unhide All shows it again). Both are for the editor only and are not saved in the map.
9. Messages from the windows (results, warnings, debug lines) go to <b>Help ▸ Console</b>, so the windows keep their size.
10. A hidden prefab can still be picked in <b>Prefabs Near Camera</b> or the <b>Scene Hierarchy</b>: its whole group is selected and it stays hidden, drawn as a see-through green copy; switch <b>👁 Hide</b> off to show it again.
11. Every window's title bar has the same layout: its name, the window's own switches, then <b>?</b> (its how-to), <b>–</b> (roll up to the title bar) and <b>✕</b> together on the right.
12. Use the rows for this kind of prefab (below). ✕ deselects.

| Control | What it does |
| --- | --- |
| Category | the category saved in the map (Monument, Decor…); click to edit. Building blocks and NPC / vehicle markers have none |
| Copy name | copy the full prefab path; <kbd>Shift</kbd>+click copies the short name |
| Components… | the node / component tree in its own window; click rows to highlight them on the prefab |
| X / Y / Z (above the boxes) | click one to choose the axis the rotate key (<kbd>R</kbd>, <kbd>Shift</kbd>+<kbd>R</kbd> the other way) turns the selection about; the picked one shows the key next to its letter. Y is the default. One prefab turns about its own axis, several about that axis through their middle. The choice is remembered |
| Snap to ground / Snap to sea bed / Snap to water | put the origin of the selection (where the move arrows sit) on the ground, the sea bed or the water surface (water buttons only over water) |
| Grade | building blocks: Twigs, Wood, Stone, Metal, TopTier |
| Prefab terrain | apply the monument's terrain stamp (all or one layer), on placement, ghost |
| Break prefab + deep / meshes / ask | see <a href="tools-prefabs-sub.md#tools-break">Break</a> |
| Layout ◀ ▶ | lettered monuments (swamp&#95;a/b/c…): swap the layout in place; desert military bases and underwater labs: cycle server-style spawn layouts (view only) |
| Marker name | monument&#95;marker: the name shown on the in-game map |
| Loot / Vending (own small window) | loot containers and vending machines: use a custom loot or vending profile, see <a href="tools-entities-sub.md#te-vending">Loot and vending profiles</a> |
| NPC panel | NPC spawners: type and respawn times, see <a href="tools-entities-sub.md#te-npc">NPC spawners and vehicles</a> |

> **Tip:** The category is saved in the map and synced in co-op. Loot and vending profiles are stored in the category too (<code>:::MyLoot</code>), so edit those with the Loot / Vending window instead.

<img src="../help/img/inspector.webp" alt="The compact inspector and the Components window">

<sub>The compact inspector and the Components window</sub>

<img src="../help/img/inspector_category.webp" alt="Click the Category to edit it">

<sub>Click the Category to edit it</sub>

<img src="../help/img/inspector_rot_axis.webp" alt="Z clicked: the rotate key now turns the selection about Z">

<sub><b>Z</b> clicked: the rotate key now turns the selection about Z</sub>

<img src="../help/img/inspector_components.webp" alt="Copy name, and a mesh and a collider picked in the Components window shown on the barrel">

<sub>Copy name, and a mesh and a collider picked in the Components window shown on the barrel</sub>

<a name="win-brushopts"></a>

## Brush Options (advanced)

<b>View</b> ▸ <b>Windows</b> ▸ <b>Brush Options (advanced)</b>

All brush, placement, scatter and fill settings in one place.

| Control | What it does |
| --- | --- |
| Brush size / type / rotation | shared by the terrain brushes |
| Sculpt strength / mode / stamp | advanced sculpting |
| Auto-adjust prefab height, Socket snap, Rotation snap, Grid snap, Align to terrain normal | how placed prefabs snap |
| Paint opacity / layer / replace | painting |
| Scatter (F9), count, radius | drop a disc of the armed prefab |
| Fill region (Home), spacing, dither, max slope, algorithm, noise | fill an area (click corner A, then B) with the armed prefab |
| Save sel -&gt; .prefab (Insert) | custom prefab |

<a name="win-minimap"></a>

## Mini map and monument markers

<b>View</b> ▸ <b>Mini Map</b>

A live map of the whole island in a window of its own: click to jump, click a monument to fly to it. Place monument markers to name places on the in-game map.

1. The <b>Mini Map</b> window starts in the bottom right corner. Drag its title bar to move it (also onto another monitor, see <a href="windows.md#win-monitors">Windows on other monitors</a>) and drag an edge or corner to resize it: the map grows with the window. Its position and size are remembered.
2. ✕ closes it; <b>View ▸ Mini Map</b> (or <b>Preferences ▸ General ▸ Mini map</b>) opens it again.
3. Click the mini map to jump there; click a monument icon or a blue marker diamond to select and focus it.
4. <b>Labels</b> switches the monument labels in the 3-D view.
5. To add a map marker: search <i>monument&#95;marker</i> in the library and place it. It shows as a blue pin with its name.
6. With the marker selected, type its name in the inspector's <b>Marker name</b> row and press <b>Set</b>; the game shows that name on its map.
7. Style the name the way the game does: <i>&lt;size=20&gt;</i> sets the font size (the game's normal size is 14), <i>&lt;color=red&gt;</i> or <i>&lt;color=&#35;ffcc00&gt;</i> the colour, <i>&lt;b&gt;</i> bold and <i>&lt;i&gt;</i> italic. Close a style with <i>&lt;/size&gt;</i>, <i>&lt;/color&gt;</i>, <i>&lt;/b&gt;</i> or <i>&lt;/i&gt;</i> (an open one runs to the end of the name); <i>&lt;br&gt;</i> starts a new line. Example: <i>&lt;size=20&gt;&lt;color=yellow&gt;Gold&lt;/color&gt;&lt;/size&gt; Bay</i>. Anything else in angle brackets stays in the name as typed.

> **Tip:** The pin, the monument labels, the mini map and the Render Map image show the styled name; lists, tooltips and the camera target list show the plain text.

> **Tip:** Hide the names above the pins with <b>View ▸ Overlays ▸ Monument Marker Names</b>.

<img src="../help/img/minimap.webp" alt="The Mini Map window: drag the title bar to move it, the corner to resize it, ✕ to close it">

<sub>The Mini Map window: drag the title bar to move it, the corner to resize it, ✕ to close it</sub>

---

← [Selecting and moving prefabs](selection.md) · [How-to contents](README.md) · [Preferences](preferences.md) →
