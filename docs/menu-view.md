<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Edit menu](menu-edit.md) · [How-to contents](README.md) · [Tools: the main modes](tools-modes.md) →

# View menu

What is drawn: prefabs, paths, water, helper volumes and overlays, the windows, light and weather.

- [Show Paths, Gizmos…](#view-toggles)
- [Prefab sockets](#view-sockets)
- [Prevent Building, Safe Zones, Other Trigger Volumes](#view-volumes)
- [Tunnels &amp; underwater](#view-envfx)
- [Map Grid](#view-grid)
- [Zip Lines (check pylons)](#view-zip)
- [Handles &amp; labels](#view-labels)
- [Effects (particles and sounds)](#view-effects)
- [World Origin Marker](#view-origin)
- [Marker &amp; spawner text](#view-textov)
- [Beach Spawn Areas](#view-beachspawn)
- [Monument Labels](#view-monlabels)
- [Server Spawns](#view-spawns)
- [Server Data](#view-serverdata)
- [Terrain Layer View](#view-layerview)
- [Prefab Visibility Filter](#view-visfilter)
- [Time and Weather](#view-time)
- [Flashlight, Info Text, Mini Map, Window Mode, Fullscreen](#view-flashlight)
- [High-Quality Screenshot](#view-hqshot)
- [Cinematic Mode](#view-cinema)

<a name="view-toggles"></a>

## Show Prefabs, Paths, Powerline Paths, Sockets, Water, Volumes, Gizmos, Hide Trigger Prefabs, Game View Distances, Selection Outlines, Keep Gizmo Centered

<b>View</b> &nbsp; <kbd>V</kbd>

Hide whole kinds of objects while you work (nothing is deleted), and show the building sockets.

1. <b>Show Paths</b> <kbd>V</kbd> hides roads, rivers, rails and power lines.
2. <b>Show Powerline Paths (yellow)</b>: untick it to hide only the flat yellow power line paths that run between monuments and powerline platforms, and keep seeing roads, rails and rivers. The poles and wires stay.
3. <b>Show Sockets</b> shows the joining points of rail pieces, sewer tunnels, underwater lab modules and train tunnel pieces (drag one onto another to join them, see <a href="menu-view.md#view-sockets">Prefab sockets</a>), the snap sockets of the selected building block, and the free sockets while you use the <a href="tools-modes.md#tools-planner">Building Planner</a>. It has no key by default: give it one in Preferences ▸ Keybindings.
4. <b>Show Volumes</b> draws green boxes for the colliders inside prefabs and monuments.
5. <b>Prefabs with nothing to draw</b> (prevent building and prevent movement shapes, invisible colliders, trigger and environment volumes, hurt, radiation, ladder, water and terrain triggers, spawners and other markers) are drawn as see-through shapes of their real collider size (box, sphere, capsule, ramp or cylinder) whenever Show Gizmos or Show Volumes is on, so you can see, click, box-select, move and resize them. The colour tells the kind: <b>red</b> = prevent building, <b>yellow</b> = triggers and zones, <b>blue</b> = invisible colliders, blockers and nav, <b>green</b> = spawn points and markers (hover the menu item for the legend). Prefabs without any collider keep a small grey marker with a handle. The shapes are never saved into the map, never drawn in play mode or in Render Map, and you can click through a shape you are standing inside.
6. <b>Show Gizmos (markers, handles, labels)</b>: untick it to hide every editor helper at once (grey markers, effect handles, name tags, the transform gizmo, the selection box, path node handles, IO and NPC markers), for example to watch the effects or take a clean picture.
7. <b>Hide Trigger Prefabs</b>: hides the see-through shapes of terrain triggers, water triggers, other trigger volumes and prevent-building volumes, which can cover a lot of the view, and keeps the other shapes (solid colliders, spawn points). Hidden shapes can't be clicked; the prefabs stay in the map. The setting is remembered.
8. <b>Game View Distances</b>: prefabs switch to their lower-detail models and disappear at the same distances as in the game at its highest graphics settings, so you can see what would turn invisible for players. The game measures the distance to each object's position and ignores its size: a cube scaled up to a big wall still disappears at the distance of a small cube (at most 500 m), and nothing is drawn beyond 2500 m. Untick it to go back to the editor's own distances. The setting is remembered. The lower-detail models need <b>Preferences ▸ Graphics ▸ Game LOD</b> on.
9. <b>Selection Outlines</b> draws a thin green outline and a green box around the main selected prefab, and a light-blue box around every other selected prefab (see <a href="selection.md#sel-look">How the selection is shown</a>).
10. <b>Keep Gizmo Centered</b>: the move / rotate / scale gizmo stays in the middle of the screen instead of on the selection, so you don't have to look for it when you are right next to a big monument. It still moves, turns and scales the selection (turning and scaling go round the selection's own centre).

> **Tip:** Show Sockets and Show Paths used to be toolbar buttons.

> **Tip:** A big volume (a canyon environment volume, a scaled trigger) can cover a lot of the view: untick Show Gizmos to hide every shape at once.

> **Tip:** Show Volumes only switches its own green helper boxes. Doors, hatches, vents, elevator doors and the silo lid are always drawn, whatever the setting.

<img src="../help/img/vol_shapes.webp" alt="Invisible prefabs shown at their real size: blockers and prevent movement (blue), prevent building (red), triggers (yellow)">

<sub>Invisible prefabs shown at their real size: blockers and prevent movement (blue), prevent building (red), triggers (yellow)</sub>

<img src="../help/img/fx_handles.webp" alt="Effect handles on a monument (cyan sound, orange effect, green spawn)">

<sub>Effect handles on a monument (cyan sound, orange effect, green spawn)</sub>

<img src="../help/img/fx_nogizmos.webp" alt="The same view with View ▸ Show Gizmos off">

<sub>The same view with View ▸ Show Gizmos off</sub>

<a name="view-sockets"></a>

## Prefab sockets: join rails, sewer tunnels and lab modules

<b>View</b> ▸ <b>Show Sockets</b>

Snap modular prefabs together end to end, like other map editors: rail pieces, sewer tunnel parts, underwater lab modules, tubes and legs, train tunnel cells, stairwells and entrances.

1. Tick <b>View ▸ Show Sockets</b>. A round node with a pointer appears at every joining point of the prefabs near the camera; the pointer shows which way the joint faces. The colour tells the kind: orange rail, green sewer, cyan / blue / purple underwater lab, yellow train tunnel, pink tunnel stairs.
2. Click a node on the prefab you want to move and hold the button: a rope follows the mouse. The sockets it fits light up, everything else fades.
3. Drop the rope on a lit node of another prefab. The first prefab jumps over and turns so the two pieces join exactly. <kbd>Ctrl</kbd>+<kbd>Z</kbd> puts it back.
4. If the prefab is part of the selection, the whole selection moves with it, keeping its shape; a prefab in a group takes its group along.
5. <kbd>Esc</kbd> or a right-click drops the rope without moving anything.

> **Tip:** <b>Edit ▸ Preferences ▸ Editing ▸ Prefab sockets</b>: how far from the camera nodes are shown (300 m), the most nodes drawn at once (the nearest 300) and the node size on screen.

> **Tip:** The joining points are kept in <code>prefab&#95;sockets.json</code> in the settings folder, so you can change them or add your own prefabs. <b>View ▸ Socket Options ▸ Open Socket File</b> opens it; the editor reloads it by itself when you save (or use <b>Reload Socket File</b>). Each entry lists the socket position in the prefab, its rotation (or a <code>forward</code> direction), a <code>type</code> (only the same type joins), <code>male</code> / <code>female</code>, and <code>join</code>: <i>opposite</i> (end to end) or <i>same</i> (takes the other socket's exact pose, used by the tunnel stairs).

> **Tip:** <b>Rebuild From Game Data</b> reads every socket from the game again. Entries you changed keep their edits when you set their <code>source</code> to <code>user</code>.

> **Tip:** Prefabs that aren't in the file yet are added the first time you see them with Show Sockets on.

<img src="../help/img/sockets_rope.webp" alt="Dragging the rope from a lab tube to a free hatch of a module">

<sub>Dragging the rope from a lab tube to a free hatch of a module</sub>

<img src="../help/img/sockets_rail.webp" alt="Two rail pieces joined; the free ends keep their nodes">

<sub>Two rail pieces joined; the free ends keep their nodes</sub>

<a name="view-volumes"></a>

## Prevent Building, Safe Zones, Other Trigger Volumes

<b>View</b> ▸ <b>Overlays</b>

See where players can't build, the safe zones and other triggers, from the modding volumes and the monuments themselves.

1. Tick <b>Prevent Building Volumes</b> (red), <b>Safe Zones</b> (green) or <b>Other Trigger Volumes</b> (blue).
2. The volumes follow their prefab when you move it.

<img src="../help/img/volume_views.webp" alt="Prevent-building (red) and safe-zone (green) volumes around a monument">

<sub>Prevent-building (red) and safe-zone (green) volumes around a monument</sub>

<a name="view-envfx"></a>

## Environment and underwater effects

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Environment Volume Effects · Underwater Effect</b>

The light and the view change like in the game when the camera goes into a tunnel, a building or under water.

1. <b>Environment Volume Effects (dark tunnels / buildings)</b> (on by default): inside the game's environment volumes (train tunnels, bunkers, sewers, monument buildings) the ambient light turns dark like in the game; tunnels switch the sun off. Fly into a tunnel entrance to see it.
2. <b>Underwater Effect</b> (on by default): below the sea, lakes, rivers and pools the view gets the underwater look: light fading with depth, blue-green fog, a gentle wobble and muffled sound.
3. Inside places that keep the water out (underwater labs, submarine bases) there is no underwater effect, like in the game.
4. Untick either item to switch it off (remembered).

> **Tip:** Both work in play mode too: walk into a tunnel or swim under water.

> **Tip:** Bring a light: <kbd>Ctrl</kbd>+<kbd>L</kbd> in the editor, <kbd>F</kbd> or the torch in play mode.

<img src="../help/img/env_tunnel.webp" alt="Inside a train tunnel: the game's dark tunnel light">

<sub>Inside a train tunnel: the game's dark tunnel light</sub>

<img src="../help/img/underwater.webp" alt="Underwater off the coast">

<sub>Underwater off the coast</sub>

<a name="view-grid"></a>

## Map Grid

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Map Grid</b>

Rust's map grid on the terrain with the cell names (A0, B1…), exactly as on the in-game map.

1. Tick <b>Map Grid</b>.
2. The grid cell the camera is over is also shown next to the compass (e.g. <i>Grid D7</i>).
3. Click that grid text, type a cell such as <i>A20</i> and press Enter (or <b>Go</b>): the camera flies over that cell. Cells outside the map are refused with a short message.

<img src="../help/img/map_grid.webp" alt="View ▸ Overlays ▸ Map Grid">

<sub>View ▸ Overlays ▸ Map Grid</sub>

<a name="view-zip"></a>

## Zip Lines (check pylons)

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Zip Lines (check pylons)</b>

Runs the game's own zip-line cable search for every launch point and draws the cables a server would make.

1. Tick <b>Zip Lines</b>.
2. A dark sagging cable with a green start marker and length label is a valid line; red lines and labels mark <i>zip line blocked</i> or <i>no zip target</i>.
3. Move a pylon: the cables are re-checked after a moment.

<a name="view-labels"></a>

## Handles and labels on prefabs without models

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Labels on Prefabs Without Models</b>

Prefabs that have nothing to draw (sounds, effects, spawn points, triggers) get a round handle that always keeps the same size on screen, so they are easy to see and click, and a grey name when you are within 30 m.

1. Look at the colour of the handle: <b>cyan</b> = sound, <b>orange</b> = effect (fire, smoke, steam), <b>green</b> = spawn point, <b>grey</b> = anything else.
2. Click a handle (it reacts within a few pixels, up to 160 m away) to select the prefab, then move it like any other.
3. Untick the item to hide the names; untick <b>View ▸ Show Gizmos</b> to hide the handles too.

> **Tip:** Items, pickups, NPCs and other prefabs that only showed a name before now draw a real model: an item shows its world model (or the deployed or held version), NPCs wear the matching Rust outfit, corpses show their body and vehicle spawners the vehicle they spawn.

<img src="../help/img/purple_items.webp" alt="Item prefabs with their models (rowboat, kayak, mounted gun, ballista, catapult, battering ram…); the grey marker is a prefab with nothing to draw">

<sub>Item prefabs with their models (rowboat, kayak, mounted gun, ballista, catapult, battering ram…); the grey marker is a prefab with nothing to draw</sub>

<a name="view-effects"></a>

## Effects (particles and sounds)

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Effects (particles, sound when selected)</b>

Fires, smoke, steam and other particle effects of the prefabs; the selected prefab plays its effects and looping sounds.

1. Tick <b>Effects</b> (on by default).
2. Select a prefab with effects (a campfire, a hobo barrel, a monument) to see them move and hear its looping sounds: music, machines, water, wind.

> **Tip:** Sounds are read straight from Rust's own files: nothing extra to install. Up to 24 sounds play at once, for the prefabs you selected last.

> **Tip:** Turn effects off on slow PCs; it frees everything they use.

<a name="view-origin"></a>

## World Origin Marker

<b>View</b> ▸ <b>Overlays</b> ▸ <b>World Origin Marker (red sphere at 0,0,0)</b>

A red sphere, 2 m across, at the centre of the world (0, 0, 0): the point every position on the map is measured from.

1. It is on by default; untick the item to hide it (remembered).
2. The sphere sits at sea level, so on land it is usually inside the terrain; look from below the ground or lower the terrain there to see it.

> **Tip:** The marker is only a guide: it can't be selected and is never saved in the map.

<a name="view-textov"></a>

## Marker names and NPC spawner labels

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Monument Marker Names · NPC Spawner Labels</b>

Switch off the text floating in the 3-D view: the names above monument marker pins, and the <i>NPC Spawner</i> labels with the NPC type (Scientist, Bandit…) above NPC spawners.

1. Untick <b>Monument Marker Names</b> to hide the marker names (the pins stay).
2. Untick <b>NPC Spawner Labels</b> to hide the NPC spawner labels.
3. The name tags on prefabs without models (spawn points, sounds, triggers) have their own item: <b>Labels on Prefabs Without Models</b>.

> **Tip:** All three are on by default and remembered; they are also in <b>Preferences ▸ General</b>.

<a name="view-beachspawn"></a>

## Beach Spawn Areas

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Beach Spawn Areas</b>

See where new players appear on a vanilla server. A player without a sleeping bag or bed spawns on a beach, but only on beaches the game accepts; this overlay tints them and tells you how much room there is.

The rule is the game's own: a spot on <b>mainland</b> beach that touches the <b>ocean</b> (Beach, Oceanside and Mainland topology), in monument <b>tier 0 or 1</b>, in the <b>temperate or tundra</b> biome, not on cliffs, roads, rails, rivers, lakes or swamps, and at least <b>50 m from any monument</b>. Arid, arctic and jungle beaches are never used. The game also skips a spot when a rock or building stands on it; the overlay does not check that.

Expect a small number: the ocean-side strip only overlaps the beach right at the water's edge, so on a generated map the spawn area is usually a few thousand m² in a handful of spots along the temperate and tundra coasts (for example about 5000 m² in 16 spots on a 4000 m map), which is where fresh players wake up.

<b>No spawn area at all</b> is a real problem: the server then puts new players at the centre of the map, inside the ground, where they die. Maps with steep or cliffy coasts (for example imported height maps) and maps whose coast is all arid, arctic or jungle often have none. Rust Build warns you after saving and in <a href="tools-gen-sub.md#gen-double">Double Check Work</a>, <b>Fix Spawn Areas</b> paints spawn beach (Beach, Oceanside and Mainland topology, cliff topology taken off, tier 0 or 1, and a temperate or tundra biome where the beach was arid, arctic or jungle) until the map has about as much as a generated map with the same coast, and new procedural maps do it by themselves. The <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> is the safety net: when the game still finds no beach, it gives the player a safe spot.

1. Tick <b>View ▸ Overlays ▸ Beach Spawn Areas</b>.
2. Green: new players spawn here. Every fresh spawn on the server lands somewhere in the green area.
3. Orange: beach the game does not use.
4. The legend in the corner shows the spawn area in km² and m², in how many separate spots it lies, its share of the land, the beach area, and the main reasons the orange beach is not used.
5. It updates by itself while you paint topology or biomes, move monuments or change the terrain.
6. The legend also says whether the map has enough for its length of coast. When it says <b>too little</b>, click <b>Fix Spawn Areas</b> in the legend (or <b>Tools ▸ Map ▸ Fix Beach Spawn Areas</b>): spawn beach is painted on gentle, dry shores away from monuments, spread along the coast. It is one undo step.

> **Tip:** Too little green? <b>Fix Spawn Areas</b> does it for you; or paint Beach / Oceanside topology along temperate or tundra coast, or those biomes onto a beach, with the Terrain Painter.

> **Tip:** A small spawn area crowds all new players together; a few km² spread along several coasts is more comfortable.

<img src="../help/img/beach_spawn30.webp" alt="After Fix Spawn Areas on a map with a steep coast: green spawn spots spread along both islands, the legend says it is enough">

<sub>After Fix Spawn Areas on a map with a steep coast: green spawn spots spread along both islands, the legend says it is enough</sub>

<img src="../help/img/beach_spawn26.webp" alt="Beach spawn areas on a 3000 m map: almost all beach is orange (arid, wrong tier, not next to the ocean)">

<sub>Beach spawn areas on a 3000 m map: almost all beach is orange (arid, wrong tier, not next to the ocean)</sub>

<a name="view-monlabels"></a>

## Monument Labels

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Monument Labels (click to focus)</b>

The name and distance of every monument and map marker floating over the map; click one to fly there.

1. Tick <b>Monument Labels</b> (or press <b>Labels</b> on the mini map).
2. Click a label to select the monument and focus the camera.

<img src="anim/monument_labels_focus.webp" alt="Click a monument label: the camera flies there and the monument is selected">

<sub>Click a monument label: the camera flies there and the monument is selected</sub>

<img src="../help/img/monument_labels.webp" alt="Monument labels with distances">

<sub>Monument labels with distances</sub>

<a name="view-spawns"></a>

## Server Spawns

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Server Spawns (trees, ores, loot, animals)…</b>

See what a Rust server would spawn on your map: trees, bushes, ore nodes, collectables, logs, loot and junk piles, animals and vehicles.

1. Open the window and tick the categories you want.
2. Set <b>Density</b> and <b>Draw distance</b> (the graphics preset caps the totals on slow PCs).
3. Click <b>Generate</b>. The spawns appear in the background, like a server's first fill.
4. Change the <b>Seed</b> for another layout; <b>Show</b> hides them without clearing.
5. <b>CLEAR</b> (or View ▸ Overlays ▸ Clear Server Spawns) frees everything.

> **Tip:** Spawns are view-only: they can't be selected and are never saved in the map.

> **Tip:** Crabs walk the beaches and jellyfish float in the sea as small swarms, like in the game.

> **Tip:** In a co-op session everyone sees the host's spawns; the <b>Co-op</b> row sets who may generate them and the respawn time (see <a href="menu-coop.md#coop-world">Simulations and Server Spawns together</a>).

<img src="anim/server_spawns.webp" alt="Server Spawns filling a map">

<sub>Server Spawns filling a map</sub>

<img src="../help/img/server_spawns.webp" alt="The Server Spawns window">

<sub>The Server Spawns window</sub>

<a name="view-serverdata"></a>

## Server occlusion, nav mesh and ocean patrol files

<b>View</b> ▸ <b>Server Data</b> ▸ <b>Load Occlusion File…</b>

A Rust server writes two helper files for your map. The <b>occlusion grid</b> decides which players it sends to each other: when terrain or a big rock is between two players, the server does not tell either client where the other one is. The <b>nav mesh</b> is where scientists and animals can walk. Newer servers also save the <b>ocean patrol</b> route, the loop the cargo ship sails around the island. <b>View ▸ Server Data</b> opens these files and draws them over your map, so you can see where players are hidden, where the AI can go and where the cargo ship will sail.

1. Copy the files from the server folder (<code>server/&lt;identity&gt;/</code>), next to the map: the occlusion grid is <code>&lt;map name&gt;&#95;occlusion&#95;3.dat</code>, the nav mesh <code>&lt;save name&gt;.navmesh</code> (it sits next to the <code>.sav</code>; the server writes it when it saves) and the ocean patrol route <code>&lt;map name&gt;&#95;oceanpatrol&#95;1.dat</code>. Keep them in the same folder as your map file.
2. Open the map, then <b>View ▸ Server Data ▸ Load Occlusion File…</b>. The file that belongs to the open map is already picked when it lies next to the map: just press <b>Load</b>.
3. The <b>Server Data</b> window shows the grid size and how much of the map is blocked. With <b>Blocked cells</b> the blocked 2 m cells around the camera are drawn as blocks, blue low to yellow high; purple blocks stand above the terrain surface, which means a rock counts as cover there. Change <b>Radius</b> for a bigger or faster view.
4. Tick <b>Cut voxels at height</b> to look inside (caves, tunnels), or choose <b>Height slice</b>: one layer of cells is drawn through the terrain, red where it is blocked and faint green where it is open. <b>Follow camera height</b> moves the slice with you; untick it to drag the <b>Height</b> slider.
5. <b>Can A see B?</b>: press <b>Pick A and B</b> and click two spots (ground, rock or roof). Rust Build runs the server's own test between two players standing there: the line turns green when the server would send them to each other and red when it hides them. Blocked cells on the way show in red, cells the test sees past (thin walls) in yellow. Esc cancels.
6. <b>View ▸ Server Data ▸ Load Nav Mesh File…</b> opens the <code>.navmesh</code>. The polygons of the tiles around the camera lie on the ground: <b>Colour by area</b> (walkable, door, door leaf), <b>walk flags</b> (red = switched off) or <b>tile</b>. The window lists tiles, polygons, the build settings and tiles the server had not finished.
7. <b>View ▸ Server Data ▸ Load Ocean Patrol File…</b> draws the cargo ship's loop in cyan at sea level; arrows show the order of its points and the window gives its length.

| Control | What it does |
| --- | --- |
| Players closer than about 50 m | always visible: the server never hides players that close (25 grid cells) |
| Heights | the grid covers world heights from −100 m to +99 m: players higher up (mountain tops, sky bases) are never hidden |
| Buildings | only terrain and large rocks block; walls, monuments and bases do not |
| Another map | opening another map unloads the server data; a file for another map size is refused with a message |

> **Tip:** Both files are view only: Rust Build never changes or saves them.

> **Tip:** No nav mesh yet? Start the server with the map once and let it save (<code>server.save</code>): the <code>.navmesh</code> appears next to the save. The occlusion grid is written when the server first starts with the map.

> **Tip:** The nav mesh view keeps memory low by drawing only the tiles within <b>Radius</b> of the camera; lower it on slow PCs.

> **Note:** The server rebuilds both files when the map changes, so load files made from the same version of the map you have open.

<img src="../help/img/serverdata_probe.webp" alt="Can A see B? The server hides these two players: a hill is in the way">

<sub>Can A see B? The server hides these two players: a hill is in the way</sub>

<img src="../help/img/serverdata_voxels.webp" alt="Blocked cells around the camera (purple: rocks)">

<sub>Blocked cells around the camera (purple: rocks)</sub>

<img src="../help/img/serverdata_navmesh.webp" alt="A real server nav mesh with holes at the rocks, and the ocean patrol route at sea">

<sub>A real server nav mesh with holes at the rocks, and the ocean patrol route at sea</sub>

<a name="view-layerview"></a>

## Terrain Layer View

<b>View</b> ▸ <b>Overlays</b> ▸ <b>Terrain Layer View (cycle)</b>

Show the raw splat, biome, alpha, topology or custom topology layer on the terrain.

1. Click the item repeatedly: Off → Splat → Biome → Alpha → Topology → Custom Topology → Off (layers the map doesn't have are skipped).

<img src="../help/img/layer_view.webp" alt="Terrain Layer View showing the biome layer">

<sub>Terrain Layer View showing the biome layer</sub>

<a name="view-visfilter"></a>

## Prefab Visibility Filter

<b>View</b> ▸ <b>Prefab Visibility Filter…</b>

Hide every prefab whose path contains a word (view only, still saved).

1. Type a word (e.g. <i>rock</i>) and click <b>Hide</b>, or click a quick button (mountain, rock, decor, tools, monument, rubble).
2. <b>Show all</b> brings them back.

<a name="view-time"></a>

## Time and Weather

<b>View</b> ▸ <b>Time / Weather…</b> &nbsp; <kbd>,</kbd> / <kbd>.</kbd> / <kbd>M</kbd>

Change the time of day, the date (season) and the weather to check your map in every light.

1. Drag the hour slider, or press <kbd>,</kbd> / <kbd>.</kbd> for − / + half an hour.
2. Tick <b>Progress time</b> (or press CapsLock) to let the day run.
3. Type a <b>Day / Mo / Yr</b> and press Enter: the noon sun is higher in summer and lower in winter.
4. Choose the <b>Weather</b>: Clear, Overcast, Storm, Dust, Fog, Rain (<kbd>M</kbd> cycles).

> **Tip:** <kbd>N</kbd> = night, <kbd>B</kbd> = noon, <kbd>H</kbd> = golden hour (when nothing is selected).

<img src="anim/time_of_day.webp" alt="A day passing over a monument">

<sub>A day passing over a monument</sub>

<a name="view-flashlight"></a>

## Flashlight, Info Text, Mini Map, Window Mode, Fullscreen

<b>View</b> &nbsp; <kbd>Ctrl</kbd>+<kbd>L</kbd> / <kbd>Alt</kbd>+<kbd>Enter</kbd>

A strong light on the camera for dark interiors and night, and the on-screen helpers.

1. <kbd>Ctrl</kbd>+<kbd>L</kbd> switches the flashlight (300 m reach). Play mode has its own flashlight, see <a href="tools-modes.md#tools-play-items">Play mode items</a>.
2. <b>Info Text</b> hides the key hints; <b>Mini Map</b> shows or hides the <a href="windows.md#win-minimap">Mini Map window</a> (remembered).
3. <b>Window Mode</b>: <b>Windowed</b> (the system frame), <b>Borderless Windowed</b> (no system frame: Rust Build's own title bar — drag the empty part of the menu bar to move, double-click it or □ to fill the screen with the taskbar still visible, drag the window edges to resize, – □ ✕ at the top right) or <b>Fullscreen</b>. The choice is remembered.
4. <b>Fullscreen</b> <kbd>Alt</kbd>+<kbd>Enter</kbd> switches to full screen and back to the mode you were in.

<img src="../help/img/flashlight.webp" alt="Flashlight at night inside a monument">

<sub>Flashlight at night inside a monument</sub>

<a name="view-hqshot"></a>

## High-Quality Screenshot

<b>View</b> ▸ <b>High-Quality Screenshot…</b>

One picture at the best quality your PC can make, whatever your normal graphics settings are.

1. Frame the view.
2. Choose <b>High-Quality Screenshot…</b>: for one frame the editor switches to Ultra with supersampling, 4× MSAA, full view distance and full detail, and hides the interface.
3. Choose where to save the PNG (default: Pictures, <code>RustBuild&#95;&lt;map&gt;&#95;&lt;date&gt;.png</code>). Your settings come back immediately.

<a name="view-cinema"></a>

## Cinematic Mode: camera paths and MP4 videos

<b>View</b> ▸ <b>Cinematic Mode…</b> &nbsp; <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>C</kbd>

Make a fly-through video of your map: place camera nodes in the air, pick a look (sunset, storm, fog, night…), preview it, and record it to an MP4 at a fixed frame rate, so the video is smooth even on a slow PC.

1. Open <b>View ▸ Cinematic Mode…</b> (<kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>C</kbd>). Paths are saved inside the map; <b>New</b>, <b>Duplicate</b> and <b>Delete</b> manage them, <b>Name</b> renames one.
2. <b>Path</b> tab: pick a <b>Target</b> (a monument or custom prefab from the list, or <b>Use Selected Prefab</b>); the camera looks at its centre. <b>Fly There</b> takes you to it.
3. Fly the camera to a spot and press <b>Add Node at Camera</b>; repeat. Nodes float in the air with a 3-D line between them: click a node in the view and drag it or its arrows to move it (<kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes). <b>Orbit Shot</b> makes a ring of 8 nodes around the target.
4. With a node selected set its <b>Pause</b>, <b>FOV</b> and <b>Action / look</b>: look at the target, at a picked point (<b>Pick Look Point…</b>), along the path, or keep the node's own direction; <i>Turn during the pause</i> turns the camera while it waits.
5. Under <b>Camera</b> set the speed, field of view, roll, banking into turns, orbit, ease in / out and <i>Closed loop</i>.
6. <b>Look</b> tab: choose a preset or set time of day, sky, clouds, fog, rain or snow, lightning and colour grading.
7. <b>Show</b> tab: tick what appears while playing and in the video (loot, crates, vehicles, effects, server spawns, paths, water, monument names, map grid…). Editor windows are never in the video.
8. Press <b>▶ Preview</b>: <kbd>Space</kbd> pauses, <kbd>Esc</kbd> stops. When it looks right open the <b>Video</b> tab and press <b>● Record Video…</b>, then choose where to save the MP4.

| Control | What it does |
| --- | --- |
| Look presets | Clear Day, Bright Noon, Golden Hour, Sunset, Dawn, Dusk (blue hour), Moonlit Night, Overcast, Raining, Storm, Foggy Morning, Dusty Desert, Snowfall, Dramatic |
| Save as | MP4 video, animated GIF or animated WebP (WebP is much smaller than GIF and plays in every current browser) |
| Resolution | 720p, 1080p, 1440p, 4K, vertical 1080 × 1920, square 1080 × 1080 or a custom size |
| Frame rate | 10, 12, 15, 20 (for GIF / WebP), 24, 25, 30, 50 or 60 fps |
| Codec | H.264 (plays everywhere) or H.265 / HEVC (smaller files) |
| Rate control | Constant quality (CRF, 18 is visually lossless) or a target bitrate |
| Frames on disk | PNG (lossless) or JPEG |
| Maximum graphics while playing | records with the High-Quality Screenshot settings |
| Encoder… | opens Preferences ▸ Recording (see <a href="preferences.md#prefs-recording">Recording</a>) |
| GIF / WebP: Width | the animation is scaled to this width; the biggest effect on the size |
| Lossy (motion) | changes smaller than this count as no change, so only what moves is stored again |
| GIF colours, GIF dither, GIF lossy | colours per frame (own palette each frame); ordered dither (steady, packs well) or Floyd–Steinberg; lossy LZW like gifsicle --lossy (30–60 saves a third or more) |
| WebP quality, WebP mode, WebP key frame | lossy quality; lossy, lossless or the smaller of both per frame; a whole frame every N frames |
| Estimate size | renders sample frames along the path at the output size and encodes them with these settings: the size of the whole animation, and how long it can be to stay under 5 MB |
| Recordings | frames waiting for a video: <b>Encode / Retry…</b>, <b>Export Frames…</b>, <b>Open Folder</b>, <b>Delete</b> |

> **Tip:** Recording writes every frame to disk first and then encodes the MP4. If the encoder fails, you cancel the save dialog or the editor is closed while recording, the frames stay in <b>Recordings</b> and you can encode them again later.

> **Tip:** Recording at high resolution with maximum graphics is slow on small PCs, but the video still plays smoothly at the chosen frame rate.

> **Tip:** Foliage does not move in the wind; everything else (clouds, water, rain, effects) plays.

<img src="../help/img/cinema.webp" alt="The Cinematic Mode window with a camera path">

<sub>The Cinematic Mode window with a camera path</sub>

<img src="../help/img/cinema_look.webp" alt="Preview with the Golden Hour look">

<sub>Preview with the Golden Hour look</sub>

---

← [Edit menu](menu-edit.md) · [How-to contents](README.md) · [Tools: the main modes](tools-modes.md) →
