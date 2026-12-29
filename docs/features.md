<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

[How-to contents](README.md) · [Getting started](getting-started.md) →

# Full Feature List

**Make a Rust map, test it the way a server runs it, and take it live on your server: everything in one editor.**

Rust's own world generator, play mode, server simulations, live co-op with voice and a server plugin that brings your map's extras to life. One download, no installer.

## What sets Rust Build apart

- <a href="tools-gen-sub.md#gen-stepbystep"><b>Rust's own world generator</b></a>: Make a complete procedural map from a size and a seed, watch it being built step by step and redo any step.
- <a href="tools-modes.md#tools-play"><b>Walk and play your map</b></a>: Rust's real colliders: climb ladders, open doors, chop trees, loot crates and test IO puzzles.
- <a href="tools-sim.md#sim-train"><b>Test before you host</b></a>: The cargo ship, the train, Bradleys and the CH47 run your map like a server, and problems get fixed for you.
- <a href="menu-coop.md#coop-voice"><b>Build together, live</b></a>: Edit one map with friends, with roles, zones, chat and voice you hear from where each player stands.
- <a href="tools-entities-sub.md#te-plugin"><b>Your extras work on your server</b></a>: Sign pictures, skins, boats, teleport doors, CH47 routes, dig loot and cargo stops come to life with one small plugin.
- <a href="menu-file.md#file-relay"><b>Run a live server from the editor</b></a>: Watch players and entities move in 3-D, use the console and chat, and edit server saves.
- <a href="remote-control.md#remote-phone"><b>Use it from your phone</b></a>: Control the editor from a phone, tablet or another PC on your network.
- <a href="platforms.md#plat-linux"><b>Runs almost anywhere</b></a>: Windows, Windows on ARM, Linux, Linux ARM64 and Android, in one portable folder.

<a name="fl-terrain"></a>

## Terrain and painting

- <a href="tools-modes.md#tools-terrain">Terrain Tool</a>: raise, lower, flatten, smooth and erode, or stamp shapes, 3D models and prefabs into the ground.
- <a href="tools-modes.md#tools-painter">Terrain Painter</a>: paint ground textures, biomes, holes and topology with brushes that land exactly under the cursor.
- <a href="tools-terrain-sub.md#tt-autotex">Auto-Texture</a>: snow on the peaks, rock on the cliffs, sand at the shore and grass on gentle land in one click.
- <a href="tools-terrain-sub.md#tt-prefabterrain">Prefab terrain</a>: run a monument's own terrain stamp exactly as the game does when it spawns it.
- <a href="tools-terrain-sub.md#tt-fit">Fit terrain to a prefab</a>: the ground meets the monument, so nothing floats or sinks.
- <a href="tools-modes.md#tools-sampler">Terrain Sampler</a>: see every value the map stores under the cursor: height, slope, water, textures, biome, topology.
- <a href="menu-view.md#view-layerview">Layer view</a>: show the raw splat, biome, alpha, topology or your own topology layer on the terrain.
- <a href="tools-terrain-sub.md#tt-customtopo">Custom topology layers</a>: extra layers of your own, saved inside the map for plugins to read.
- <a href="tools-map-sub.md#tm-tropical">Tropical map</a>: white sand, clear blue shallows, a bluer sea and brighter light, on your server too.
- <a href="tools-gen-sub.md#gen-noise">Noise terrain</a>: mountains, hills, plains, dunes and lakes from layered noise, fading into the ocean.
- <a href="tools-map-sub.md#tm-resize">Resize, rotate and merge maps</a>: with every layer, prefab and path coming along.
- <a href="tools-map-sub.md#tm-crop">Crop Map</a>: cut a smaller map from a larger one and keep the terrain, textures, topology, prefabs and paths inside the rectangle.

<img src="anim/sculpt.webp" alt="Sculpting a hill with the Terrain Tool">

<sub>Sculpting a hill with the Terrain Tool</sub>

<a name="fl-gen"></a>

## Procedural generation

