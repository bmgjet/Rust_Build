<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Tools: the main modes](tools-modes.md) · [How-to contents](README.md) · [Tools ▸ Prefabs](tools-prefabs-sub.md) →

# Tools ▸ Terrain

Automatic texturing, custom topology layers and the monuments' own terrain stamps.

- [Auto-Texture Terrain and Auto-Texture Brush](#tt-autotex)
- [Custom Topology Layers](#tt-customtopo)
- [Fit Terrain to Selected Prefab](#tt-fit)
- [Apply Prefab Terrain, on placement, and the ghost](#tt-prefabterrain)

<a name="tt-autotex"></a>

## Auto-Texture Terrain and Auto-Texture Brush

<b>Tools</b> ▸ <b>Terrain</b> ▸ <b>Auto-Texture Terrain… / Auto-Texture Brush</b> &nbsp; <kbd>F20</kbd>

Paint the ground from height and slope: snow on peaks, rock on cliffs, sand at the shore, grass and forest on gentle land.

1. Open <b>Auto-Texture Terrain…</b>.
2. Set the <b>Snow line</b> and <b>Snow ramp</b> (metres).
3. Set <b>Radius around view</b> (0 = whole map) and leave <b>Only where untextured</b> on to keep your own paint.
4. Click <b>Apply</b>; then <b>Smooth</b> to soften the borders (radius and passes).
5. Or toggle <b>Brush (F20)</b> and drag to apply it only where you paint.

<img src="../help/img/autotex.webp" alt="Auto-Texture Terrain">

<sub>Auto-Texture Terrain</sub>

<a name="tt-customtopo"></a>

## Custom Topology Layers

<b>Tools</b> ▸ <b>Terrain</b> ▸ <b>Custom Topology Layers…</b>

Your own extra topology layers, saved inside the map (for plugins that read them).

1. Type a name and press <b>+ Add</b> (or just start in the Terrain Painter: naming the first flag creates a layer called <i>Custom</i>).
2. Choose the layer in the list and, if you like, rename its 31 flags.
3. In the Terrain Painter choose Layer = <b>Custom Topology</b> and pick a flag. An unused flag asks for a name and a colour first.
4. Paint: the flag shows on the terrain in its colour.
5. <b>- Delete</b> removes the active layer.

> **Tip:** Flag names are saved in the map. Colours are saved in the map too, and Rust Build remembers your names and colours, so a new layer starts with them.

<a name="tt-fit"></a>

## Fit Terrain to Selected Prefab

<b>Tools</b> ▸ <b>Terrain</b> ▸ <b>Fit Terrain to Selected Prefab</b>

Move the ground to a monument's terrain anchors so nothing floats or sinks (the monument stays put).

1. Select a monument.
2. Run the item: the ground gets the monument's own height stamp. A prefab without a stamp has the terrain under its anchors moved just into the range the game accepts, blended out over 20 m.
3. Check with <a href="tools-prefabs-sub.md#tp-buried">Find Buried / Floating Prefabs</a>.

> **Tip:** Only prefabs with terrain anchors (monuments) can be fitted; the status line says so otherwise.

<a name="tt-prefabterrain"></a>

## Apply Prefab Terrain, on placement, and the ghost

<b>Tools</b> ▸ <b>Terrain</b> ▸ <b>Apply Prefab Terrain (selected) · Apply Prefab Terrain (all prefabs)</b>

Run a monument's own Rust terrain stamp (height, textures, biome, holes, topology, water), exactly as the game does when it spawns it.

1. Select a monument and choose <b>Apply Prefab Terrain (selected) ▸ All layers</b> (or a single layer).
2. <b>Apply Prefab Terrain (all prefabs)</b> does every prefab on the map (prefabs without a stamp are skipped).
3. Tick <b>Apply Prefab Terrain on Placement</b> to stamp monuments automatically when you place them from the library.
4. <b>Prefab Terrain Ghost</b> shows what a selected or placed monument would stamp: orange = raise, blue = lower.

> **Tip:** The same buttons are in the inspector (<i>Prefab terrain</i> row). Each apply is one undo step.

<img src="../help/img/prefab_ghost.webp" alt="Prefab terrain ghost: orange raises, blue lowers">

<sub>Prefab terrain ghost: orange raises, blue lowers</sub>

---

← [Tools: the main modes](tools-modes.md) · [How-to contents](README.md) · [Tools ▸ Prefabs](tools-prefabs-sub.md) →
