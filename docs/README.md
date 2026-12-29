<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

# Rust Build how-to

The same pages are built into the editor: press <kbd>Shift</kbd>+<kbd>F1</kbd>, no internet needed.

## Overview

<a href="features.md"><b>Full Feature List</b></a>

## Start here

<details><summary><a href="getting-started.md"><b>Getting started</b></a></summary>

- [Download](getting-started.md#download)
- [First run](getting-started.md#first-run)
- [Load Height Map](getting-started.md#start-heightmap)
- [Open .dem / .sav](getting-started.md#start-open)
- [Monument Breaker](getting-started.md#start-monument)
- [Custom Prefab Editor](getting-started.md#start-cpe)
- [CopyPaste Editor](getting-started.md#start-copypaste)
- [Skin Editor (items)](getting-started.md#start-skins)
- [RustBuildData folder](getting-started.md#data-folder)
- [Report a bug](getting-started.md#report-bug)
- [Graphics &amp; first start](getting-started.md#graphics-first)

</details>

<details><summary><a href="whats-new.md"><b>What's new</b></a></summary>

- [New in version 1.0.4](whats-new.md#new-latest)

</details>

<details><summary><a href="tour.md"><b>The editor at a glance</b></a></summary>

- [Screen layout](tour.md#screen-layout)
- [Progress &amp; loading](tour.md#progress)
- [Flying the camera](tour.md#camera)
- [Keyboard shortcuts](tour.md#shortcuts)

</details>

## Menus

<details><summary><a href="menu-file.md"><b>File menu</b></a></summary>

- [New Map](menu-file.md#file-new)
- [Open, Recent Files, Reload](menu-file.md#file-open)
- [Demo Player](menu-file.md#file-demo)
- [Relay Server](menu-file.md#file-relay)
- [Save, Save As, Verify Map](menu-file.md#file-save)
- [Map Password](menu-file.md#file-password)
- [Autosave](menu-file.md#file-autosave)

</details>

<details><summary><a href="menu-serversave.md"><b>File ▸ Server Save</b></a></summary>

- [Open a server save](menu-serversave.md#sav-open)
- [Inspect and edit save entities](menu-serversave.md#sav-edit)
- [Check the save against the map](menu-serversave.md#sav-check)
- [Wipe or reset a server save](menu-serversave.md#sav-wipe)
- [Regenerate the world, keep the players](menu-serversave.md#sav-regen)

</details>

<details><summary><a href="menu-import.md"><b>File ▸ Import</b></a></summary>

- [Import Heightmap (PNG / JPG)](menu-import.md#imp-heightmap)
- [Terrain Layers (PNG) and Terrain Data (.redata)](menu-import.md#imp-layers)
- [World Creator (XML)](menu-import.md#imp-worldcreator)
- [Custom Prefab (.prefab)](menu-import.md#imp-customprefab)
- [CopyPaste Building (.json)](menu-import.md#imp-copypaste)

</details>

<details><summary><a href="menu-export.md"><b>File ▸ Export</b></a></summary>

- [Heightmap and Map Image (PNG)](menu-export.md#exp-heightmap)
- [Render Map](menu-export.md#exp-render)
- [Web View (3D HTML)](menu-export.md#exp-webview)
- [Web View of Selection (3D HTML)](menu-export.md#exp-webprefab)
- [Web View of Player Bases (3D HTML)](menu-export.md#exp-webbase)
- [Web View of Demo (3D HTML)](menu-export.md#exp-webdemo)
- [3D Model of Selection (.obj)](menu-export.md#exp-obj)
- [Selection to CopyPaste (.json)](menu-export.md#exp-copypaste)

</details>

<details><summary><a href="menu-edit.md"><b>Edit menu</b></a></summary>

- [Undo, Redo, Undo History](menu-edit.md#edit-undo)
- [Cut, Copy, Paste, Duplicate, Delete](menu-edit.md#edit-clipboard)
- [Select submenu and Selection Tools](menu-edit.md#edit-select)
- [Transform submenu](menu-edit.md#edit-transform)
- [Groups](menu-edit.md#edit-group)
- [Find](menu-edit.md#edit-find)
- [Hide and Lock](menu-edit.md#edit-hide)

</details>

<details><summary><a href="menu-view.md"><b>View menu</b></a></summary>

- [Show Paths, Gizmos…](menu-view.md#view-toggles)
- [Prefab sockets](menu-view.md#view-sockets)
- [Prevent Building, Safe Zones, Other Trigger Volumes](menu-view.md#view-volumes)
- [Tunnels &amp; underwater](menu-view.md#view-envfx)
- [Map Grid](menu-view.md#view-grid)
- [Zip Lines (check pylons)](menu-view.md#view-zip)
- [Handles &amp; labels](menu-view.md#view-labels)
- [Effects (particles and sounds)](menu-view.md#view-effects)
- [World Origin Marker](menu-view.md#view-origin)
- [Marker &amp; spawner text](menu-view.md#view-textov)
- [Beach Spawn Areas](menu-view.md#view-beachspawn)
- [Monument Labels](menu-view.md#view-monlabels)
- [Server Spawns](menu-view.md#view-spawns)
- [Server Data](menu-view.md#view-serverdata)
- [Terrain Layer View](menu-view.md#view-layerview)
- [Prefab Visibility Filter](menu-view.md#view-visfilter)
- [Time and Weather](menu-view.md#view-time)
- [Flashlight, Info Text, Mini Map, Window Mode, Fullscreen](menu-view.md#view-flashlight)
- [High-Quality Screenshot](menu-view.md#view-hqshot)
- [Cinematic Mode](menu-view.md#view-cinema)

</details>

## Tools menu

<details><summary><a href="tools-modes.md"><b>Tools: the main modes</b></a></summary>

- [Terrain Tool](tools-modes.md#tools-terrain)
- [Terrain Painter](tools-modes.md#tools-painter)
- [Water Map](tools-modes.md#tools-watermap)
- [Terrain Sampler](tools-modes.md#tools-sampler)
- [Triggers And Colliders](tools-modes.md#tools-triggers)
- [Prefab Brush](tools-modes.md#tools-brush)
- [Building Planner](tools-modes.md#tools-planner)
- [Skins &amp; wallpaper](tools-modes.md#tools-bskins)
- [Boat Building Planner](tools-modes.md#tools-boatplanner)
- [Play Mode (walk the map)](tools-modes.md#tools-play)
- [Play: items &amp; spawns](tools-modes.md#tools-play-items)
- [Play: test IO](tools-modes.md#tools-play-io)
- [Play: computer stations](tools-modes.md#tools-play-cctv)

</details>

<details><summary><a href="tools-terrain-sub.md"><b>Tools ▸ Terrain</b></a></summary>

- [Auto-Texture Terrain and Auto-Texture Brush](tools-terrain-sub.md#tt-autotex)
- [Custom Topology Layers](tools-terrain-sub.md#tt-customtopo)
- [Fit Terrain to Selected Prefab](tools-terrain-sub.md#tt-fit)
- [Apply Prefab Terrain, on placement, and the ghost](tools-terrain-sub.md#tt-prefabterrain)

</details>

<details><summary><a href="tools-prefabs-sub.md"><b>Tools ▸ Prefabs</b></a></summary>

- [Replace Prefabs](tools-prefabs-sub.md#tp-replace)
- [Remove Duplicates](tools-prefabs-sub.md#tp-dupes)
- [Break Prefab into Parts](tools-prefabs-sub.md#tools-break)
- [Generate Text Prefab](tools-prefabs-sub.md#tp-text)
- [Create Prefabs from PNG](tools-prefabs-sub.md#tp-png)
- [Wire / Stretch](tools-prefabs-sub.md#tp-wire)
- [Create Custom Prefab (copy an area)](tools-prefabs-sub.md#tp-capture)
- [Custom prefabs (save the selection)](tools-prefabs-sub.md#tp-custom)
- [Online Custom Prefabs](tools-prefabs-sub.md#tp-online)
- [Find Buried / Floating Prefabs](tools-prefabs-sub.md#tp-buried)
- [Ground Floating Rocks](tools-prefabs-sub.md#tp-floatrocks)
- [Prefabs Near Camera](tools-prefabs-sub.md#tp-nearby)
- [Prefab Test Grid](tools-prefabs-sub.md#tp-grid)

</details>

<details><summary><a href="tools-entities-sub.md"><b>Tools ▸ Entities</b></a></summary>

- [Entities Overview](tools-entities-sub.md#te-overview)
- [NPC spawners, vehicles and animals](tools-entities-sub.md#te-npc)
- [IO entities and wiring](tools-entities-sub.md#te-io)
- [Circuit Simulator](tools-entities-sub.md#te-circuit)
- [Door locks](tools-entities-sub.md#te-locks)
- [Teleport doors](tools-entities-sub.md#te-tpdoor)
- [AI zones](tools-entities-sub.md#te-aizones)
- [Mission Creator](tools-entities-sub.md#te-missions)
- [Scene Creator](tools-entities-sub.md#te-scenes)
- [Dig loot areas](tools-entities-sub.md#te-dig)
- [Spray decals](tools-entities-sub.md#te-sprays)
- [Skin Creator](tools-entities-sub.md#tools-skineditor)
- [Tattoo Editor](tools-entities-sub.md#tools-tattoo)
- [Boombox stations](tools-entities-sub.md#te-boombox)
- [Loot and vending profiles](tools-entities-sub.md#te-vending)
- [Entity Data (signs, skins)](tools-entities-sub.md#te-data)
- [Server settings](tools-entities-sub.md#te-serverset)
- [Spawn loadout](tools-entities-sub.md#te-loadout)
- [Server plugin](tools-entities-sub.md#te-plugin)

</details>

<details><summary><a href="tools-paths-sub.md"><b>Path Tools, Train Tunnels</b></a></summary>

- [Path Tools window](tools-paths-sub.md#tpath-tools)
- [CH47 route](tools-paths-sub.md#tpath-ch47)
- [Crate events](tools-paths-sub.md#tpath-crateevent)
- [NPC patrols](tools-paths-sub.md#tpath-npc)
- [Cargo stops](tools-paths-sub.md#tpath-cargo-adv)
- [Trails (dirt paths)](tools-paths-sub.md#tpath-trails)
- [Rivers like the generator](tools-paths-sub.md#tpath-river)
- [Join rails: Snap to nearest rail node](tools-paths-sub.md#tpath-railsnap)
- [Train Tunnels](tools-paths-sub.md#tpath-tunnels)

</details>

<details><summary><a href="tools-map-sub.md"><b>Tools ▸ Map</b></a></summary>

- [Resize Map](tools-map-sub.md#tm-resize)
- [Crop Map](tools-map-sub.md#tm-crop)
- [Map Size (fix the size value)](tools-map-sub.md#tm-size)
- [Rotate Map 90°](tools-map-sub.md#tm-rotate)
- [Raise / Lower Whole Map](tools-map-sub.md#tm-shift)
- [Merge Map](tools-map-sub.md#tm-merge)
- [Map Statistics and Go To Coordinate](tools-map-sub.md#tm-stats)
- [Tropical map](tools-map-sub.md#tm-tropical)
- [Spawn populations](tools-map-sub.md#tm-spawnpop)
- [Map Data](tools-map-sub.md#tm-data)

</details>

<details><summary><a href="tools-gen-sub.md"><b>Tools ▸ Generation</b></a></summary>

- [New Procedural Map](tools-gen-sub.md#gen-procedural)
- [Step by Step](tools-gen-sub.md#gen-stepbystep)
- [Multi Island and Don't double up monuments](tools-gen-sub.md#gen-multi)
- [Custom Prefabs (procedural)](tools-gen-sub.md#gen-custom)
- [Final Check](tools-gen-sub.md#gen-final)
- [Double Check Work](tools-gen-sub.md#gen-double)
- [Fix moved monument origins](tools-gen-sub.md#gen-moved)
- [Rerun Generation Steps](tools-gen-sub.md#gen-manager)
- [Dungeon Generator](tools-gen-sub.md#gen-dungeon)
- [Cave Generator](tools-gen-sub.md#gen-cave)
- [Road Tunnel Generator](tools-gen-sub.md#gen-roadtunnel)
- [Rebuild Underground Rail Network](tools-gen-sub.md#gen-undergroundrail)
- [Island Link](tools-gen-sub.md#gen-islandlink)
- [Underwater Lab Generator](tools-gen-sub.md#gen-uwlab)
- [Iceberg Build Rooms](tools-gen-sub.md#gen-icerooms)
- [Procedural Terrain (noise)](tools-gen-sub.md#gen-noise)

</details>

<details><summary><a href="tools-util-sub.md"><b>Tools ▸ Utilities</b></a></summary>

- [Compare Bundles](tools-util-sub.md#tu-compare)
- [Effects Tester](tools-util-sub.md#tu-fx)
- [OBJ Editor](tools-util-sub.md#tu-objedit)
- [Bundle Explorer](tools-util-sub.md#tu-bundles)
- [Prefab ID History](tools-util-sub.md#tu-pid)

</details>

<details><summary><a href="menu-coop.md"><b>File ▸ Co-op</b></a></summary>

- [Host a session](menu-coop.md#coop-host)
- [Join a session](menu-coop.md#coop-join)
- [Public servers, the server browser and favorites](menu-coop.md#coop-public)
- [Roles: host, editors and viewers](menu-coop.md#coop-roles)
- [Session panel, chat and what syncs](menu-coop.md#coop-panel)
- [Admin tools: teleport, go to, kick and ban](menu-coop.md#coop-admin)
- [Zones: where players may edit or go](menu-coop.md#coop-zones)
- [Private messages](menu-coop.md#coop-dm)
- [Play mode together (PvP)](menu-coop.md#coop-play)
- [Voice chat](menu-coop.md#coop-voice)
- [Simulations &amp; spawns together](menu-coop.md#coop-world)
- [Sessions with many players](menu-coop.md#coop-many)

</details>

<details><summary><a href="tools-sim.md"><b>Tools ▸ Simulations</b></a></summary>

- [Cargo Ship Test](tools-sim.md#sim-cargo)
- [CH47 assault](tools-sim.md#sim-ch47)
- [CH47 route / crate event run](tools-sim.md#sim-ch47route)
- [APC (Bradley) Test](tools-sim.md#sim-apc)
- [Train Test](tools-sim.md#sim-train)
- [Road Bradley](tools-sim.md#sim-roadbradley)

</details>

<details><summary><a href="menu-help.md"><b>Help</b></a></summary>

- [About, bug reports and third-party notices](menu-help.md#help-about)
- [How To](menu-help.md#help-howto)
- [Check for Updates](menu-help.md#help-update)
- [Upload Map](menu-help.md#help-upload)
- [Clear All Data and Settings](menu-help.md#help-clear)
- [Console](menu-help.md#help-console)

</details>

## Toolbar &amp; windows

<details><summary><a href="toolbar.md"><b>Toolbar</b></a></summary>

- [Toolbar buttons](toolbar.md#tb-buttons)

</details>

<details><summary><a href="selection.md"><b>Selecting and moving prefabs</b></a></summary>

- [Click, Ctrl+click, Alt+click, middle-click](selection.md#sel-click)
- [Selection boxes &amp; outline](selection.md#sel-look)
- [Box selection and the filter window](selection.md#sel-box)
- [Transform gizmo](selection.md#sel-gizmo)

</details>

<details><summary><a href="windows.md"><b>Main windows</b></a></summary>

- [Windows on other monitors](windows.md#win-monitors)
- [Roll up windows](windows.md#win-rollup)
- [Prefab Library](windows.md#win-library)
- [Imported 3D models](windows.md#win-models)
- [Scene Hierarchy](windows.md#win-hierarchy)
- [Inspector](windows.md#win-inspector)
- [Brush Options (advanced)](windows.md#win-brushopts)
- [Mini map and monument markers](windows.md#win-minimap)

</details>

<details><summary><a href="preferences.md"><b>Preferences</b></a></summary>

- [General](preferences.md#prefs-general)
- [Keybindings](preferences.md#prefs-keys)
- [Camera &amp; Controls](preferences.md#prefs-camera)
- [Graphics](preferences.md#prefs-graphics)
- [Benchmark](preferences.md#benchmark)
- [Editing, Folders, Co-op…](preferences.md#prefs-editing)
- [Appearance](preferences.md#prefs-appearance)
- [Recording](preferences.md#prefs-recording)

</details>

## AI assistant

<details><summary><a href="ai-assistant.md"><b>Build maps with an AI assistant</b></a></summary>

- [What it is](ai-assistant.md#ai-what)
- [What it can build: towns and cities](ai-assistant.md#ai-example)
- [Switch it on](ai-assistant.md#ai-enable)
- [Connect an assistant](ai-assistant.md#ai-other)
- [Assistant on another computer](ai-assistant.md#ai-remote)
- [Safety](ai-assistant.md#ai-safety)
- [Example requests](ai-assistant.md#ai-prompts)
- [Troubleshooting](ai-assistant.md#ai-troubleshooting)

</details>

## Remote Control

<details><summary><a href="remote-control.md"><b>Use the editor from your phone, tablet or another PC</b></a></summary>

- [Turn it on](remote-control.md#remote-enable)
- [Connect from a phone or tablet](remote-control.md#remote-phone)
- [Connect from another computer](remote-control.md#remote-pc)
- [Encrypted connection (HTTPS)](remote-control.md#remote-https)
- [Safety](remote-control.md#remote-safety)
- [Troubleshooting](remote-control.md#remote-troubleshooting)

</details>

## Command line

<details><summary><a href="cli.md"><b>Command line jobs (scripts and bots)</b></a></summary>

- [Run a job](cli.md#cli-run)
- [Job types](cli.md#cli-types)
- [Job file](cli.md#cli-format)
- [Progress and results](cli.md#cli-progress)
- [Job Editor](cli.md#cli-editor)

</details>

## Other platforms

<details><summary><a href="platforms.md"><b>Linux, ARM and Android</b></a></summary>

- [Linux](platforms.md#plat-linux)
- [Windows on ARM (64-bit)](platforms.md#plat-winarm)
- [Linux ARM64](platforms.md#plat-linuxarm)
- [Android (arm64)](platforms.md#plat-android)

</details>

## Help

<details><summary><a href="troubleshooting.md"><b>Troubleshooting</b></a></summary>

- [Common problems](troubleshooting.md#ts-common)

</details>

<details><summary><a href="about.md"><b>About Rust Build</b></a></summary>

- [Credits](about.md#about-credits)

</details>