- <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a>: Rust's own generator built in: terrain, biomes, monuments, roads, rails, rivers, power lines and caves, with every setting exposed.
- <a href="tools-gen-sub.md#gen-procedural">Fast creation</a>: the loading screen shows the map picture while the map is made: about half the time and a third less memory.
- <a href="tools-gen-sub.md#gen-stepbystep">Step by Step</a>: the generator pauses after each step: fly around, then go on or redo the step with other settings or another seed.
- <a href="tools-gen-sub.md#gen-procedural">Every monument</a>: at least one of every monument type, with blended flattening only where it is needed.
- <a href="tools-gen-sub.md#gen-procedural">Bridges</a>: wherever a river crosses a road or rail, a bridge from the game's own girders, high enough for boats; rail sidings across rivers are removed whole.
- <a href="tools-gen-sub.md#gen-multi">Multi Island</a>: every island gets its own ring road, rails, rivers and monuments, and no monument is doubled up.
- <a href="tools-gen-sub.md#gen-custom">Your prefabs in generated maps</a>: bases, arenas and landmarks placed in free spots or fixed ones, with a smooth blended edge.
- <a href="tools-gen-sub.md#gen-manager">Rerun Generation Steps</a>: add rivers, roads, monuments or rocks to a hand-made map, or redo the biomes.
- <a href="getting-started.md#start-heightmap">Load Height Map</a>: a finished, playable map from a height map in a few steps, with the cold side and the hardest monuments where you point them.
- <a href="tools-gen-sub.md#gen-dungeon">Dungeons and sewers</a>: huge mazes from the game's Halloween and Christmas tunnels, or a whole sewer system that stays underground.
- <a href="tools-gen-sub.md#gen-cave">Cave Generator</a>: underground cave networks with building pockets and low sinkhole entrances on dry ground; nothing is left floating.
- <a href="tools-gen-sub.md#gen-roadtunnel">Road Tunnel Generator</a>: underground roads with portals dressed in the game's rocks, even under the sea between islands.
- <a href="tools-gen-sub.md#gen-undergroundrail">Rebuild Underground Rail Network</a>: a new train tunnel network under any map, with more loops if you like and tunnels that join islands under the sea.
- <a href="tools-gen-sub.md#gen-uwlab">Underwater Lab Generator</a>: labs where you want them, with your choice of size, floors, modules, entrances, crates and NPCs.
- <a href="tools-gen-sub.md#gen-icerooms">Iceberg Build Rooms</a>: dry rooms under icebergs where players can build.
- <a href="tools-gen-sub.md#gen-islandlink">Island Link</a>: a rail under the strait and zip lines join two islands, while ships still sail over.
- <a href="tools-gen-sub.md#gen-double">Double Check Work</a>: finds and fixes floating or buried prefabs and broken terrain holes on any map.

<img src="anim/gen_every_orbit.webp" alt="A generated map with every monument type">

<sub>A generated map with every monument type</sub>

<a name="fl-prefabs"></a>

## Monuments, prefabs and building

- <a href="windows.md#win-library">Prefab Library</a>: every prefab of the game in a searchable tree with a 3-D preview: drag it onto the map.
- <a href="getting-started.md#start-monument">Monument Breaker</a>: any game monument in pieces on a new map, ready to become your own.
- <a href="tools-prefabs-sub.md#tools-break">Break into parts</a>: split a monument or group into the prefabs it is made of and edit it piece by piece.
- <a href="tools-prefabs-sub.md#tp-capture">Create Custom Prefab</a>: copy a whole area with its terrain, textures and roads and place it again anywhere.
- <a href="tools-modes.md#tools-brush">Prefab Brush</a>: paint forests, rocks and debris from a list of prefabs, each with its own settings.
- <a href="tools-modes.md#tools-triggers">Triggers And Colliders</a>: see the trigger volumes and colliders at the camera, with their shape, owner, layer and depth.
- <a href="tools-modes.md#tools-planner">Building Planner</a>: build bases block by block with Rust's own socket rules, on the ground or in the air.
- <a href="tools-modes.md#tools-bskins">Building skins and wallpaper</a>: Adobe, Brick, Brutalist, Jungle, Gingerbread, containers in 16 colours and more, put on by your server.
- <a href="tools-modes.md#tools-boatplanner">Boat Building Planner</a>: player boats built on the sea that float for real on your server.
- <a href="menu-view.md#view-sockets">Prefab sockets</a>: snap rails, sewer tunnels and underwater lab modules end to end.
- <a href="tools-prefabs-sub.md#tp-text">Text prefabs</a>: write words with Rust's sign letters and numbers.
- <a href="tools-prefabs-sub.md#tp-png">Pictures to prefabs</a>: turn a PNG into coloured cubes: logos, signs and pixel art.
- <a href="menu-edit.md#edit-group">Groups</a>: move, turn and scale many prefabs as one, saved with the map and reusable on other maps.
- <a href="menu-edit.md#edit-transform">Exact placement</a>: drop to the ground, align to the slope, snap to the grid or type exact numbers.
- <a href="tools-prefabs-sub.md#tp-replace">Replace prefabs</a>: swap prefabs for another one and keep their position, rotation and scale.

