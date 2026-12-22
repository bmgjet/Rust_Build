<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [What's new](whats-new.md) · [How-to contents](README.md) · [File menu](menu-file.md) →

# The editor at a glance

Everything is one window: the menu bar and toolbar at the top, the 3-D view, and floating windows you can drag anywhere by their title bar and resize by any edge or corner (positions and sizes are remembered; <b>View ▸ Windows ▸ Reset All Windows</b> puts them back).

- [Screen layout](#screen-layout)
- [Progress &amp; loading](#progress)
- [Flying the camera](#camera)
- [Keyboard shortcuts](#shortcuts)

<a name="screen-layout"></a>

## Screen layout

What each part of the screen is for.

| Control | What it does |
| --- | --- |
| Menu bar | File (with the Co-op submenu), Edit, View, Tools, Help. Every item shows its shortcut (your own keys if you changed them); items co-op viewers may not use are greyed out |
| Toolbar | Prefabs, Nearby &#124; Terrain Tool, Terrain Painter &#124; Select, Move, Rotate, Scale, Global/Local. The active tool lights up. Sockets, Paths and the Building Planner are in the menus: <b>View ▸ Show Sockets</b>, <b>View ▸ Show Paths</b>, <b>Tools ▸ Path Tools</b>, <b>Tools ▸ Building Planner</b> |
| 3-D view | the map. Hold the right mouse button to fly |
| Inspector | a narrow window that appears when something is selected: name, category, transform, grade, prefab terrain, Break, layouts; the prefab's parts open in their own <b>Components</b> window |
| Prefab Library | <kbd>Tab</kbd>: search, preview and place every prefab of the game |
| Mini map | bottom right: click to jump, monuments and markers clickable, co-op players shown |
| Compass and grid cell | top right: heading, camera position and the Rust grid cell the camera is over (e.g. <i>Grid D7</i>). Click the grid text to fly to a cell you type (e.g. <i>A20</i>); click the position to open Go To Coordinate filled in with the camera position |
| Tool read-out | bottom: the active tool and the terrain point under the mouse, for example <i>Terrain Tool · Raise/Lower (12.40, 20.15, -88.02)</i> or <i>Move Tool (…)</i>; <i>Select</i> when no tool is active |
| Notices | top centre: short messages (saved, finished, warnings) that fade after a few seconds and never block the editor; <b>Help ▸ Console</b> lists them all |
| Info text | bottom left: key hints for the active tool (View ▸ Info Text) |
| FPS counter | top left, optional (Preferences ▸ General) |

> **Tip:** Floating windows open at most about half the screen wide and scroll inside when their content is longer. Drag an edge or a corner (the cursor turns into a resize arrow) to make one bigger or smaller: lists, trees and previews grow with it, and a window made smaller than its content scrolls. The <b>–</b> on every title bar rolls a window up to just its title bar.

> **Tip:** Only windows that need an answer before you go on (file pickers, questions) can be bigger.

<img src="../help/img/overview.webp" alt="Menu bar, toolbar, the selected satellite dish with the inspector, mini map, compass and the tool read-out">

<sub>Menu bar, toolbar, the selected satellite dish with the inspector, mini map, compass and the tool read-out</sub>

<img src="../help/img/notice_stack.webp" alt="Notices at the top of the screen">

<sub>Notices at the top of the screen</sub>

<a name="progress"></a>

## Progress windows, loading maps and Cancel

Jobs that take more than a moment show a progress window with the step, a bar, the time so far and a <b>Cancel</b> button. Opening a map shows a picture of the map while it loads, and that can be cancelled too.

1. Start a long job, for example an import or export, <b>Render Map</b>, opening a server save, generating a procedural map, the <b>Prefab Test Grid</b>, a CopyPaste import, <b>Generate new cargo ship path</b>, <b>Break Prefab into Parts</b> on a big monument, <b>Double Check Work</b>, a terrain stamp of many prefabs or preparing a demo.
2. While the window is up, editing is paused so nothing changes under the job, but the camera still works: hold <kbd>RMB</kbd> and fly with <kbd>W</kbd> <kbd>A</kbd> <kbd>S</kbd> <kbd>D</kbd> to look around.
3. Click <b>Cancel</b> or press <kbd>Esc</kbd> to stop: a cancelled job changes nothing (anything it already changed is undone). A finished job is one undo step as usual.
4. Jobs that take 20 seconds or more (a new procedural map, Rerun Generation Steps, Double Check Rocks) ask first, with an estimate of the time on your PC.

> **Tip:** New Map, Rotate Map and the World Creator import still show the loading screen until they are done.

> **Tip:** During a co-op session a map load can't be cancelled: everyone shares the same map.

> **Tip:** Cancelling a video recording keeps the frames recorded so far; cancelling the MP4 encoding (the small panel at the bottom left) keeps all frames, so you can encode them again later from the Recordings list.

> **Tip:** Clicking a prefab selects it almost at once, even on big maps: the editor prepares a prefab while your mouse is over it and keeps the prefabs you selected recently ready, so selecting them again is instant.

#### Opening a map

1. Open a map as usual. As soon as the file is read, the loading screen shows a picture of the map (terrain, water, roads, rails and rivers) with its name, size and number of prefabs.
2. Monuments start as small grey dots and light up with their names when they are placed; every placed prefab adds an orange dot, so you can watch the map fill in.
3. Choose how a map loads in <b>Preferences ▸ General ▸ Loading ▸ Map loading view</b>:

- <b>Fast (map picture)</b> (the default): the picture stays up until the map is ready. The 3-D view is not drawn meanwhile, so the map loads quicker.
- <b>Show the map as it loads</b>: once the terrain is built the map appears in 3-D and a small progress bar at the bottom shows the prefabs still streaming in. Hold <kbd>RMB</kbd> and fly around while it fills.
- <b>Automatic</b> picks Fast on computers with integrated or small graphics cards, little memory or few processor cores, and the 3-D view on the others.

4. Editing starts when the loading screen or the bar is gone (a few seconds on a small map, longer on big maps with many monuments).

#### Cancelling a map load

1. Click <b>Cancel</b> on the loading screen (or on the bar at the bottom), or press <kbd>Esc</kbd>.
2. The half-loaded map is removed and the map you had open before comes back with the same file name and camera position. Changes you had not saved are kept: before a map opens, an edited map is put aside so Cancel can bring it back (its undo history starts fresh).
3. If no map was open (you started from the start screen), Cancel goes back to the start screen.
4. Bringing the old map back takes about as long as opening it; <b>Cancel (start screen)</b> stops that too and leaves you at the start screen.

<img src="../help/img/load_picture.webp" alt="Fast view: the map picture while the prefabs are placed, monuments named as they appear">

<sub>Fast view: the map picture while the prefabs are placed, monuments named as they appear</sub>

<img src="../help/img/load_progress.webp" alt="Show the map as it loads: the prefabs stream in while you fly around">

<sub>Show the map as it loads: the prefabs stream in while you fly around</sub>

<img src="../help/img/load_cancel.webp" alt="After Cancel: the previous map comes back">

<sub>After Cancel: the previous map comes back</sub>

<img src="../help/img/gen_confirm.webp" alt="A long job asks first, with a time estimate">

<sub>A long job asks first, with a time estimate</sub>

<a name="camera"></a>

## Flying the camera

Hold the right mouse button and fly like in a game.

1. Hold <kbd>RMB</kbd> in the 3-D view and move the mouse to look around.
2. While holding it, use <kbd>W</kbd> <kbd>A</kbd> <kbd>S</kbd> <kbd>D</kbd> to fly; <kbd>Space</kbd> / <kbd>C</kbd> (or <kbd>E</kbd> / <kbd>Q</kbd>) go up and down, <kbd>Shift</kbd> is faster. Up and down only work while you hold the right mouse button.
3. While you hold the right mouse button the keys always fly the camera: a text box you were typing in (a search, a number field) lets go, so nothing is typed into it.
4. Start the right-mouse drag on an empty part of the 3-D view; once you hold it, looking around and the wheel keep working even when a window sits in the middle of the screen. Windows only take the clicks you make on them.
5. Turn the mouse wheel to change the fly speed.
6. Select something and press <kbd>F</kbd> to fly to it; click the mini map to jump anywhere.

> **Tip:** Camera speed, fast multiplier and field of view are in <b>Preferences ▸ Camera &amp; Controls</b>; the fly keys can be changed in <b>Preferences ▸ Keybindings</b> (the <b>Change key bindings…</b> button at the top of the Controls window in the Help menu opens it).

> **Tip:** The axis widget at the top right: click an axis tip to look straight along it.

<img src="anim/flythrough.webp" alt="Flying over a procedural map">

<sub>Flying over a procedural map</sub>

<a name="shortcuts"></a>

## Keyboard shortcuts

<b>Help</b> ▸ <b>Keyboard Shortcuts</b> &nbsp; <kbd>F16</kbd>

The default keys, the same list the editor shows in <b>Help ▸ Keyboard Shortcuts</b>. Changed a key? The editor's list shows your own keys.

#### Camera

<kbd>RMB</kbd> hold  look around (the mouse is captured)

<kbd>W</kbd> <kbd>A</kbd> <kbd>S</kbd> <kbd>D</kbd>  fly forward / left / back / right (while holding RMB)

<kbd>Space</kbd> / <kbd>C</kbd> or <kbd>E</kbd> / <kbd>Q</kbd>  camera up / down (while holding RMB)

<kbd>Shift</kbd>  fly faster (Preferences: Fast speed)

Mouse wheel  fly speed down / up

<kbd>F</kbd>  focus the camera on the selection

<kbd>Alt</kbd>+<kbd>Enter</kbd>  fullscreen

#### Selecting and moving

<kbd>LMB</kbd>  select; drag a prefab to move it over the terrain

<kbd>Ctrl</kbd>+click  add / remove from the selection

<kbd>Alt</kbd>+click  next prefab under the cursor (nearest first)

<kbd>MMB</kbd>  list of every prefab under the cursor

Drag on ground / <kbd>Alt</kbd>+drag  box selection (also from a road or river); hold <kbd>Alt</kbd> to start it on top of prefabs or the gizmo in a crowded spot, with <kbd>Shift</kbd> to add the boxed prefabs to the selection or <kbd>Ctrl</kbd> to remove them from it; then the filter window

<kbd>1</kbd> / <kbd>2</kbd> / <kbd>3</kbd>  gizmo: move / rotate / scale (<kbd>Ctrl</kbd> snaps)

<kbd>4</kbd>  gizmo axes global / local

<kbd>R</kbd> / <kbd>Shift</kbd>+<kbd>R</kbd>  rotate +45° / −45° about Y, or about the axis you clicked in the Inspector (a group or several selected prefabs turn as one around their centre)

Arrows, <kbd>PgUp</kbd> <kbd>PgDn</kbd>  nudge (Shift = ×10)

<kbd>Shift</kbd>+<kbd>G</kbd>  drop to ground

<kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>T</kbd>  move the selection to the terrain under the mouse

#### Edit

<kbd>Ctrl</kbd>+<kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Y</kbd>  undo / redo

<kbd>Ctrl</kbd>+<kbd>C</kbd> <kbd>Ctrl</kbd>+<kbd>X</kbd> <kbd>Ctrl</kbd>+<kbd>V</kbd>  copy, cut, paste (in the middle of the view)

<kbd>Ctrl</kbd>+<kbd>D</kbd>  duplicate (5 m away)

<kbd>Del</kbd>  delete the selection (or the selected path nodes)

<kbd>Ctrl</kbd>+<kbd>A</kbd> / <kbd>Ctrl</kbd>+<kbd>I</kbd> / <kbd>F3</kbd>  select all / invert / all of this type

<kbd>Ctrl</kbd>+<kbd>G</kbd> / <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>G</kbd>  group / ungroup

<kbd>H</kbd> / <kbd>Alt</kbd>+<kbd>H</kbd>  hide selected / unhide all

<kbd>Insert</kbd>  save the selection as a custom prefab (asks for a name) and arm it

<kbd>F5</kbd>  save (writes <code>&lt;map&gt;&#95;edited.map</code>)

<kbd>Esc</kbd>  back to Select: leaves every tool, cancels placing

#### Tools

<kbd>T</kbd>  Terrain Tool (<kbd>1</kbd>–<kbd>0</kbd> pick the operation)

<kbd>G</kbd>  Terrain Painter (<kbd>1</kbd>–<kbd>8</kbd> pick the channel)

<kbd>I</kbd>  Terrain Sampler (height, textures, biome, topology at a point)

<kbd>;</kbd> / <kbd>'</kbd>  brush opacity down / up by 5 %: the Terrain Painter while it is on, otherwise the Terrain Tool

<kbd>&#91;</kbd> / <kbd>&#93;</kbd>  brush smaller / bigger: the Terrain Tool and Terrain Painter brush, the Scatter brush radius or the Prefab Brush radius, whichever tool is on

<kbd>Alt</kbd> while painting  invert (lower, erase)

<kbd>Z</kbd> / <kbd>Q</kbd>  NPC Spawners &amp; Vehicles window (NPC / vehicle tab)

<kbd>E</kbd>  IO place mode on / off (the IO window ticks <i>place mode (E)</i>)

<kbd>&#96;</kbd>  Vending Profile Manager

<kbd>V</kbd>  show / hide paths

<kbd>F9</kbd> / <kbd>Home</kbd>  scatter / fill region with the armed prefab

<kbd>Ctrl</kbd>+<kbd>P</kbd>  play mode (walk the map)

<kbd>PgUp</kbd> / <kbd>PgDn</kbd> (planner)  Building Planner: foundation height on the terrain ±0.25 m (<kbd>Shift</kbd> ±0.75 m); with Ignore placement rules the free height ±1 m (<kbd>Shift</kbd> ±3 m); <kbd>Shift</kbd>+wheel works too

<kbd>F18</kbd> <kbd>F19</kbd> <kbd>F20</kbd>  prefab brush, wire/stretch, auto-texture brush (or use the menus: most keyboards have no F18–F20)

#### View

<kbd>Tab</kbd>  Prefab Library

<kbd>F1</kbd>  Scene Hierarchy; over a window or a menu item: its how-to

<kbd>Shift</kbd>+<kbd>F1</kbd>  How To (built in, works offline)

<kbd>,</kbd> / <kbd>.</kbd>  time of day − / + half an hour

<kbd>M</kbd>  next weather

<kbd>{</kbd> / <kbd>}</kbd>  Time / Weather window / IO connection lines

<kbd>)</kbd> / <kbd>!</kbd>  Merge Map / Terrain Data window

<kbd>N</kbd> / <kbd>B</kbd> / <kbd>H</kbd>  night / noon / golden hour (H only when nothing is selected)

<kbd>Ctrl</kbd>+<kbd>L</kbd>  flashlight

<kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>C</kbd>  Cinematic Mode window

<kbd>F16</kbd>  keyboard shortcut list (also Help menu)

<kbd>Ctrl</kbd>+<kbd>F</kbd>  Find: search any menu item, button, window or setting by name and run it

#### Play mode

<kbd>W</kbd> <kbd>A</kbd> <kbd>S</kbd> <kbd>D</kbd>  walk, <kbd>Shift</kbd> runs

<kbd>Space</kbd> / <kbd>C</kbd>  jump or swim up / crouch

<kbd>V</kbd>  first / third person

<kbd>O</kbd>  show / hide the IO wires (green = powered)

<kbd>1</kbd>–<kbd>9</kbd> / wheel  hotbar: hand, rock, hatchet, pickaxe, torch, flashlight, Building Plan, revolver (<kbd>R</kbd> reloads), spray can

<kbd>LMB</kbd>  swing the held item: hit, chop, mine

<kbd>E</kbd>  use: doors, hatches, elevators, switches, buttons, card readers, computer stations, loot, pick up

<kbd>F</kbd>  flashlight

<kbd>T</kbd>  one hour later

<kbd>N</kbd> / double <kbd>Shift</kbd>  noclip flying

<kbd>Esc</kbd> / <kbd>Ctrl</kbd>+<kbd>P</kbd>  leave play mode

These are the default keys. Every keyboard key except the play mode hotbar keys can be changed in <b>Edit ▸ Preferences ▸ Keybindings</b> (see <a href="preferences.md#prefs-keys">Keybindings</a>); the menus, <b>Help ▸ Keyboard Shortcuts</b> and the key hints in the editor always show your own keys.

<img src="../help/img/keys_panel.webp" alt="Help ▸ Keyboard Shortcuts inside the editor">

<sub>Help ▸ Keyboard Shortcuts inside the editor</sub>

---

← [What's new](whats-new.md) · [How-to contents](README.md) · [File menu](menu-file.md) →
