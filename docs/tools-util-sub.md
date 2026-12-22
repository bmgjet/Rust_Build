<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Tools ▸ Generation](tools-gen-sub.md) · [How-to contents](README.md) · [File ▸ Co-op](menu-coop.md) →

# Tools ▸ Utilities

Game-update helpers and tools for the game's own files: browse and extract the client's bundles, and play any of its effects.

- [Compare Bundles](#tu-compare)
- [Effects Tester](#tu-fx)
- [OBJ Editor](#tu-objedit)
- [Bundle Explorer](#tu-bundles)
- [Prefab ID History](#tu-pid)

<a name="tu-compare"></a>

## Compare Bundles

<b>Tools</b> ▸ <b>Utilities</b> ▸ <b>Compare Bundles (main vs staging)…</b>

Compare the prefab lists of two Rust installs (e.g. main and staging branch) and see what an update adds, removes or moves, and which of those your map uses.

1. <b>Main (A)</b> is your client; set <b>Staging (B)</b> with <b>Folder…</b> or <b>Snapshot…</b>.
2. Click <b>Compare</b> (about 10 s the first time, then cached).
3. Filter by kind (added, removed, moved, same id new path, same path new id), <b>Used by map</b>, or text.
4. <b>Export CSV…</b> / <b>Export text…</b>, or <b>Save B as snapshot…</b> to compare later.

<img src="../help/img/compare_bundles.webp" alt="Compare Bundles">

<sub>Compare Bundles</sub>

<a name="tu-fx"></a>

## Effects Tester: play any effect of the game

<b>Tools</b> ▸ <b>Utilities</b> ▸ <b>Effects Tester (particles, sounds, lights)…</b>

Play every effect of the game the way the game does (bullet impacts, explosions, muzzle flashes, fire and smoke, blood and impact decals, vehicles, doors, footsteps, weather) to see and hear what it does before you put it on a map.

1. Open a map (any map: effects play in the 3D view) and the window.
2. Find an effect: type in <b>Search effects</b> (a name or folder like <i>impacts</i> or <i>c4</i>) or pick a kind (Impacts, Explosions, Weapons, Muzzle flashes, Fire and smoke, Decals, Vehicles, Building and doors, Player and footsteps, Weather and ambience, Deployables and entities), then open a folder.
3. Click an effect: it plays where the middle of the screen meets the ground and again every few seconds (its own length). Under the list it says what it is made of: particle systems (and why any are not drawn), sounds, lights, decals, screen shake.
4. The sound list shows each sound of the effect with its clips: click a clip to hear just that one, or a sound to hear a random clip like the game picks.
5. <b>Play Again</b> fires it now, <b>Move Here</b> moves it to the middle of the screen, <b>Stop</b> ends it, and <b>Place on Map</b> adds it to the map as a prefab (undoable).

| Control | What it does |
| --- | --- |
| Repeat | play it again every few seconds (off: once) |
| Camera Shake | shake the camera like the game does near explosions and gunfire (screen bounce, rotate and FOV kick, weaker further away) |
| Face the surface | point the effect along the ground's slope like the game's impacts and explosions; off, it stands upright facing away from the camera |
| Volume | the effect's sounds, 0 to 200 % |

> **Tip:** A selected effect prefab on the map plays the same way: one-shot particles, sounds, lights and decals again every few seconds while it is selected.

> **Tip:** Particle systems that fire once emit once after their start delay; looping ones keep running. Systems the game only fills from its own code (gib smoke, impact puffs) show as a burst.

> **Tip:** Heat shimmer bends the picture behind it, like the game's distortion.

> **Tip:** Some effects are only code in the game (camera effects, voice or footstep logic) and show nothing here.

<img src="../help/img/effects_tester.webp" alt="The Effects Tester playing the C4 explosion: its particles, sound clips, light and screen shake">

<sub>The Effects Tester playing the C4 explosion: its particles, sound clips, light and screen shake</sub>

<a name="tu-objedit"></a>

## OBJ Editor: add missing materials and textures

<b>Tools</b> ▸ <b>Utilities</b> ▸ <b>OBJ Editor (add missing materials and textures)…</b>

Give an OBJ the material file, colours and textures it is missing, without Blender or another 3D program. No map is needed.

1. Open it from the menu, from <b>3D Models ▸ OBJ Editor…</b> in the <b>Prefab Library</b>, or with <b>Fix in OBJ Editor…</b> in the import window, and pick the <b>.obj</b>. Big files show a progress bar with <b>Cancel</b>.
2. The list shows every material with its triangles and state: <b>not defined</b> (nothing in a material file), <b>texture file missing</b>, <b>no texture</b>, <b>colour only</b> or <b>OK</b>. <b>Only with problems</b> hides the rest.
3. Click a material: its parts turn orange in the view, so <i>mat&#95;12</i> tells you what it is. Hold <kbd>Ctrl</kbd> or <kbd>Shift</kbd> to select several, or use <b>Select All</b>: changes then apply to all of them.
4. Set the colour, opacity, roughness and glow, and <b>Browse…</b> for the Colour, Normal, Emission and Opacity textures. The view updates as you go.
5. <b>Find Textures…</b> searches a folder and its subfolders: missing textures are found by file name, materials with no texture by material name (<i>mat&#95;3.png</i>, <i>mat&#95;3&#95;normal.png</i>, <i>mat&#95;3&#95;emission.png</i>…).
6. <b>Save</b> writes the material file, or <b>Save and Import…</b> goes straight to the import window.

| Control | What it does |
| --- | --- |
| Copy textures next to the OBJ | on Save, textures from other folders are copied beside the OBJ so the files stay together |
| View | left drag turns, right drag moves, the wheel zooms |
| Highlight | show the selected materials in orange |

> **Tip:** The geometry is never changed. An OBJ that names no material file gains one <i>mtllib</i> line at the top.

> **Tip:** The old material file is kept once as <i>.mtl.bak</i>, and lines the editor does not use are kept as they were.

> **Tip:** An OBJ with no UVs still shows its textures: at import they are projected from the sides, one repeat per metre. Missing normals are made at import.

<img src="../help/img/obj_editor.webp" alt="A 5.3 million triangle OBJ with no material file: the selected material is orange in the view">

<sub>A 5.3 million triangle OBJ with no material file: the selected material is orange in the view</sub>

<a name="tu-bundles"></a>

## Bundle Explorer: browse and extract the game's files

<b>Tools</b> ▸ <b>Utilities</b> ▸ <b>Bundle Explorer (browse / extract game files)…</b>

See every file inside the Rust client's bundles in a tree, look at pictures, sounds, meshes and data, and save any of it to a folder.

1. Click <b>Bundle Explorer</b> on the start screen (no map needed) or open it from the menu.
2. Expand a bundle (shared/content.bundle, textures, audio, monuments…) to see the files inside it: <b>CAB-…</b> asset files and <b>.resS</b> streamed data with their sizes.
3. Expand an asset file: <b>Assets (by path)</b> shows the bundle's asset paths as folders (assets ▸ prefabs ▸ …), <b>Objects by type</b> every kind of object with its count and size (Texture2D, Mesh, AudioClip, Material, MonoBehaviour, GameObject…) and every object of a kind by name, 2,000 at a time.
4. Or type in the search box and press <kbd>Enter</kbd>: every asset path in every bundle that contains the text.
5. Click anything to see it on the right: pictures show, <b>Play Sound</b> plays a sound, meshes show their size, text assets their text, and every object its fields (prefabs as their tree of objects and components).
6. <b>Extract…</b> saves the selection to a folder you pick: an object, a folder of assets, every object of a kind, an asset file or a whole bundle. Asset paths become folders. <b>Extract Raw…</b> saves the bytes as they are stored: the files inside a bundle (CAB asset files, .resS data) or one object's serialized data.

| Control | What it does |
| --- | --- |
| Pictures | PNG |
| Sounds | OGG (Vorbis) or WAV (PCM); anything else as the original FSB |
| Meshes | OBJ with normals and UVs, one object per part |
| Text assets | as they are (.txt, .json, .bytes…) |
| Prefabs | <i>.prefab.json</i>: the tree of objects, their position, rotation, scale and components with their fields |
| Everything else | JSON of its fields (materials, scriptable objects, animations…) |
| All object types | when extracting a whole file or bundle, also write scene objects (GameObjects, transforms, components); off, only assets |

> **Tip:** A big extraction runs a little each frame with its progress at the bottom; <b>Cancel</b> stops it. Raw copies of big files run in the background.

> **Tip:** The texture bundles hold many GB: extracting one whole takes a while and needs the space on disk.

> **Tip:** Search finds the bundles' asset paths; objects without a path are found under <b>Objects by type</b>.

<img src="../help/img/bundle_explorer.webp" alt="The Bundle Explorer over the start screen: a search for rock&#95;formation with a texture selected">

<sub>The Bundle Explorer over the start screen: a search for <i>rock&#95;formation</i> with a texture selected</sub>

<a name="tu-pid"></a>

## Prefab ID History

<b>Tools</b> ▸ <b>Utilities</b> ▸ <b>Prefab ID History…</b>

Every prefab id Rust Build has seen per Rust build: what was removed or renamed by game updates.

1. Open it to see the report; <b>Copy all</b> or <b>Save as text…</b>.
2. After a game update a notice appears at the bottom right when ids were removed or renamed; opening a map warns about ids the game no longer has.

---

← [Tools ▸ Generation](tools-gen-sub.md) · [How-to contents](README.md) · [File ▸ Co-op](menu-coop.md) →