<img src="anim/library_drag.webp" alt="Dragging a monument out of the Prefab Library">

<sub>Dragging a monument out of the Prefab Library</sub>

<a name="fl-paths"></a>

## Roads, rails, rivers and tunnels

- <a href="tools-paths-sub.md#tpath-tools">Path Tools</a>: roads, rails and rivers with Rust's real meshes; trails, power lines and the cargo and APC routes too.
- <a href="tools-paths-sub.md#tpath-river">Rivers like the generator</a>: a river you draw gets a carved bed, soft banks and a wide mouth.
- <a href="tools-paths-sub.md#tpath-railsnap">Rails that join</a>: snap a rail node exactly onto the end of another rail or a train yard's track.
- <a href="tools-paths-sub.md#tpath-tunnels">Train Tunnels</a>: the underground train network on Rust's grid, with stations and shafts; pieces are chosen for you.
- <a href="tools-paths-sub.md#tpath-cargo-adv">Cargo ship stops</a>: make it stop where you want, keep it on the map in chosen areas and let it sink at the end.
- <a href="tools-paths-sub.md#tpath-ch47">CH47 route</a>: decide where the Chinook flies and where it drops its locked crates.
- <a href="tools-paths-sub.md#tpath-crateevent">Crate events</a>: your own oil rig style event anywhere: hack a crate and a CH47 brings in heavy scientists.
- <a href="tools-paths-sub.md#tpath-npc">NPC patrols</a>: draw a path and scientists walk it on your server, and attack when they see a player.
- <a href="menu-view.md#view-zip">Zip lines</a>: the game's own cable search shows the zip lines a server would make.

<img src="anim/road_tunnel_drive.webp" alt="Driving into a generated road tunnel">

<sub>Driving into a generated road tunnel</sub>

<a name="fl-entities"></a>

## Entities, IO, loot, NPCs and vehicles

- <a href="tools-entities-sub.md#te-npc">NPCs, vehicles and animals</a>: scientists and bandits, minicopters, boats, cars and horses, and respawning bears, wolves and more.
- <a href="tools-entities-sub.md#te-io">IO wiring</a>: switches, lights, timers, generators, doors and conveyors, wired and saved in the map.
- <a href="tools-entities-sub.md#te-circuit">Circuit Simulator</a>: step through a circuit forwards or back to its power source, with the power left at every step.
- <a href="tools-entities-sub.md#te-locks">Key locks and code locks</a>: on any door or box, one by one or on all of them in one go.
- <a href="tools-entities-sub.md#te-tpdoor">Teleport doors</a>: open a door or press a button and arrive at another door.
- <a href="tools-entities-sub.md#te-vending">Loot and vending profiles</a>: your own loot tables and vending machine offers.
- <a href="tools-entities-sub.md#te-dig">Dig loot areas</a>: give metal detector finds their own loot table per area.
- <a href="tools-entities-sub.md#te-aizones">AI zones</a>: draw where scientists walk, take cover and sleep.
- <a href="tools-entities-sub.md#te-missions">Mission Creator</a>: make PVE missions for Rust Royale: points on monuments, stages, checks.
- <a href="tools-entities-sub.md#te-scenes">Scene Creator</a>: make cut scenes for Rust Royale: actors, voice clips with lip sync, faces, paths, shooting, cameras.
- <a href="tools-entities-sub.md#te-boombox">Boombox stations</a>: built-in radio stations or your own stream, with or without electricity.
- <a href="tools-entities-sub.md#te-data">Sign pictures and skins</a>: pictures and animated GIFs on signs, workshop skins with their picture, and scaled entities.
- <a href="tools-entities-sub.md#tools-tattoo">Tattoo Editor</a>: paint the player's head and body with brush, eraser, PNG cover or a rotating PNG stamp, on a male or female model with its face, hair and beard.
- <a href="tools-entities-sub.md#tools-skineditor">Skin Editor</a>: turn your own pictures into sprays, wallpapers and icons, and publish them to the Steam Workshop.
- <a href="tools-entities-sub.md#te-data">Saved and recent skin IDs</a>: star a skin ID once and pick it again in every skin field, with Workshop pictures.
- <a href="tools-entities-sub.md#te-sprays">Spray decals</a>: spray the game's sprays, any Workshop spray (ID or link) or your own pictures on any surface, kept in the map.
- <a href="tools-entities-sub.md#te-serverset">Monument server settings</a>: remove a safe zone, tune a quarry, change puzzle resets or let players respawn at the Outpost.
- <a href="tools-entities-sub.md#te-overview">Entities Overview</a>: every NPC spawner, vehicle spawn and IO entity in one list.

