<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [File ▸ Import](menu-import.md) · [How-to contents](README.md) · [Edit menu](menu-edit.md) →

# File ▸ Export

Height maps, layer images, map pictures and CopyPaste files.

- [Heightmap and Map Image (PNG)](#exp-heightmap)
- [Render Map](#exp-render)
- [Web View (3D HTML)](#exp-webview)
- [Web View of Selection (3D HTML)](#exp-webprefab)
- [Web View of Player Bases (3D HTML)](#exp-webbase)
- [Web View of Demo (3D HTML)](#exp-webdemo)
- [3D Model of Selection (.obj)](#exp-obj)
- [Selection to CopyPaste (.json)](#exp-copypaste)

<a name="exp-heightmap"></a>

## Heightmap and Map Image (PNG)

<b>File</b> ▸ <b>Export</b> ▸ <b>Heightmap (PNG)… · Map Image (PNG)…</b>

A 16-bit height PNG for other tools, or a quick 2048 px picture of the map.

1. <b>Heightmap (PNG)…</b>: choose the file. Height is packed into red (high byte) and green (low byte) so nothing is lost.
2. <b>Map Image (PNG)…</b>: a 2048 px top-down picture in the game's map colours, with the grid when View ▸ Overlays ▸ Map Grid is on.

<a name="exp-render"></a>

## Render Map

<b>File</b> ▸ <b>Export</b> ▸ <b>Render Map (options, grid, labels)…</b>

A server-style map image with every option: layers, roads, monument names, numbered grid, up to 8192 px.

1. Open the window with a map loaded; a preview renders straight away.
2. Pick the <b>Resolution</b> and the <b>View</b> (game colours, or a single layer).
3. Tick the overlays you want and adjust the light and colour sliders; the preview updates after each change.
4. Optionally open <b>Colours ▸</b> to change any colour.
5. Click <b>Export PNG…</b>.

| Control | What it does |
| --- | --- |
| Resolution | 1024 to 8192 px |
| View | Terrain (game colours), Height, Splat, Biome, Topology, Alpha |
| Topology | highlight one topology layer |
| Water, Hill shading | sea and inland water; relief shading |
| Roads, Rails, Rivers, Powerlines, Train tunnels | path overlays |
| Prefabs (dots), Monument markers, Monument names | what's on the map; Monument names also draws the names of your monument markers, with their sizes and colours |
| Grid, Grid labels, Light grid / names | Rust's grid (A0 top-left, 146.3 m cells) |
| Map border, Ocean margin (server) | frame; pad with 1000 m of ocean like the server's map |
| Use biome colours, Biome blend, Biome contrast | biome tint |
| Sun power, Brightness, Contrast, Normal strength | lighting |
| Colours ▸ / Reset colours | every colour, back to the game defaults |

<img src="../help/img/render_map.webp" alt="File ▸ Export ▸ Render Map on a three-island map: grid, monument names, roads, rails and train tunnels">

<sub>File ▸ Export ▸ Render Map on a three-island map: grid, monument names, roads, rails and train tunnels</sub>

<a name="exp-webview"></a>

## Web View (3D HTML)

<b>File</b> ▸ <b>Export</b> ▸ <b>Web View (3D HTML)…</b>

The whole map in 3D in one .html file that runs in any browser, for your website: the terrain with its colours, lakes and rivers, the roads and rails as 3D roads, and the monuments and your placed prefabs with the game's textures. It has the same controls as the other web views and works with a mouse, a keyboard or a touch screen, and it can be embedded in another website.

1. Open the map and choose <b>File ▸ Export ▸ Web View (3D HTML)…</b>.
2. Pick the <b>Terrain detail</b> (height points across the map), the <b>Ground texture</b> size and the <b>Texture quality</b>.
3. Leave <b>Roads, rails and rivers</b>, <b>Monument names</b> and <b>Monuments and placed prefabs</b> ticked or untick them, set the <b>Model detail</b> and the <b>Size limit</b>, then click <b>Export…</b> and choose where to save. The real size and what was kept are shown when it is done.
4. Open the file in a browser or upload it. The camera turns round the map until you take control; click a monument name to turn round it. <b>Fly</b> works like the editor's camera: click for mouse look (Esc gives the mouse back) or hold the right button, WASD to move, E / Space up, Q / C down, Shift fast, wheel for speed. <b>First person</b> (P): WASD, Shift to run, Space to jump, C to crouch, N for noclip; F orbits again. On a phone or tablet: left thumb moves, right thumb looks, pinch with two fingers on the right to move forward and back, with Up / Down (Jump / Crouch) and Run buttons. The game position and grid cell under the mouse are shown at the bottom, and ⛶ shows the page full screen. Under <b>More</b>, <b>Sun</b> turns the sun round the map and <b>Time</b> sets how high it stands, from sunrise to midday.
5. To put it on your website, click <b>Copy embed code</b> and paste the <code>&lt;iframe&gt;</code> into your page's HTML, next to the uploaded .html file.

| Control | What it does |
| --- | --- |
| Terrain detail | Low 512, Medium 1024 (default), High 2048: more detail, a bigger file and a heavier page on phones |
| Ground texture | 1024, 2048 (default) or 4096 px, saved as WebP |
| Texture quality | WebP quality 40–95 (75 by default); 70–80 looks the same from above |
| Roads, rails and rivers | painted on the ground, and the roads and rails also as 3D roads with their textures |
| Monuments and placed prefabs | the monuments' buildings and every prefab placed by hand or from a custom prefab, with the game's textures, without the parts under the ground |
| Model detail | Medium, Low (default) or Lowest (the game's far-away models): the most detail to try. The export goes down a level by itself to stay smooth on phones and within the size limit |
| Size limit | 5 to 80 MB (30 by default): the textures are made smaller and, if that is not enough, the models less detailed until the page fits |
| Copy embed code | copies an <code>&lt;iframe&gt;</code> for the page you exported last |

> **Tip:** Link straight to a spot: add <code>&#35;x,z</code> (game coordinates) or <code>&#35;x,z,radius</code> to the page address, for example <code>map&#95;3d.html&#35;1158,-422,200</code>: the camera turns round that spot.

> **Tip:** Embedded in another page, the view lets the page round it scroll (wheel, or a swipe on a phone) until you click or tap it, so it never traps your visitors.

> **Tip:** The page looks after slow devices by itself: the picture's resolution drops when the frame rate stays low and comes back when there is room, far ground is drawn with less detail, and shadows are redrawn only when the sun, the camera's area or a door moves.

> **Tip:** three.js is loaded from a CDN (jsDelivr), so the page needs internet the first time it opens; everything else is inside the file.

<a name="exp-webprefab"></a>

## Web View of Selection (3D HTML)

<b>File</b> ▸ <b>Export</b> ▸ <b>Web View of Selection (3D HTML)…</b>

The selected monument, custom prefab or prefabs as a textured 3D model in one .html file for your website, made to fit a size limit of 1 to 20 MB. In the page you can look around it, or walk through it in first person the way you can in the editor.

1. Select a monument, or the prefabs of a custom prefab (box select them, or click a group).
2. Choose <b>File ▸ Export ▸ Web View of Selection (3D HTML)…</b>; the window shows what is selected.
3. Set the <b>Size limit</b>, the <b>Model detail</b> and whether you want <b>Normal maps</b> and the <b>Ground around it</b>, then click <b>Export…</b> and choose where to save. The real size and what was kept are shown when it is done.
4. Open the file in a browser or upload it. The camera turns round the model until you take control. <b>Fly</b> works like the editor's camera: click for mouse look (Esc gives the mouse back) or hold the right button, WASD to move, E / Space up, Q / C down, Shift fast, wheel for speed. <b>First person</b> (P): WASD, Shift to run, Space to jump, C to crouch, N for noclip; F orbits again. On a phone or tablet: left thumb moves, right thumb looks, with Up / Down (Jump / Crouch) and Run buttons. The game position is shown at the bottom.

| Control | What it does |
| --- | --- |
| Size limit | 1 to 20 MB (20 by default): the textures are made smaller and, if that is not enough, the model less detailed until the page fits |
| Model detail | Full (the game's closest level of detail), High, Medium or Low. The export goes down a level by itself when the textures would otherwise be under 256 px, and for the biggest monuments uses the game's own far-away stand-in meshes to fit a small limit |
| Normal maps (surface detail) | the materials' normal maps, at half the size of the colour textures |
| Ground around it (terrain textures, holes, sea) | the terrain round the selection drawn the way the editor draws it: its texture layers, biome colours, tunnel holes and the sea |
| Copy embed code | copies an <code>&lt;iframe&gt;</code> for the page you exported last, to put it on another website |

> **Tip:** The textures are the game's own, read at full size from your Rust install whatever the editor's texture size, so they look as sharp as the limit allows.

> **Tip:** Monuments use the same pipes, walls and crates many times: each mesh is stored once and placed where it is used, which keeps big monuments small. For the largest ones (Launch Site) pick 20 MB for sharper textures.

> **Tip:** three.js is loaded from a CDN (jsDelivr), so the page needs internet the first time it opens; everything else is inside the file.

<a name="exp-webbase"></a>

## Web View of Player Bases (3D HTML)

<b>File</b> ▸ <b>Export</b> ▸ <b>Web View of Player Bases (3D HTML)…</b>

Player bases from a server save (.sav) as 3D web pages you can walk through: building blocks in their grade with their building skins and wallpapers, doors that open and close, signs with their pictures, turrets, furnaces, plants and everything else of the base. A base on an iceberg takes the whole iceberg; one under the ground takes the dungeon it is built in, its manhole or entrance and the ground around it.

1. Open the map the server uses, then choose <b>File ▸ Export ▸ Web View of Player Bases (3D HTML)…</b>.
2. Click <b>Open .sav…</b> and pick the server's save file (or open it first with File ▸ Server Save). The save is scanned and every base is listed, biggest first, with its number of blocks and parts, its owner (name and Steam ID), its grid cell and whether it is on an iceberg or under the ground. <b>Order</b> sorts them by owner instead.
3. Tick the bases to export (<b>All</b> / <b>None</b>), set the <b>Size limit</b>, <b>Model detail</b> and <b>Normal maps</b>, then click <b>Export…</b>: one base asks for a file name, several ask for a folder and get one page each.
4. Open a page in a browser: the camera turns round the base until you take control, then it works like the Web View of Selection pages (fly with WASD and the mouse, P for first person). Open and close doors with <b>E</b> in first person, by double-clicking them, or with <b>Use</b> / a double tap on a phone.

| Control | What it does |
| --- | --- |
| Open .sav… | the save of the server that uses the open map; the server's databases next to it (player names, sign pictures) are read too |
| Order | Biggest first, or By owner |
| Size limit, Model detail, Normal maps | as in <a href="menu-export.md#exp-webprefab">Web View of Selection</a> |

> **Tip:** A base is everything that shares a building (its building ID), the parts attached to them (locks, lights) and the player's own things that stand inside it without one.

> **Tip:** Sign and photo pictures come from the server's <code>sv.files</code> database: keep it next to the .sav.

> **Tip:** Exporting builds the base as real nodes in the editor, so it also shows there with its skins and wallpapers.

<a name="exp-webdemo"></a>

## Web View of Demo (3D HTML)

<b>File</b> ▸ <b>Export</b> ▸ <b>Web View of Demo (3D HTML)…</b>

The open demo as one 3D web page that plays it back around one player, for a website: their own avatar and the players near them with their animations, the world around their path, vehicles and doors that move, and the shots as tracers.

1. Open the demo (File ▸ Open Demo…) and click <b>Web View…</b> in the Demo Player (or File ▸ Export ▸ Web View of Demo).
2. Pick the player to <b>Follow</b>, the <b>Time</b> range (or <b>In–Out</b> from the Demo Player), how many <b>Samples</b> a second, which <b>Other players</b> to take along, the <b>Size limit</b> and <b>Model detail</b>, then click <b>Export…</b>.
3. Open the page: it plays the demo and the camera turns round the player until you take control. <b>Third person</b> (1): drag to turn round them, the wheel for the distance. <b>First person</b> (2): their own view with their own aim. <b>Free look</b> (3): WASD and the mouse move and turn the camera, which stays attached to the player so they never walk away from it. <kbd>Space</kbd> plays / pauses, ← → jump 5 s, the bar scrubs, sets the speed and switches to another exported player. On a phone: drag to look, pinch for the distance, a thumb stick in free look.

| Control | What it does |
| --- | --- |
| Follow | the player the camera stays with (the page can switch to the other exported players) |
| Time | the part of the demo; longer is bigger |
| Samples | positions and poses stored 5–20 times a second; the page moves smoothly between them |
| Other players | players who come within 40 / 100 / 250 m of the followed one, or all |
| Size limit, Model detail | as in <a href="menu-export.md#exp-webprefab">Web View of Selection</a> |

> **Tip:** The world is the area round the followed player's path (up to about 1.5 km of travel): the map's prefabs and ground plus the demo's buildings and deployables; what moves or appears in the range (vehicles, doors, held items, things built or broken) moves on the timeline.

<a name="exp-obj"></a>

## 3D Model of Selection (.obj)

<b>File</b> ▸ <b>Export</b> ▸ <b>3D Model of Selection (.obj)…</b>

The selected monument, custom prefab or prefabs as a Wavefront .obj model, either for Blender (with its materials, the game's textures and the ground round it) or for a 3D printer (one solid mesh in millimetres on a base). You choose the detail the same way as for the web view.

1. Select a monument, or the prefabs of a custom prefab (box select them, or click a group).
2. Choose <b>File ▸ Export ▸ 3D Model of Selection (.obj)…</b>. The window shows what is selected and, at the bottom, how many triangles the model has and about how big the file will be.
3. Pick the <b>Use</b> (Blender or 3D printing) and the <b>Model detail</b>, set the options for that use, then click <b>Export…</b> and choose where to save.
4. Blender: use its own <i>Import Wavefront (.obj)</i> with the default settings; the .mtl and the textures folder next to the .obj are found by themselves. A slicer (PrusaSlicer, Cura, Bambu Studio…): open the .obj; it is already in millimetres and stands on the build plate.

| Control | What it does |
| --- | --- |
| Use | <b>Blender (textured)</b>: metres, Y up (Blender's importer turns it Z up), materials and textures. <b>3D printing (solid, no textures)</b>: millimetres, Z up, everything welded into one mesh |
| Model detail | Full (the game's closest level of detail), High, Medium, Low or Lowest (the monument's own far-away stand-in meshes). Medium and lower also leave out small props, which a printer could not print anyway |
| Leave out see-through parts | glass, water, decals and cut-out leaves and fences (flat planes a printer can't print). On by default for 3D printing |
| Ground around it | Blender: the terrain round the selection as its own object, its splat, biome colours and tunnel holes baked into one texture (like the web view), with the roads and rails that cross it |
| Textures up to | Blender: the game's textures are saved as PNG files in a <code>name&#95;textures</code> folder next to the .obj, at most 512, 1024, 2048 or 4096 px |
| Normal maps | Blender: the materials' normal maps (map&#95;Bump, connected as normal maps by Blender's importer) |
| Objects | Blender: one object per prefab, one per mesh, or the whole model as one object |
| Longest side | 3D printing: the model with its base is scaled so its longest side is this long (20 to 2000 mm); the window shows the scale, for example 1:500 |
| Base | 3D printing: <b>Terrain block</b> (the ground under the selection as a closed block, prefabs stand on it as in the game), <b>Flat plate</b> under its footprint, or <b>None</b> |
| Base thickness | 3D printing: how far the base goes below the lowest ground (terrain block) or the model (flat plate) |

> **Tip:** The game's meshes are not all closed shapes, so the slicer may say it repaired the model; that is normal and prints fine. Thin parts (railings, wires) may be too thin at small scales: print bigger or pick Medium or Low detail.

> **Tip:** The textures are the game's own, read at full size from your Rust install whatever the editor's texture size.

> **Tip:** The first comment line of the .obj gives where the model's origin is in the map, so several exports can be lined up in Blender.

<a name="exp-copypaste"></a>

## Selection to CopyPaste (.json)

<b>File</b> ▸ <b>Export</b> ▸ <b>Selection to CopyPaste (.json)…</b>

Save the selected building as a CopyPaste file that the Oxide plugin can paste on a server.

1. Select the building (box-select it, or click one block of a group).
2. Choose the menu item and a file name.
3. Copy the file to <code>oxide/data/copypaste/</code> on the server and paste it with the plugin.

> **Tip:** Grades, IO wires and locks (as children of their door) are written. The origin is the selection centre at the lowest foundation.

---

← [File ▸ Import](menu-import.md) · [How-to contents](README.md) · [Edit menu](menu-edit.md) →
