<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Linux, ARM and Android](platforms.md) · [How-to contents](README.md) · [About Rust Build](about.md) →

# Troubleshooting

<a name="ts-common"></a>

## Common problems

| Control | What it does |
| --- | --- |
| It crashes and the Windows error report names ReShade64.dll | ReShade installed for another game hooks into every Vulkan program on the PC, even when you never run it for Rust Build. Rust Build switches ReShade's Vulkan hook off by itself (it restarts once at startup). If it still crashes on the very first start, start it once with <code>RustBuildEditor.exe --rendering-driver d3d12</code> or pick Direct3D 12 in Preferences ▸ Graphics, or remove ReShade from that game with ReShade's setup. If a <code>dxgi.dll</code>, <code>d3d12.dll</code> or <code>opengl32.dll</code> sits next to RustBuildEditor.exe, delete it: that is ReShade too. |
| The window closes straight away or freezes while starting | just start Rust Build again: after a crash or a frozen start it uses the next rendering driver by itself (on Windows Direct3D 12, Vulkan, then OpenGL) and tells you which. If the window closes at once every time, start it once with <code>RustBuildEditor.exe --rendering-driver vulkan</code> (or <code>opengl3</code>) and then pick that driver in Preferences ▸ Graphics ▸ System |
| It keeps asking for the Rust folder | choose the folder that contains <code>Bundles&#92;</code> (not Bundles itself), or on a Ferrite client the folder that contains <code>data&#92;content&#92;</code> |
| Parts of monuments are missing (hatches, turrets, cranes, pump jacks, SAM sites, palm trees…) or things look wrong after updating from an older version | use <b>Help ▸ Clear All Data and Settings…</b> (also at the bottom of <b>Edit ▸ Preferences ▸ General</b>): it deletes every setting and everything Rust Build cached (game data read from the Rust files, shader caches, logs), keeps your saved maps, autosaves, presets and custom prefabs, and restarts Rust Build like a first start (see <a href="menu-help.md#help-clear">Clear All Data and Settings</a>). If Rust Build won't start: close it and delete the folder <code>%APPDATA%&#92;Godot&#92;app&#95;userdata&#92;RustBuild</code> and the <code>RustBuildData</code> folder next to <code>RustBuildEditor.exe</code>. Also check that Rust Build reads the live game's files: a notice says so when the Rust folder is the Staging Branch; change it with <b>Set Client Folder…</b> on the start screen |
| A big map crashes, turns black or shows <i>The graphics card ran out of video memory</i> | keep <b>Edit ▸ Preferences ▸ General ▸ Memory ▸ Video memory limit</b> on Auto, or set a lower value there and reload the map: Rust Build then uses smaller textures and unloads what is not drawn (see <a href="preferences.md#prefs-general">Preferences ▸ General</a>). A lower graphics preset helps too |
| Very slow on a laptop | use the Very Low or Low preset and lower the max distances; keep maps at 1000–2000 m |
| Grey cubes with names instead of models | those prefabs have nothing to draw in the game (spawn points, sounds, effects, triggers); hide them with View ▸ Overlays ▸ Labels on Prefabs Without Models |
| A small procedural map is all ocean | that is how Rust makes small maps: many seeds at 1000–1250 m have little or no land, in the game too. Use <b>Find seed with land</b> on the Map tab (see <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a>) or a bigger size |
| Rust Build uses too much memory | lower <b>Edit ▸ Preferences ▸ General ▸ Memory ▸ Max RAM</b> or click <b>Free cached memory now</b>; use a lower graphics preset and smaller maps |
| A key does nothing, or does something else | the key may have been changed: check <b>Edit ▸ Preferences ▸ Keybindings</b> (filter by the key) or click <b>Reset all to defaults</b> |
| I can't find the Sockets / Paths / Building Planner button or the Co-op menu | they moved: <b>View ▸ Show Sockets</b>, <b>View ▸ Show Paths</b>, <b>Tools ▸ Path Tools</b>, <b>Tools ▸ Building Planner</b> and <b>File ▸ Co-op</b> |
| Co-op: <i>This Rust Build version is not compatible with the host's</i> | the host and every player need the same Rust Build version: update both to the newest (Help ▸ Check for Updates…) |
| Images on signs don't show on my server | install the RustBuildHelper plugin (see <a href="tools-entities-sub.md#te-plugin">Server plugin</a>); if the map was saved again in another map editor, the images and skins were removed: save it from Rust Build again |
| Procedural generation is greyed out | the client folder must contain <code>RustClient&#95;Data&#92;Plugins&#92;x86&#95;64&#92;RustNative.dll</code> |
| Where did my save go? | Save Map writes <code>&lt;name&gt;&#95;edited.map</code> next to the file; new and generated maps live in <code>RustBuildData&#92;newmaps</code> until you use Save As |
| A game update broke my map | Tools ▸ Utilities ▸ Prefab ID History lists removed and renamed prefabs; Compare Bundles shows the differences |
| No sound | sounds play only for selected prefabs, with View ▸ Overlays ▸ Effects ticked; nothing extra needs installing. Check that Windows has an output device |
| Doors or hatches seem missing | they are always drawn; switching View ▸ Show Volumes only hides the green helper boxes. If you hid prefabs, use Edit ▸ Hide / Lock ▸ Unhide All or View ▸ Prefab Visibility Filter ▸ Show all |
| A message flashed by too quickly | open <b>Help ▸ Console</b>: it keeps every notice, warning and error (see <a href="menu-help.md#help-console">Console</a>) |
| Graphics settings don't change | on the Graphics page press <b>Apply</b> (or OK): changes wait until then |
| The editor is slow after the first start | run <b>Edit ▸ Preferences ▸ Graphics ▸ Detect &amp; tune…</b>, press Apply, or accept <b>Lower settings</b> in the Low frame rate window |
| Rust Build closed unexpectedly | the next start shows what it was doing at the time (for example <i>loading a co-op map</i>) and offers the other graphics engines: DirectX 12, Vulkan or OpenGL on Windows, Vulkan or OpenGL on Linux. Click one and Rust Build saves it and restarts with it; <b>Keep</b> stays on the current one. OpenGL works on almost every PC but is slower. You can switch any time in <b>Edit ▸ Preferences ▸ Graphics ▸ Rendering driver</b> with <b>Restart now with this driver</b>. Two copies of Rust Build open at once, a normal quit or a restart never count as a crash |
| A co-op player closes while the map loads | big maps need a lot of memory on the joining PC (a 6000 m map about 10 GB more while it loads); the player sees a notice when their PC has too little free. They should close other programs, pick a lower graphics preset, and after a crash try the other graphics engine the next start offers. You (the host) see why they left and their PC's memory and graphics engine in <code>rustbuild.log</code> |
| Logs | <code>rustbuild.log</code> next to the exe (or in %TEMP% when the folder is read-only); crashes in <code>rustbuild&#95;crash.log</code>; after Rust Build closed unexpectedly, the log of that run is kept as <code>RustBuildData/crash/last&#95;crash&#95;log.txt</code> (the crash notice's <b>Open the log folder</b> opens it) |

---

← [Linux, ARM and Android](platforms.md) · [How-to contents](README.md) · [About Rust Build](about.md) →