<img src="anim/npc_patrol_draw.webp" alt="Drawing an NPC patrol">

<sub>Drawing an NPC patrol</sub>

<a name="fl-server"></a>

## For server owners and live servers

- <a href="tools-entities-sub.md#te-plugin">Server Plugin</a>: one small plugin with only the features your map uses, for the Main or Staging branch, each one switchable in its config file.
- <a href="tools-entities-sub.md#te-loadout">Player spawn loadout</a>: choose the clothes, tools, weapons and food players spawn with, workshop skins included.
- <a href="tools-map-sub.md#tm-spawnpop">Full-grown trees and spawn amounts</a>: trees that come up full-grown, and how many trees, ores and collectables the game keeps on your map.
- <a href="menu-file.md#file-relay">Relay Server</a>: run a live server without joining: players and entities in 3-D, the console, chat and the player list.
- <a href="getting-started.md#start-open">Demos and saves from the start screen</a>: open a .dem or .sav straight away: its map is found, generated or replaced by a blank one for you.
- <a href="menu-serversave.md#sav-open">Open server saves</a>: every entity of a save with its real model: bases, boxes, vehicles, sleepers, trees and ores.
- <a href="menu-serversave.md#sav-edit">Edit save entities</a>: click any entity of a save and change what is stored about it.
- <a href="menu-serversave.md#sav-wipe">Wipe or reset a save</a>: empty boxes, take guns or explosives, remove bases or sleeping bags without a fresh map.
- <a href="menu-serversave.md#sav-regen">Regenerate the world, keep the players</a>: a fresh world for the map as you edited it, while every base, sleeper and owned vehicle stays.
- <a href="menu-serversave.md#sav-check">Check a save against the map</a>: see what your map edits broke before the server starts.
- <a href="menu-view.md#view-spawns">Server Spawns</a>: see the trees, bushes, ores, loot, animals and vehicles a server would spawn.
- <a href="menu-view.md#view-beachspawn">Beach spawn areas</a>: see where new players spawn and fix maps where they would spawn in the ground.
- <a href="menu-view.md#view-serverdata">Server occlusion and nav mesh</a>: see the helper files a server makes for your map.
- <a href="menu-help.md#help-upload">Upload Map</a>: upload a map and get the download link for your server.
- <a href="menu-file.md#file-demo">Demo Player</a>: review a recorded demo like a video, from any player's point of view.

<img src="../help/img/relay_overview.webp" alt="A live server's players and entities in the Relay Server">

<sub>A live server's players and entities in the Relay Server</sub>

<a name="fl-sim"></a>

## Play mode and simulations

