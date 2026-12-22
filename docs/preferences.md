<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Main windows](windows.md) · [How-to contents](README.md) · [Build maps with an AI assistant](ai-assistant.md) →

# Preferences

<b>Edit ▸ Preferences…</b> (or <b>Settings…</b> on the start screen): one window with twelve pages. Every control saves immediately, except the UI scale (it has its own <b>Apply</b>) and the Graphics page, which waits for <b>Apply</b>. The FPS limit on the Graphics page is the exception there: it is used at once, on its own.

- [General](#prefs-general)
- [Keybindings](#prefs-keys)
- [Camera &amp; Controls](#prefs-camera)
- [Graphics](#prefs-graphics)
- [Benchmark](#benchmark)
- [Editing, Folders, Co-op…](#prefs-editing)
- [Appearance](#prefs-appearance)
- [Recording](#prefs-recording)

<a name="prefs-general"></a>

## General

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>General</b>

| Control | What it does |
| --- | --- |
| UI scale | 50–300 % (for high-DPI screens); move the slider, then press <b>Apply</b> to use it (<b>Revert</b> or closing Preferences keeps the old size) |
| Prefab icon size | 48–160 px: the size of the pictures in <b>Prefab Library ▸ View as ▸ Icons</b> |
| Compass, Info text, Mini map | on-screen helpers |
| Labels on prefabs without models | name tags on logic-only prefabs |
| Monument marker names, NPC spawner labels | text above marker pins and NPC spawners |
| FPS counter | frames per second at the top left |
| Auto-hide the top bar | on by default: the menu bar and toolbar fade out while the mouse pointer is away from the top of the window; untick to keep them always visible |
| Memory: Max RAM (GB) | when Rust Build uses more memory than this, it unloads cached models, textures and picking data that are not on screen, oldest first, and shows a short notice. Default: your PC's memory minus 4 GB |
| Memory: In use now / Free cached memory now | how much memory Rust Build uses now; the button unloads everything not on screen at once |
| Memory: Video memory limit (Auto) | how much video memory (the graphics card's memory) Rust Build may use. <b>Auto</b> (the default) takes what your graphics card has minus a safety margin; the tooltip shows the value for your PC. Untick Auto to type your own value in MB |
| Memory: Video memory in use | the line below the limit: your graphics card, how much video memory is in use now (textures and models) and, on a big map, the texture size used |
| Windows: Window / Reset this window | choose a window and put it back where and how big it first opened, not rolled up and inside the editor |
| Reset all windows | the same for every window |
| Clear the recent files list |  |
| Updates: Check for updates on startup | once a day at most, in the background; a new version shows a notice (see <a href="menu-help.md#help-update">Check for Updates</a>) |
| Updates: Update address | leave empty for the Rust Build downloads on GitHub |
| Updates: Check for updates now… | the same as Help ▸ Check for Updates… |
| Reset: Clear all data and settings… | deletes every setting and cached file and restarts Rust Build like a first start (see <a href="menu-help.md#help-clear">Clear All Data and Settings</a>) |

> **Tip:** Lower <b>Max RAM</b> if other programs need memory while you edit, for example on a 16 GB PC. Unloaded models are read again when you fly back to them, which can take a moment.

> **Tip:** <b>Video memory limit</b>: when a map would not fit, it is loaded with smaller textures; while you work, textures and models nothing draws are unloaded first, then effects (anti-aliasing, ambient occlusion, glow, shadows, render scale) are lowered for this session only, and a short notice says what was done. Your graphics settings are not changed. Textures up close are read again at full size when there is room.

> **Tip:** Keep it on <b>Auto</b> unless the editor runs out of video memory (a notice says <i>The graphics card ran out of video memory</i>): then set a lower value. A very low limit makes textures blurry. Graphics chips built into the processor share the PC's memory, so their limit can be higher than the video memory Windows reports.

<img src="../help/img/prefs_general.webp" alt="Preferences ▸ General: Max RAM and the Video memory limit (Auto)">

<sub>Preferences ▸ General: Max RAM and the Video memory limit (Auto)</sub>

<img src="../help/img/prefs_windows.webp" alt="Preferences ▸ General ▸ Windows: reset one window or all of them">

<sub>Preferences ▸ General ▸ Windows: reset one window or all of them</sub>

<a name="prefs-keys"></a>

## Keybindings: change any key

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>Keybindings</b>

Every key and shortcut of the editor can be changed: about 140 actions for the camera, editing, tools, windows, the Terrain Tool, the Building Planner, play mode and more. (Only the play mode hotbar keys <kbd>1</kbd>–<kbd>9</kbd> and the mouse buttons are fixed.)

1. Open <b>Edit ▸ Preferences ▸ Keybindings</b> (or <b>Change keys…</b> on the Camera &amp; Controls page).
2. Find the action: scroll the groups or type in <b>filter actions / keys</b> (for example <i>planner</i> or <i>F5</i>).
3. Click the key button next to the action; it shows <i>press a key…</i>. Press the new key or combination (with <kbd>Ctrl</kbd>, <kbd>Shift</kbd> or <kbd>Alt</kbd>). <kbd>Esc</kbd> cancels.
4. ✕ removes the key from that action; ↺ puts its default back. <b>Reset all to defaults</b> resets every key.

> **Tip:** If the key is already used in the same situation, a warning names the other action (<i>Also used by…</i>). Keys only clash within the same situation: the Terrain Tool, the Building Planner, flying and play mode have their own keys, so <kbd>T</kbd> can be the Terrain Tool in the editor and <i>one hour later</i> in play mode.

> **Tip:** Actions without a default key, such as <b>Show sockets</b>, <b>Path Tools window</b>, <b>Building Planner</b> or <b>Entity Data window</b>, can get one here.

> **Tip:** The menus, Help ▸ Keyboard Shortcuts and the key hints on screen always show your current keys. The keys are saved with your preferences.

<img src="../help/img/prefs_keys.webp" alt="Preferences ▸ Keybindings">

<sub>Preferences ▸ Keybindings</sub>

<a name="prefs-camera"></a>

## Camera &amp; Controls

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>Camera &amp; Controls</b>

| Control | What it does |
| --- | --- |
| Camera speed, Fast speed (Shift), Field of view | flying |
| Arrow-key nudge step | metres per arrow key (×10 with Shift) |
| Gizmo move / rotate / scale snap (Ctrl) | snap steps |
| Show all keyboard shortcuts… | Help ▸ Keyboard Shortcuts |
| Change keys… | opens the <a href="preferences.md#prefs-keys">Keybindings</a> page |

<a name="prefs-graphics"></a>

## Graphics

<b>View</b> ▸ <b>Graphics Settings…</b>

Presets from Very Low to Ultra, or every setting by hand. Nothing changes while you adjust: press <b>Apply</b> to use the new settings (texture sizes from the next map load).

1. Change the settings: the bottom bar says <b>● Unsaved changes</b>.
2. <b>Apply</b> uses them now (big changes show a short progress window); <b>OK</b> applies and closes; <b>Revert</b> or <b>Cancel</b> throw the changes away. Closing Preferences without Apply also discards them.
3. <b>Detect &amp; tune…</b> tests your PC for a few seconds and fills in settings that suit it (see <a href="getting-started.md#graphics-first">Graphics on the first start</a>); press Apply to use them.

| Control | What it does |
| --- | --- |
| Preset / Use recommended preset | Very Low, Low, Medium, High, Ultra; shows the GPU and video memory |
| Detect &amp; tune… | test this PC and stage tuned settings |
| Offer lower settings when the frame rate stays low | the Low frame rate window after a slow map load |
| Render scale, Upscaler, MSAA, Post AA | resolution and anti-aliasing (FSR 1/2, FXAA, TAA) |
| Texture size, Terrain textures, Normal maps, Compress meshes | video memory use; <b>Reload the map now</b> applies them |
| Shadows, Ambient occlusion, Screen-space GI, Reflections, Glow | lighting |
| View distance, Object detail (LOD), Vegetation density | distance and detail |
| Native water | the ocean, rivers and lakes drawn like the game, with Rust's own water textures, foam, caustics and waves; off uses the simpler editor water |
| Native environment, Native environment distance | the game's grass, flowers and ground clutter around the camera (20 to 250 m) plus its biome haze, ground fog and dust; the costliest option |
| Game LOD, LOD distance, Max distance per category, Occlusion culling, Small object shadows | the game's own LODs and draw-distance limits: the biggest FPS win on slow PCs |
| Slow down in the background | on by default: while the window is not the one in use it draws at most 30 frames a second, 10 when minimized. Loading, exports, recordings, co-op and play mode are never slowed |
| Far shadows: large objects only | on by default: an object casts a sun shadow only while it is near enough for the shadow to show (about 250 m for each metre of its size), and the game's hidden shadow-only models get a draw distance the same way. Turn it off if a far shadow you need is missing |
| Take high-quality screenshot… | see <a href="menu-view.md#view-hqshot">High-Quality Screenshot</a> |
| Run benchmark… / Settings key | see <a href="preferences.md#benchmark">Benchmark</a> |
| Rendering driver | Vulkan, Direct3D 12 or OpenGL (after a restart); the line under it shows the driver in use. If Rust Build crashes or freezes while starting, the next start tries the next driver by itself (OpenGL last, as it is the slowest) and tells you; choosing a driver here tries it again; <b>Restart now with this driver</b> saves the choice and restarts Rust Build with it straight away |
| Dark title bar (Linux) | Linux only: Rust Build draws its own dark title bar; untick it to get the system title bar back |
| Keep asset caches, Loading threads | memory vs speed |
| Brightness, Contrast, Saturation | picture |
| FPS limit | frame-rate cap (0 = unlimited); used straight away, without Apply and without applying the other changes |
| Terrain detail (bake), Per-pixel splat shader | terrain quality |

<img src="../help/img/prefs_graphics.webp" alt="Preferences ▸ Graphics after Detect &amp; tune: the changes wait for Apply">

<sub>Preferences ▸ Graphics after Detect &amp; tune: the changes wait for Apply</sub>

<a name="benchmark"></a>

## Benchmark

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>Graphics</b> ▸ <b>Run benchmark…</b>

A repeatable test: generates the same 6000 m four-island map, times generation and loading, then flies to every monument and measures FPS. Compare PCs and settings with a settings key.

1. Click <b>Run benchmark…</b> and confirm (the open map is replaced; save first). The first run downloads the island image (internet needed once).
2. Watch the overlay (island, monument, FPS); <kbd>Esc</kbd> cancels. The fly-through takes 10–15 minutes; it is a big map, so close other programs on PCs with 16 GB of memory or less.
3. Read the results: score, average / min / max FPS, generation and load times, a row per monument. They are also added to <code>benchmark&#92;results.txt</code>.
4. <b>Copy mine</b> copies your settings key (<code>RB1-…</code>); on another PC paste it and click <b>Load</b> to run with exactly the same settings.

<a name="prefs-editing"></a>

## Editing (undo depth), Folders, Co-op, Autosave

<b>Edit</b> ▸ <b>Preferences…</b>

| Control | What it does |
| --- | --- |
| Editing: Undo ▸ Automatic undo depth (by RAM) | on by default: up to 1000 undo steps while they fit in 12 % of your Max RAM (General ▸ Memory). Big steps such as height map imports count more |
| Editing: Undo ▸ Undo steps | untick Automatic to set a fixed number of steps (10–10000). The line below shows how many steps are kept and the memory they use; the oldest step is dropped first, redo steps are never dropped |
| Editing: Undo ▸ Ask before undoing a big step | on by default: undo or redo of a whole procedural run, Set Up the Terrain, a height map import, a step with 500 or more prefabs or 25 or more paths, or a terrain change over a quarter of the map or more asks first |
| Editing: Stamp terrain on placement, Terrain ghost preview | monument terrain stamps |
| Editing: Box selection filter window | show the filter after box selections |
| Editing: Entity Data window on click | clicking a sign or another entity opens the <a href="tools-entities-sub.md#te-data">Entity Data</a> window |
| Editing: Particles and sounds | effects |
| Folders: Rust client folder, Rust server folder | change them (restart after changing the client); the server folder is optional (spawner labels) |
| Folders: Settings and caches, Custom prefabs, Folder of the open map | open them in Explorer |
| Co-op: Your name, Port | defaults for hosting / joining; how you look is on the <a href="preferences.md#prefs-appearance">Appearance</a> page |
| Co-op: Voice chat | talk to the other players in a session, push to talk or open microphone, microphone, volumes (see <a href="menu-coop.md#coop-voice">Voice chat</a>) |
| Autosave: enabled, Interval, Files to keep | see <a href="menu-file.md#file-autosave">Autosave</a> |

<img src="../help/img/prefs_editing.webp" alt="Preferences ▸ Editing with the Undo settings">

<sub>Preferences ▸ Editing with the Undo settings</sub>

<img src="../help/img/prefs_coop.webp" alt="Preferences ▸ Co-op">

<sub>Preferences ▸ Co-op</sub>

<a name="prefs-appearance"></a>

## Appearance (your player)

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>Appearance</b>

How you look to the other players in a co-op session and in play mode's third person: the Rust player model with the body, face, hair and clothes you choose.

1. Choose <b>Body</b> (male or female) and a <b>Face</b>; then <b>Hair</b>, <b>Beard</b> and <b>Hair colour</b>.
2. Each clothing slot (Head, Face, Shirt / jacket, Chest armour, Pants, Leg armour, Hands, Feet, Back, Suit, Other) shows what you wear. Click it to open the list of every wearable in the game with its icon; type in the search box to find any item, or tick <b>All slots</b> to browse them all.
3. Pick a <b>skin</b> for the item in the box next to it (the skins that come with the game).
4. Like in the game, items that cover the same part of the body replace each other (a hazmat suit replaces everything but a backpack) and you can wear 8 items; ✕ takes an item off, <b>Take all off</b> leaves you in your underwear, <b>Default</b> puts the hoodie, pants and boots back on.
5. The preview turns when you drag it. Your choice is saved; in a co-op session the others see it right away, also players who join later.

> **Tip:** In demos and server saves every player wears what they wore in the game; their face and hair are picked from their SteamID, so they may look different from the game.

> **Tip:** The item you hold in play mode is shown in your hand for the others.

<img src="../help/img/prefs_appearance.webp" alt="Preferences ▸ Appearance: the outfit picker with the preview">

<sub>Preferences ▸ Appearance: the outfit picker with the preview</sub>

<a name="prefs-recording"></a>

## Recording (video encoder)

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>Recording</b>

Which encoder turns <a href="menu-view.md#view-cinema">Cinematic Mode</a> recordings into MP4 videos.

| Control | What it does |
| --- | --- |
| Encoder | <b>Windows built-in (Media Foundation)</b>: nothing to install (H.264). <b>External ffmpeg</b>: an ffmpeg program you installed yourself (H.264 or H.265, constant quality or bitrate) |
| ffmpeg program | <b>Browse…</b> picks <code>ffmpeg.exe</code> (Windows) or <code>ffmpeg</code> (Linux); <b>Clear</b> uses the ffmpeg on your PATH. Nothing is bundled with Rust Build |
| Test encoder | makes a tiny test video and shows whether H.264 and H.265 work |
| Recordings folder | where the frames wait until they are encoded; <b>Open</b> shows it |

> **Tip:** Codec, quality, resolution and frame rate are set per video on the Cinematic Mode window's <b>Video</b> tab.

<img src="../help/img/prefs_recording.webp" alt="Preferences ▸ Recording">

<sub>Preferences ▸ Recording</sub>

---

← [Main windows](windows.md) · [How-to contents](README.md) · [Build maps with an AI assistant](ai-assistant.md) →
