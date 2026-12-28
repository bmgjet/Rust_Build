<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [View menu](menu-view.md) · [How-to contents](README.md) · [Tools ▸ Terrain](tools-terrain-sub.md) →

# Tools: the main modes

The top of the Tools menu switches between the editing modes. Only one mode is active; <kbd>Esc</kbd> always goes back to Select / Move.

- [Terrain Tool](#tools-terrain)
- [Terrain Painter](#tools-painter)
- [Water Map](#tools-watermap)
- [Terrain Sampler](#tools-sampler)
- [Triggers And Colliders](#tools-triggers)
- [Prefab Brush](#tools-brush)
- [Building Planner](#tools-planner)
- [Skins &amp; wallpaper](#tools-bskins)
- [Boat Building Planner](#tools-boatplanner)
- [Play Mode (walk the map)](#tools-play)
- [Play: items &amp; spawns](#tools-play-items)
- [Play: test IO](#tools-play-io)
- [Play: computer stations](#tools-play-cctv)

<a name="tools-terrain"></a>

## Terrain Tool

<b>Tools</b> ▸ <b>Terrain Tool</b> &nbsp; <kbd>T</kbd>

Sculpt the height map with a brush: raise, lower, flatten, smooth, erode, stamp shapes and more.

1. Press <kbd>T</kbd> (or the <b>Terrain Tool</b> toolbar button).
2. Pick a <b>Modification Type</b>; a help line explains it.
3. Set <b>Size</b>, <b>Opacity</b> and <b>Rotation</b> and pick one of the 16 brush shapes.
4. Hold the left mouse button on the terrain. Hold <kbd>Alt</kbd> (or <kbd>Shift</kbd>) to invert, for example lower instead of raise.
5. <kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes the whole stroke.

| Control | What it does |
| --- | --- |
| Modification Type | Raise/Lower, Flatten, Smooth, Sharpen, Terrace, Erode, Pinch, Twist, Smudge, SlopeFlatten, Clone Stamp, Bridge, Hydraulic, RidgeErode, TerraceErosion, MeshStamp |
| Size | 1–5000 height-map cells, so it covers the same cells on any map size; 5000 covers a whole small map |
| Opacity | strength per frame; <kbd>;</kbd> and <kbd>'</kbd> lower and raise it by 5 % |
| Rotation | turns the brush shape |
| Brush type | Circle, Circle Soft, Circle Hard, Spike, Gaussian, Square, Square Hard, Diamond, Flat, Ring, Star, Star 4, Blob, Noise, Noise Fine, Scatter |
| Auto-Adjust Prefab Height | prefabs ride up and down with the terrain you change |
| Flatten to height | Flatten only: flatten to a fixed height. <kbd>Alt</kbd>+click copies the height under the cursor into the field without changing the terrain; <kbd>Ctrl</kbd>+click copies it and starts flattening; <b>Sea level</b> sets 0 m |
| Stamp: Shape / Load PNG… / Height / Subtract / Fade edges | MeshStamp only: one hill, mountain, mesa, island, lake, valley or crater (or your own greyscale PNG) per click; the settings are remembered for next time |
| Stamp: Load model… / Selected prefab | stamp the shape of a 3D model (.obj, .glb, .gltf) or of the selected prefab: its top surface seen from above, at its own size and height |
| Recent stamps | the last 12 custom stamps you stamped with (PNG, models, prefabs), newest first with a picture of their shape; click one to use it again with the settings it had, right-click or <b>Remove</b> takes it off the list. Kept when you restart |
| Advanced Options | opens Brush Options (strength, snapping, scatter and fill) |

> **Tip:** Keys while sculpting: <kbd>1</kbd>–<kbd>0</kbd> pick the first ten operations, <kbd>&#91;</kbd> / <kbd>&#93;</kbd> change the size, <kbd>W</kbd> rotates the brush 15°.

> **Tip:** Smooth, Sharpen, Erode and RidgeErode stay fast at any size, even with a brush over the whole map.

> **Tip:** Clone Stamp: <kbd>Alt</kbd>+click sets the source, then paint. Bridge: click point A, then point B.

> **Tip:** Strokes are solid at any speed, even with a size 1 brush: every cell the cursor passes over is changed, and the brush lands on the cell under the cursor, on steep slopes too.

<img src="anim/sculpt.webp" alt="Raising and smoothing a hill with the Terrain Tool">

<sub>Raising and smoothing a hill with the Terrain Tool</sub>

<img src="../help/img/terrain_tool.webp" alt="The Terrain Tool window">

<sub>The Terrain Tool window</sub>

<img src="../help/img/terrain_stamp_recent.webp" alt="MeshStamp with a model, a prefab and a PNG in the Recent stamps list">

<sub>MeshStamp with a model, a prefab and a PNG in the Recent stamps list</sub>

<a name="tools-painter"></a>

## Terrain Painter

<b>Tools</b> ▸ <b>Terrain Painter</b> &nbsp; <kbd>G</kbd>

Paint the ground textures (splat), biomes, holes (alpha) and topology.

1. Press <kbd>G</kbd>.
2. Choose the <b>Layer</b>: Splat, Biome, Alpha, Topology, Custom Topology or Water Map (see <a href="tools-modes.md#tools-watermap">Water Map</a>).
3. Choose the <b>Paint Tool</b> and the <b>Channel</b> (e.g. Grass, Arctic, Road).
4. Set size, opacity and rotation and paint with the left mouse button; <kbd>Alt</kbd> inverts.
5. While painting Biome or Topology the terrain shows the layer colours (topology in red) so you see exactly what you paint.
6. Custom Topology: the first time you pick an unused flag (Unused0…Unused30) Rust Build asks for a name and a colour. The flag is then drawn on the terrain in that colour while you paint (the other named flags fainter).

| Control | What it does |
| --- | --- |
| Layer | Splat (8 textures), Biome (Arid, Temperate, Tundra, Arctic, Jungle), Alpha (holes for caves and tunnels), Topology (31 flags), Custom Topology |
| Paint Brush / Erase | paint, or erase alpha and topology |
| Blend | soften texture edges (splat, biome) |
| Replace | replace one channel with another (pick the source first) |
| Cliff | Splat only: paint where you want cliffs; when you let go, the ticked cliff steps (Coastal Cliffs … Cliffs Jutting Arctic) place their cliff prefabs on the painted area as the generator does. It also paints rock and the Cliff topology (rock by slope: none below 30°, full at 50°). Needs steep ground and the Rust client folder; paint and cliffs are one undo step |
| Cond. Paint / Cond. Erase | only where the conditions below match |
| Cap Opacity | stop at the opacity value instead of building up to 100 % |
| Size | 1–5000 cells of the layer you paint |
| Conditions &amp; Layer Ops ▸ | height and slope limits, splat / biome / topology conditions (click to cycle ignore, must-have +, must-not −) |
| Apply to Whole Map | run the conditional paint or erase on the whole map (one undo step) |
| Topology layer: Clear / Fill / Invert / Copy to | whole-map operations on one topology flag |
| Replace layer (whole map) | From → To on the whole splat or biome layer |

> **Tip:** Alpha is on/off: Paint cuts the terrain away (for cave and tunnel entrances), Erase restores it.

> **Tip:** <kbd>1</kbd>–<kbd>8</kbd> pick the channel while painting.

> **Tip:** Every tool paints along the whole stroke, however fast you move: a size 1 brush leaves an unbroken line one cell wide, and the cell painted is always the one under the cursor.

<img src="anim/paint.webp" alt="Painting topology with the red overlay">

<sub>Painting topology with the red overlay</sub>

<img src="../help/img/painter.webp" alt="Terrain Painter with Conditions &amp; Layer Ops">

<sub>Terrain Painter with Conditions &amp; Layer Ops</sub>

<a name="tools-watermap"></a>

## Water Map

<b>Tools</b> ▸ <b>Terrain Painter</b> ▸ <b>Layer: Water Map</b>

See and paint the water heights stored in the map: lakes, rivers, and water that stands above the sea by mistake.

A map stores a water height for places with lakes and rivers. The game uses the higher of that height and the sea, so a height left over open sea lifts the water there. Where nothing is stored there is only the sea.

1. Press <kbd>G</kbd> for the Terrain Painter and choose <b>Layer ▸ Water Map</b>. The stored water is drawn at its height: <b>cyan</b> inland, <b>blue</b> at sea level, <b>red</b> where it is raised over the sea.
2. Choose the <b>Paint Tool</b>, set its height and paint with the left mouse button. <kbd>Alt</kbd> erases.
3. <b>A river</b>: choose <b>Above Terrain</b>, set how far the water stands above the ground and follow the river bed with the middle of the brush.
4. <b>Raised sea</b>: click <b>Go to Next Raised Spot</b>, choose <b>Flatten</b>, click <b>Sea Level</b> and paint over the red. Or let <a href="tools-gen-sub.md#gen-double">Double Check Work</a> find and fix all of them.

| Control | What it does |
| --- | --- |
| Paint at Height | store water at the <b>Height</b>, for example for a lake |
| Above Terrain | store water this far above the ground |
| Flatten | bring stored water to the <b>Height</b>; places without stored water stay empty |
| Erase | remove stored water |
| Height / Sea Level / Pick | the height in metres above the sea; <b>Sea Level</b> sets 0; <b>Pick</b> takes it from the next place you click |
| Level from bank to bank | the ground under the middle of the brush sets the height for its whole width. Off: every point stands the same distance above its own ground |
| Only where the ground is lower | leave ground that stands above the water alone, so a big brush fills a lake up to its shore |

> **Tip:** <b>View ▸ Overlays ▸ Water Map</b> shows the stored water without the painter.

> **Tip:** The panel shows the stored water and the ground height under the mouse.

> **Tip:** Every stroke is one undo step, and it is sent to your co-op partners.

> **Tip:** This is the water players swim in and drink from. The river you see is drawn from the river path: see <a href="tools-paths-sub.md#tpath-tools">Path Tools</a>.

<img src="../help/img/watermap_river.webp" alt="Painting a river 2 m above the terrain">

<sub>Painting a river 2 m above the terrain</sub>

<img src="../help/img/watermap_raised.webp" alt="Red: water left standing above the sea">

<sub>Red: water left standing above the sea</sub>

<a name="tools-sampler"></a>

## Terrain Sampler

<b>Tools</b> ▸ <b>Terrain Sampler</b> &nbsp; <kbd>I</kbd>

Point at the terrain and see everything the map stores there: height, slope, water, ground textures, biome, topology and more.

1. Press <kbd>I</kbd> (or choose <b>Tools ▸ Terrain Sampler</b>). The Terrain Sampler window opens.
2. Move the mouse over the terrain: the window reads the point under the cursor as you go.
3. Click to pin the reading. An orange marker shows the pinned point and the numbers stay put while you look around; they update if you paint, sculpt or undo there. Click somewhere else to pin a new point, or press <b>Unpin</b> to go back to following the cursor.
4. Press <b>Copy</b> to put the reading on the clipboard as text, for example to paste into a note or a message.

| Control | What it does |
| --- | --- |
| Position | the position in game coordinates (as at the bottom of the view and in the Inspector) and the grid cell |
| Height / Slope | ground height in metres above sea level and the steepness in degrees |
| Water | dry, or underwater and how deep; maps with lakes and rivers also show their water height |
| Alpha | whether the terrain is shown or cut away (a hole for a cave or tunnel entrance) |
| Splat | all 8 ground textures in percent, the strongest first; textures that aren't there are listed on one line |
| Biome | Arid, Temperate, Tundra, Arctic and Jungle in percent |
| Topology | every topology flag set at the point (e.g. Beach, Road, Forest, Tier1), plus your custom topology flags |
| Nearby | the prefab under the cursor, the nearest road / rail / river / powerline with its distance (and whether you are on it), the nearest monument and the nearest prefab |
| Map cells | which cell of each layer you are reading, with the raw values |
| Follow the cursor | untick to read only where you click |

> **Tip:** The numbers are exactly what the Terrain Painter changes at that spot, on any map size: use the sampler to check a brush stroke or a generated map.

> **Tip:** <kbd>Esc</kbd> or another tool closes the sampler. Co-op viewers can use it too: it changes nothing.

<img src="../help/img/sampler.webp" alt="The Terrain Sampler pinned on a road">

<sub>The Terrain Sampler pinned on a road</sub>

<a name="tools-triggers"></a>

## Triggers And Colliders

<b>Tools</b> ▸ <b>Triggers And Colliders</b>

Fly the camera through the map and see the trigger volumes and colliders it is inside or touching.

1. Choose <b>Tools ▸ Triggers And Colliders</b>. It has no key by default; give it one in Preferences ▸ Keybindings.
2. Fly the camera. Every 0.25 s the list follows it; a shape is listed while the camera is inside it or within 0.35 m of its surface.
3. Read a row across: <b>Kind</b> says Trigger or Collider, <b>Shape</b> says Box, Sphere, Capsule or Mesh, then the prefab or monument, its layer, and <b>Camera</b> with how deeply the camera is inside it or how far away it is.
4. Hover a row to see its path and world size. <b>Copy list</b> puts the camera position and every row on the clipboard as text.

| Control | What it does |
| --- | --- |
| Kind | Trigger for trigger / environment / radiation volumes, Collider for solid collision shapes |
| Shape | Box, Sphere, Capsule, or Mesh (mesh colliders use their bounds) |
| Prefab / Monument | the placed prefab or the monument that owns the shape |
| Layer | the collision layer stored with the shape |
| Camera | inside by N m, or N m away from the surface; negative values are inside |
| Copy list | copies the camera position, kind, shape, owner, layer and distance of every row |
| Close | hides the window; opening the menu item again keeps the same window |

> **Tip:** Monument radiation spheres, terrain and water triggers, prevent-building boxes, prefab colliders and trigger volumes placed since the map was opened are all read, with their scaled world size.

> **Tip:** The window is read-only: it changes neither the map nor the selection, and works for co-op viewers too.

> **Tip:** Mesh colliders are checked against their bounds, not their exact triangles, so a concave mesh can show as touching inside the box around it.

<a name="tools-brush"></a>

## Prefab Brush

<b>Tools</b> ▸ <b>Prefab Brush</b> &nbsp; <kbd>F18</kbd>

Paint prefabs onto the terrain: forests, rocks, debris. The brush paints from a list of prefabs, each with its own settings.

1. Open the Prefab Brush and press <b>Add prefab…</b>.
2. Search for a prefab (e.g. <i>rock quarry</i>), click it and set its <b>Weight</b> (how often it is picked), <b>Scale min / max</b>, <b>Random yaw</b> with a <b>from / to</b> angle range, optional <b>Tilt X / Z</b> up to <b>Tilt max</b>, <b>Align to slope</b>, <b>Height offset</b> and <b>Spacing</b> (minimum distance to other copies of it). Press <b>Add to list</b>.
3. Repeat to mix several prefabs. Each row shows its share of the painted prefabs; untick a row to leave it out, <b>Edit</b> changes its settings, <b>✕</b> removes it.
4. Set the <b>Brush radius</b>, <b>Prefabs per stamp</b> (density) and <b>Stroke spacing</b> (how far the cursor moves between stamps). A green ring shows the brush on the terrain.
5. Drag on the terrain to paint. Hold <kbd>Shift</kbd> (or tick <b>Erase mode</b>, the ring turns red) to remove the list's prefabs under the brush. Each stroke is one undo step.

| Control | What it does |
| --- | --- |
| Add prefab… / Clear list | the brush list |
| Edit / ✕ / tick box | change, remove or switch off a row |
| Brush radius, Prefabs per stamp, Stroke spacing | where and how densely the prefabs land |
| Erase mode | remove the list's prefabs instead of painting (or hold <kbd>Shift</kbd>) |
| Spawn filter | only stamp where the splat, biome or topology matches (any / all / none) |
| brush preset name, Save preset, Load, ↻ | save and reload the list with its settings |

<img src="anim/prefab_brush_stroke.webp" alt="One stroke of the Prefab Brush with four trees and bushes in the list">

<sub>One stroke of the Prefab Brush with four trees and bushes in the list</sub>

<a name="tools-planner"></a>

## Building Planner

<b>Tools</b> ▸ <b>Building Planner</b>

Build bases block by block with Rust's own socket and placement rules, on the ground or floating in the air.

1. Open <b>Tools ▸ Building Planner</b> (it has no key by default; give it one in Preferences ▸ Keybindings).
2. Pick a block (foundations, walls, doorways, floors, stairs, roofs…) and a <b>Grade</b> (Twigs, Wood, Stone, Metal, TopTier).
3. Aim: like the game's planner, the aim is a ray from the camera that reaches 20 m (the game's reach is 4 m; set it with <b>Reach</b>) and stops at the first solid thing it hits (terrain, a building block, a rock, a prefab). When nothing is that close the ghost floats at the end of the reach: look far away and it lifts off the ground, look up and it floats above you. The ghost is green where Rust would allow it and red with the reason where it wouldn't (a floating ghost is always red).
4. A first foundation on the terrain sits flush with the ground. Raise it with <kbd>PgUp</kbd> / <kbd>PgDn</kbd>, <kbd>Shift</kbd>+wheel or <b>Foundation height</b>: like in the game it stays green while its bottom corners are still in the ground and its top isn't buried — on flat ground from flush up to about 2.6 m. The panel shows the heights allowed where you aim.
5. Left-click to build; <kbd>R</kbd> rotates, <kbd>&#91;</kbd> / <kbd>&#93;</kbd> change block, <kbd>1</kbd>–<kbd>5</kbd> change grade.
6. Turn on <b>View ▸ Show Sockets</b> to see the free sockets.

| Control | What it does |
| --- | --- |
| Grade → selection | give every selected block the chosen grade (one undo step) |
| Refresh joins | update corners, trims and roof joins (after loading a map) |
| Ignore placement rules (snap only) | snap without the rule checks; also lets you place the floating ghost and lift foundations off the ground (below) |
| Foundation height | with the rules on: how high a foundation placed on the terrain stands above the aimed ground (<kbd>PgUp</kbd> / <kbd>PgDn</kbd> ±0.25 m, <kbd>Shift</kbd>+<kbd>PgUp</kbd> / <kbd>PgDn</kbd> ±0.75 m, <kbd>Shift</kbd>+wheel); green inside the game's allowed band |
| Height above ground | with Ignore placement rules: how high above the ground under the cursor the ghost sits (<kbd>PgUp</kbd> / <kbd>PgDn</kbd> ±1 m, <kbd>Shift</kbd>+<kbd>PgUp</kbd> / <kbd>PgDn</kbd> ±3 m, <kbd>Shift</kbd>+wheel ±0.5 m) |
| Absolute Y (flat) | use a flat level at a fixed world height instead (the field then shows <i>Height: world Y</i>) |
| Last block's level | switch to the flat level through the bottom of the block you placed last, to carry on building there |
| Reach (0 = game's) | how far from the camera the planner reaches: 20 m to start with, up to 1000 m; 0 is the game's 4 m. Remembered between sessions; play mode always uses the game's 4 m |
| Close | leave the planner (<kbd>Esc</kbd>) |

> **Tip:** Without <i>Ignore placement rules</i> the game's rules apply, so nothing can be placed floating in the air: blocks snap only to sockets in front of what you aim at (never through a wall or floor), and foundations need the terrain or a rock under them, not the top of a building or a deployable.

> **Tip:** The red messages: <i>Out of reach — not on the ground</i> (nothing within reach: the ghost floats), <i>Not on the ground</i> (aimed at something that isn't ground or a socket), <i>No socket fits here</i>, <i>Socket occupied</i>, <i>Not in terrain</i> (a foundation in the air), <i>Too deep in terrain</i>, <i>Not enough space (…)</i>, <i>Too close to …</i>, <i>Invalid angle</i>.

> **Tip:** You can also build while walking around in play mode: hotbar slot 7, the <b>Building Plan</b> (see <a href="tools-modes.md#tools-play-items">Play mode items</a>).

> **Tip:** Blocks are saved as standard building blocks and keep their grade and height.

> **Tip:** Not modelled: stability, building privilege and wallpaper. The plain mouse wheel still changes the fly speed.

#### Building in the air

1. Tick <b>Ignore placement rules (snap only)</b>.
2. Raise the ghost with <kbd>PgUp</kbd> (or type a height, or hold <kbd>Shift</kbd> and turn the mouse wheel). A yellow line with a disc drops from the ghost to the ground so you can see where it is.
3. Left-click to place a foundation in the air, then keep building on its sockets as usual: walls, floors and more foundations snap to the floating blocks.
4. For a level platform tick <b>Absolute Y (flat)</b>, or press <b>Last block's level</b> after the first block.

<img src="../help/img/planner_float.webp" alt="Ignore placement rules: the ghost 6 m above the ground, with the yellow guide line">

<sub>Ignore placement rules: the ghost 6 m above the ground, with the yellow guide line</sub>

<img src="anim/building_planner.webp" alt="A small base built with the Building Planner">

<sub>A small base built with the Building Planner</sub>

<a name="tools-bskins"></a>

## Building skins and wallpaper

<b>Tools</b> ▸ <b>Building Planner</b>

Give building blocks the game's building skins — Frontier and Gingerbread (wood), Adobe, Brick, Brutalist, Jungle and Crypt (stone), Shipping Container in 16 colours (metal), Space Station (top tier) — and put wallpaper on walls, flooring on floors and foundations, and ceilings under floors and roofs. The editor draws them with the game's own models and textures. The <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> puts them on the buildings on your server.

1. Open <b>Tools ▸ Building Planner</b> and open its <b>Skins &amp; wallpaper</b> section.
2. Pick the <b>Grade</b>, then a <b>Skin</b> for it. Each grade remembers its own skin, like the game's skin choice. For the Shipping Container pick a <b>Container colour</b> (or Random).
3. Pick wallpapers: <b>Wall, soft side</b> and <b>Wall, hard side</b> (the two faces of a wall), <b>Flooring</b> (top of floors and foundations) and <b>Ceiling</b> (under floors and roofs). Every list shows the game's wallpapers with their icons; <b>Plain</b> is the plain wallpaper, <b>None</b> removes it.
4. Build: new blocks get your choices straight away.
5. To change blocks you already built, tick <b>Paint mode</b> and click them, or select them and click <b>Apply → selection</b>. Choices left on <i>leave as is</i> don't change anything; <b>Clear → selection</b> gives the selected blocks their normal look again.
6. One block at a time: select it and use the <b>Skin</b>, <b>Container colour</b> and wallpaper rows in the Inspector.
7. A wallpaper that isn't in the lists (for example a workshop wallpaper): pick <b>Custom ID…</b> at the end of a wallpaper list and type its skin ID (numbers only). It shows as <i>Custom &lt;number&gt;</i> in every list from then on. The editor draws the plain wallpaper for it; on your server the plugin puts the real one on.
8. Save the map. Every change is one undo step.

| Control | What it does |
| --- | --- |
| Skin | the building skin for the chosen grade; a block keeps it when you change its grade, but only shows it at the grade the skin belongs to (as in the game) |
| Container colour | the Shipping Container's colour: Random lets the server pick one, like the game |
| Wall, soft / hard side | the wallpaper on each face of walls, doorways, windows, half and low walls |
| Flooring / Ceiling | the top of floors and foundations / the underside of floors and roofs |
| Paint mode | clicking a building block gives it the choices instead of building |
| Apply / Clear → selection | the choices, or the normal look, on every selected building block |

> **Tip:** Building blocks keep the skin and wallpaper when you move, rotate or change their grade.

> **Tip:** In co-op everybody sees skin and wallpaper changes straight away; view-only players can't change them.

> **Tip:** The Shipping Container colour paints the outside of metal blocks that have the Shipping Container skin, close to the game's colour. Other grades never take it: change a block to stone and the colour is gone.

> **Note:** Blocks with a skin, colour or wallpaper are saved as real building blocks that the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a> finishes on your server (grade, skin, wallpaper; it also keeps them standing and stops them decaying): without the plugin they stay Twigs. Blocks without them are saved as before and look the same on every server.

> **Note:** Saving the map in another map editor removes the skins and wallpapers. Maps saved with an older Rust Build: open and save them again so the plugin can put the wallpaper on.

<img src="../help/img/bskin_planner.webp" alt="Skins &amp; wallpaper in the Building Planner: a stone wall painted Brick keeps its wallpaper; floors with flooring">

<sub>Skins &amp; wallpaper in the Building Planner: a stone wall painted Brick keeps its wallpaper; floors with flooring</sub>

<img src="../help/img/bskin_skins.webp" alt="Every building skin: the four grades, then Frontier, Gingerbread, Adobe, Brick, Brutalist, Crypt, Jungle, Shipping Container and Space Station">

<sub>Every building skin: the four grades, then Frontier, Gingerbread, Adobe, Brick, Brutalist, Crypt, Jungle, Shipping Container and Space Station</sub>

<a name="tools-boatplanner"></a>

## Boat Building Planner

<b>Tools</b> ▸ <b>Boat Building Planner</b>

Build player boats on the sea from the game's boat pieces, with Rust's socket rules. The boats are saved with the map, and the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> launches them as real, floating player boats when the server starts for the first time.

1. Open <b>Tools ▸ Boat Building Planner</b> (it has no key by default; give it one in Preferences ▸ Keybindings) and fly to the sea.
2. Pick <b>Square Hull</b> or <b>Triangle Hull</b> and aim at the water: the hull sits on the sea like on a Boat Building Station's netting and turns with your view. Left-click to start a new boat. The water must be deep enough for the hull, and a new boat can't overlap another one.
3. Add more hulls, floors, walls, doorways, windows, low walls and stairs: they snap to the boat's sockets like in the game (green = allowed, red = blocked with the reason). Boat blocks are always wood, like in the game.
4. Put the parts on: the <b>Steering Wheel</b>, <b>Sail</b>, <b>Small Engine</b>, <b>Cannon</b>, <b>Small Ramp</b> and <b>Plank</b> stand on a deck (the top of a hull or a floor), the <b>Anchor</b> goes on a hull's anchor socket and the <b>Boat Door</b> into a boat doorway. <kbd>R</kbd> turns a part 45°.
5. <kbd>X</kbd> removes the boat part under the cursor; <kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes every step. <kbd>&#91;</kbd> / <kbd>&#93;</kbd> change the piece, <kbd>Esc</kbd> leaves the planner.
6. Save the map. Put the <a href="tools-entities-sub.md#te-plugin">server plugin</a> on your server and start it with the map: the boats are launched on the first start.

| Control | What it does |
| --- | --- |
| Blocks (wood) / Parts | the pieces this Rust version has; the list is read from the game files |
| Rotate (R) | turn the piece: walls and stairs by the game's steps, parts 45° |
| Ignore placement rules (snap only) | place pieces on sockets without the space and water checks |
| Boats on this map | every boat with its blocks and parts; green <i>ready</i> when it has blocks, a steering wheel and a sail or engine, all joined together — what the game asks for before a boat can be finished. Hover for the reasons when it isn't |
| Select | select the whole boat: move it with the gizmo, <kbd>Del</kbd> removes it |
| Go to | fly the camera to the boat |
| Delete | delete the whole boat (one undo step) |
| Preview floating | the boats bob gently on the sea; any edit ends the preview |
| Close | leave the planner (<kbd>Esc</kbd>) |

> **Tip:** Clicking any part of a boat outside the planner selects the whole boat, so it moves and deletes as one.

> **Tip:** The boat's front is the way the steering wheel faces, like in the game.

> **Tip:** Boats are kept in the map's Rust Build data, not as loose prefabs: a server without the plugin simply has no boats instead of half-built pieces in the sea.

> **Tip:** The game allows up to 180 blocks and 120 parts per boat; the list warns when a boat is over that.

> **Tip:** Not modelled: stability, the ladder that hangs on the outside of a hull, fuel and cannon ammunition.

<img src="../help/img/boat_planner.webp" alt="The Boat Building Planner with a finished boat in its list">

<sub>The Boat Building Planner with a finished boat in its list</sub>

<img src="../help/img/boat_float.webp" alt="Preview floating: the finished boat on the sea">

<sub>Preview floating: the finished boat on the sea</sub>

<a name="tools-play"></a>

## Play Mode (walk the map)

<b>Tools</b> ▸ <b>Play Mode (walk the map)</b> &nbsp; <kbd>Ctrl</kbd>+<kbd>P</kbd>

Walk your map with Rust's real colliders: climb ladders, open doors, swim, explore monuments, in first or third person.

1. Fly the camera above the spot where you want to start and press <kbd>Ctrl</kbd>+<kbd>P</kbd>. You start on the first floor straight below the camera with room to stand: a roof, the floor of a room, a rock or the terrain. Over deep water you start on the nearest shore (up to 150 m away), otherwise swimming at the surface.
2. Walk with <kbd>W</kbd> <kbd>A</kbd> <kbd>S</kbd> <kbd>D</kbd>, <kbd>Shift</kbd> runs, <kbd>Space</kbd> jumps or swims up, <kbd>C</kbd> crouches. A jump lifts you about 1.2 m, enough to get onto low walls, crates and low foundations like in the game.
3. Press <kbd>V</kbd> to switch to <b>third person</b>: the camera orbits behind your player model and moves in when a wall is in the way. <kbd>V</kbd> again goes back to first person.
4. Press <kbd>E</kbd> at doors, hatches, vents and elevators to open them.
5. <kbd>N</kbd> (or double <kbd>Shift</kbd>) toggles noclip flying; <kbd>F</kbd> switches the flashlight on or off; <kbd>T</kbd> adds an hour.
6. <kbd>Esc</kbd> or <kbd>Ctrl</kbd>+<kbd>P</kbd> returns to the editor (doors, spawns and circuits reset).

> **Tip:** The top right shows <i>Play Mode (x, y, z)</i>: your position, for notes and bug reports.

> **Tip:** The scientists of your <a href="tools-paths-sub.md#tpath-npc">NPC patrols</a> walk their paths in play mode and fight you when you get too close or shoot them; your health then shows at the bottom left.

> **Tip:** Your player model is the Rust player in the outfit you pick in <b>Preferences ▸ Appearance</b> (see <a href="preferences.md#prefs-appearance">Appearance</a>). It is animated like in the game: idle, walking and running in every direction, sprinting, crouching, jumping, falling, swimming, climbing ladders and flying in noclip.

> **Tip:** All play mode keys can be changed in Preferences ▸ Keybindings (group <i>Play Mode</i>).

> **Tip:** In a co-op session everyone can walk the map together: players bump into each other and can hit each other (see <a href="menu-coop.md#coop-play">Play mode together</a>).

<img src="../help/img/play_third.webp" alt="Third person (V): the animated player model">

<sub>Third person (<kbd>V</kbd>): the animated player model</sub>

<img src="../help/img/play_mode.webp" alt="Play mode with the hotbar at the bottom">

<sub>Play mode with the hotbar at the bottom</sub>

<a name="tools-play-items"></a>

## Play mode: hotbar, trees, ores, barrels and crates

<b>Tools</b> ▸ <b>Play Mode (walk the map)</b>

Use Rust's tools on the things a server would spawn: chop trees, mine ores, break barrels, open crates and pick up collectables.

1. Generate the spawns first: <b>View ▸ Overlays ▸ Server Spawns…</b> ▸ <b>Generate</b> (see <a href="menu-view.md#view-spawns">Server Spawns</a>).
2. Enter play mode. The hotbar at the bottom holds the hand, rock, hatchet, pickaxe, torch, flashlight, Building Plan, revolver and spray can: press <kbd>1</kbd>–<kbd>9</kbd> or turn the mouse wheel to pick one. The torch burns with the game's flame, embers, smoke and flickering light; the flashlight shines the game's beam.
3. Aim at something: the text under the crosshair names it.
4. Hold the hatchet and click <kbd>LMB</kbd> on a tree: after a few hits it falls and leaves a stump. The pickaxe mines ore nodes; the rock, hatchet, pickaxe and torch break barrels.
5. Press <kbd>E</kbd> on a crate, trash pile or dropped loot bag: the loot window lists what is inside (rolled from the game's own loot tables, or from the custom loot profile you gave the crate); <kbd>E</kbd> again takes everything. <kbd>E</kbd> on mushrooms, hemp, stones and other collectables picks them up.

| Control | What it does |
| --- | --- |
| Hatchet | trees and logs (about 10 hits per tree); also barrels |
| Pickaxe | stone, metal and sulfur ore nodes (about 10 hits); also barrels |
| Rock | everything, slowly |
| Torch | light for caves and night, with the game's flame; it can hit too |
| Flashlight | the game's beam (about 35 m) while you hold it; <kbd>F</kbd> switches it on or off with any item in hand |
| Building Plan (7) | build from the player's view (below) |
| Revolver (8) | shoots up to 300 m: hunting, and fights in co-op; 8 shots, <kbd>R</kbd> reloads |
| Spray Can (9) | <kbd>LMB</kbd> sprays on what you look at, <kbd>R</kbd> picks the spray; when you leave play mode you keep or remove the sprays (see <a href="tools-entities-sub.md#te-sprays">Spray decals</a>) |
| Hand | use and pick up only |

> **Tip:** Door barricades and the blocked passages in monuments (Military Tunnel, Missile Silo) can be broken too: aim at one, the text shows its health, then hit it with a rock, hatchet, pickaxe or torch until it is gone. Blocked passages fall apart in stages like in the game. They are back when you leave play mode.

> **Tip:** <kbd>E</kbd> opens only real doors, hatches and gates; walls and garage panels that only look like doors stay shut.

> **Tip:** Barrels and crates you placed yourself work too, not only the Server Spawns.

> **Tip:** Felled trees, mined ores and looted crates are only for testing: they come back when you leave play mode or regenerate the spawns and are not saved in the map (blocks from the Building Plan are).

> **Tip:** In a co-op session they are shared with everyone and come back after the host's respawn time instead (see <a href="menu-coop.md#coop-world">Simulations and Server Spawns together</a>).

#### Building Plan (slot 7)

1. Press <kbd>7</kbd>: you hold the Building Plan and a ghost block (a foundation to start) shows where you look, green or red with the reason, with the same rules as the <a href="tools-modes.md#tools-planner">Building Planner</a>.
2. Aim within reach (about 4 m, like in the game) and click <kbd>LMB</kbd> to build. Look further away or up and the ghost floats red in front of you at the end of your reach.
3. <kbd>R</kbd> rotates (<kbd>Shift</kbd>+<kbd>R</kbd> the other way). <kbd>RMB</kbd> or <kbd>&#91;</kbd> / <kbd>&#93;</kbd> change the block (<kbd>Shift</kbd>+<kbd>RMB</kbd> goes back). <kbd>G</kbd> changes the grade (Twigs, Wood, Stone, Metal, TopTier).
4. A new block is solid at once: walk on the foundation or up the stairs you just built.

Blocks you build this way are real map changes, like with the Building Planner: they stay on the map when you leave play mode, and each block is one undo step.

<img src="../help/img/play_plan.webp" alt="Building Plan (slot 7): the foundation is green where it can be built">

<sub>Building Plan (slot 7): the foundation is green where it can be built</sub>

<img src="anim/play_chop.webp" alt="Chopping a tree with the hatchet">

<sub>Chopping a tree with the hatchet</sub>

<img src="../help/img/play_loot.webp" alt="Looting a food crate: E takes everything">

<sub>Looting a food crate: <kbd>E</kbd> takes everything</sub>

<a name="tools-play-io"></a>

## Play mode: test IO circuits and puzzles

<b>Tools</b> ▸ <b>Play Mode (walk the map)</b>

Electricity works in play mode with the game's rules, both for the wiring you made and for the circuits inside monuments: flip switches, press buttons, swipe cards and watch lights and doors react.

1. Wire your circuit in the editor (see <a href="tools-entities-sub.md#te-io">IO entities and wiring</a>), or walk to a monument puzzle.
2. Enter play mode and aim at an IO entity: the text under the crosshair shows its name, whether it has power and what <kbd>E</kbd> does.
3. Press <kbd>E</kbd> to do what the prompt says, like in the game: <i>E: turn on</i> a switch, <i>E: press button</i>, <i>E: start timer</i>, <i>E: swipe card</i> at a card reader (the right colour is used automatically), <i>E: insert fuse</i> / <i>E: remove fuse</i> at a fuse box, or turn a generator on.
4. Hold <kbd>E</kbd> on a wheel switch to turn it: the blast door it is linked to opens bit by bit. Let go and the door slowly closes again and turns the wheel back, as in the game.
5. Watch the result: lights switch on (sirens and strobes flash), door controllers open their doors, timers count down, counters count. A button gives power for its press time, then lets go.
6. Press <kbd>O</kbd> to show every wire: green carries power, red has none. Press <kbd>O</kbd> again to hide them.
7. Pressure pads and laser detectors fire when you walk onto or through them.

| Control | What it does |
| --- | --- |
| Power | generators, solar panels, wind turbines, batteries, fuse boxes |
| Logic | switches, buttons, timers, AND / OR / XOR, splitters, branches, blockers, combiners, counters, memory cells, RF broadcasters and receivers |
| Sensors | pressure pads, laser detectors, HBHF sensors (by distance), card readers |
| Results | lights of every kind, door controllers and the doors they drive |
| Wheel switches | turn the wheel to open the sliding blast door it is wired to (monument blast doors too); the door rises 3 m in about 8 seconds and closes in 3 |

> **Tip:** Monument puzzles work end to end: power the fuse box, swipe the card and the security door opens.

> **Tip:** Test a puzzle before you try it on a server: for example generator → fuse box → switch and a button into an AND switch → door controller on a door. Nothing opens until the fuse is in, the switch is on and the button is pressed.

> **Tip:** To wire a wheel switch to a blast door, place <i>interactive&#95;wheel</i> and <i>sliding&#95;blast&#95;door</i> from the Prefab Library and connect the wheel's <b>Kinetic Out</b> to the door.

> **Tip:** Industrial conveyors are not simulated. Everything resets when you leave play mode: doors close, fuses and switches go back, nothing is saved in the map.

<img src="../help/img/play_io.webp" alt="Third person in play mode: a switch flipped on, its wires to the lights">

<sub>Third person in play mode: a switch flipped on, its wires to the lights</sub>

<a name="tools-play-cctv"></a>

## Play mode: computer stations and CCTV cameras

<b>Tools</b> ▸ <b>Play Mode (walk the map)</b>

Sit at a monument's computer station and look through its CCTV cameras, like in the game.

1. Walk up to a computer station in a monument (aim at it: the text under the crosshair says <i>Computer Station &#91;E use&#93;</i>).
2. Press <kbd>E</kbd>: the view switches to the first camera, with its name and number at the top left (for example <i>LOCKERROOM 1 / 9</i>).
3. Press <kbd>←</kbd> / <kbd>→</kbd> to switch between the cameras, nearest first.
4. Press <kbd>E</kbd> or <kbd>Esc</kbd> to get up again.

> **Tip:** A station shows the cameras of its own monument (or the ones linked to it); a station with no camera nearby says so.

<img src="../help/img/cctv.webp" alt="A computer station showing a CCTV camera in an underwater lab">

<sub>A computer station showing a CCTV camera in an underwater lab</sub>

---

← [View menu](menu-view.md) · [How-to contents](README.md) · [Tools ▸ Terrain](tools-terrain-sub.md) →