- <a href="tools-modes.md#tools-play">Play Mode</a>: walk your map with Rust's real colliders, in first or third person: climb, swim, open doors.
- <a href="tools-modes.md#tools-play-items">Hotbar and resources</a>: chop trees, mine ores, break barrels, open crates and pick up collectables.
- <a href="tools-modes.md#tools-play-io">Working circuits and puzzles</a>: flip switches, swipe cards and watch lights and doors react, in monuments too.
- <a href="tools-entities-sub.md#te-sprays">Spray can in play mode</a>: walk up to a wall and spray, then keep the sprays in the map or wipe them.
- <a href="tools-modes.md#tools-play-cctv">Computer stations and CCTV</a>: sit down and look through a monument's cameras.
- <a href="tools-sim.md#sim-cargo">Cargo Ship Test</a>: the cargo ship sails your path and docks at the harbors with the server's timings.
- <a href="tools-sim.md#sim-train">Train Test</a>: the train drives every rail, or Instant check tests them all at once; Auto fix clears the way.
- <a href="tools-sim.md#sim-apc">APC (Bradley) Test</a>: the Bradley drives its route and is checked against the terrain and every prefab.
- <a href="tools-sim.md#sim-roadbradley">Road Bradley</a>: see which roads the road Bradleys can patrol and what to fix.
- <a href="tools-sim.md#sim-ch47">Oil rig CH47</a>: hack the oil rig crate and watch the CH47 fly in and drop heavy scientists.
- <a href="tools-sim.md#sim-ch47route">CH47 route and crate event runs</a>: watch your own CH47 route and crate events work before you host.
- <a href="menu-view.md#view-time">Time and weather</a>: check your map at dawn, at night, in fog or in a storm.
- <a href="menu-view.md#view-envfx">Tunnel and underwater light</a>: the view changes like in the game in tunnels, buildings and under water.
- <a href="menu-view.md#view-cinema">Cinematic Mode</a>: camera paths and smooth MP4 fly-through videos of your map.

<img src="anim/sim_train_run.webp" alt="Train Test drives the game's train over the map's rails">

<sub>Train Test drives the game's train over the map's rails</sub>

<a name="fl-coop"></a>

## Co-op, voice and Remote Control

- <a href="menu-coop.md#coop-host">Live co-op editing</a>: share the open map and edit it together, every change synced as it happens.
- <a href="menu-coop.md#coop-public">Server browser</a>: public sessions anyone can join, plus your favorites: no IP addresses to swap.
- <a href="menu-coop.md#coop-roles">Roles</a>: host, editors and viewers; the host checks every change.
- <a href="menu-coop.md#coop-zones">Zones</a>: let a player edit only inside an area, or keep them inside it.
- <a href="menu-coop.md#coop-admin">Admin tools</a>: teleport, go to, kick and ban.
- <a href="menu-coop.md#coop-voice">Voice chat</a>: hear the players near you from where they stand, and see where they look.
- <a href="menu-coop.md#coop-play">Play together</a>: walk the map together in play mode and fight like on a PvP server.
- <a href="menu-coop.md#coop-world">Shared simulations</a>: everyone sees the same cargo ship, CH47 or Bradley run and the same spawns.
- <a href="menu-coop.md#coop-many">Big sessions</a>: dozens of players in one session, most of them watching.
- <a href="remote-control.md#remote-phone">Remote Control</a>: use the editor from a phone or tablet with touch controls, or from another PC's browser.
- <a href="remote-control.md#remote-https">Encrypted and password protected</a>: HTTPS and a password keep strangers out.

<a name="fl-files"></a>

## Import, export and file formats

- <a href="menu-import.md#imp-heightmap">Height maps</a>: PNG (8 / 16-bit), RAW / R16, TIFF, terrain data or a topographic colour map, as an island, raw or exactly as is, with a live preview.
- <a href="menu-import.md#imp-layers">Terrain layers</a>: edit textures, biomes and holes in an image editor, or move whole layers between maps.
- <a href="menu-import.md#imp-worldcreator">World Creator</a>: build a map from a World Creator export.
- <a href="menu-import.md#imp-copypaste">CopyPaste bases</a>: paste bases saved with the CopyPaste plugin, or save a selection for it.
- <a href="tools-prefabs-sub.md#tp-custom">Custom prefabs</a>: save and load .prefab files that other map editors read too.
- <a href="menu-export.md#exp-render">Render Map</a>: a server-style map image with monument names and a numbered grid, up to 8192 px.
- <a href="menu-export.md#exp-webview">3D Web View</a>: the whole map in 3D for your website: textured monuments, 3D roads, touch controls and an embed code.
- <a href="menu-export.md#exp-webprefab">3D monument pages</a>: a monument or custom prefab as a textured 3D page you can walk through, 1 to 20 MB.
- <a href="menu-export.md#exp-obj">3D models (.obj)</a>: a monument or custom prefab as an .obj for Blender with its textures, or a solid model for your 3D printer.
- <a href="menu-export.md#exp-webdemo">3D demo pages</a>: a demo played back on a web page: third person, first person and free look round a player.
- <a href="menu-export.md#exp-webbase">3D base pages</a>: players' bases from a server save as 3D pages you can walk through, doors and all.
- <a href="menu-export.md#exp-heightmap">Export height maps</a>: a 16-bit height PNG for other tools, or a quick picture of the map.
- <a href="menu-file.md#file-save">Verify Map</a>: check that the saved file reads back exactly.
- <a href="tools-map-sub.md#tm-data">Map Data</a>: look inside the map file and see every piece of data with its size.
- <a href="menu-file.md#file-password">Protected maps</a>: maps with a password ask for it before they open, and saving keeps it.
- <a href="tools-util-sub.md#tu-compare">Game updates</a>: compare two Rust installs and see which removed or moved prefabs your map uses.
- <a href="menu-view.md#view-hqshot">High-quality screenshots</a>: one picture at the best quality your PC can make.
- <a href="cli.md#cli-run">Command line jobs</a>: generate maps, render map pictures, wipe server saves and turn demos into videos from scripts and bots.

<img src="../help/img/heightmap_import.webp" alt="Importing a height map with a live preview">

<sub>Importing a height map with a live preview</sub>

<a name="fl-qol"></a>

## Quality of life

- <a href="getting-started.md#download">One portable folder</a>: no installer, nothing written outside the folder you put it in.
- <a href="getting-started.md#first-run">Start screen</a>: big buttons for every way to start, with the keyboard or on a touch screen.
- <a href="getting-started.md#graphics-first">Automatic graphics tuning</a>: a laptop and a gaming PC both get settings that run smoothly.
- <a href="menu-edit.md#edit-undo">Undo everything</a>: every edit, terrain stroke, generator run and import, with a history list; big steps ask before they are undone.
- <a href="menu-edit.md#edit-find">Find</a>: search every menu item, button, key and setting by name and run it from the list.
- <a href="preferences.md#prefs-keys">Change any key</a>: about 140 actions for the camera, tools, windows and play mode.
- <a href="selection.md#sel-click">Picks what you see</a>: clicks hit the visible prefab, even from inside a building, at once on big maps.
- <a href="selection.md#sel-gizmo">Transform gizmo</a>: move, rotate and scale with handles, in the game's own coordinates.
- <a href="windows.md#win-hierarchy">Scene Hierarchy</a>: every prefab type and path on the map, grouped or one by one nearest first, with entity / world prefab filters, updated as you edit.
- <a href="windows.md#win-inspector">Inspector</a>: exact transform and tools for the selection, and every part of a prefab you can click.
- <a href="windows.md#win-monitors">Windows anywhere</a>: drag tool windows onto a second monitor, or roll them up to their title bar.
- <a href="windows.md#win-minimap">Mini map and monument labels</a>: click to jump anywhere or fly straight to a monument.
- <a href="menu-view.md#view-grid">Map grid</a>: Rust's grid with the cell names, exactly as on the in-game map.
- <a href="menu-file.md#file-autosave">Autosave</a>: timestamped backups while you work.
- <a href="menu-help.md#help-update">Update check</a>: see what's new in the next version and update when you choose.
- <a href="ai-assistant.md#ai-what">AI assistant</a>: describe a map in plain words and an assistant on your PC builds it with the editor's tools.
- <a href="preferences.md#benchmark">Benchmark</a>: a repeatable test to compare PCs and settings.

<img src="anim/hierarchy_filter.webp" alt="The Scene Hierarchy filters the map's prefabs as you type">

<sub>The Scene Hierarchy filters the map's prefabs as you type</sub>

---

[How-to contents](README.md) · [Getting started](getting-started.md) →
