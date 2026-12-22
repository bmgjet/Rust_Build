<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Tools ▸ Terrain](tools-terrain-sub.md) · [How-to contents](README.md) · [Tools ▸ Entities](tools-entities-sub.md) →

# Tools ▸ Prefabs

Replace, clean up, break apart and create prefabs.

- [Replace Prefabs](#tp-replace)
- [Remove Duplicates](#tp-dupes)
- [Break Prefab into Parts](#tools-break)
- [Generate Text Prefab](#tp-text)
- [Create Prefabs from PNG](#tp-png)
- [Wire / Stretch](#tp-wire)
- [Create Custom Prefab (copy an area)](#tp-capture)
- [Custom prefabs (save the selection)](#tp-custom)
- [Online Custom Prefabs](#tp-online)
- [Find Buried / Floating Prefabs](#tp-buried)
- [Ground Floating Rocks](#tp-floatrocks)
- [Prefabs Near Camera](#tp-nearby)
- [Prefab Test Grid](#tp-grid)

<a name="tp-replace"></a>

## Replace Prefabs

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Replace Prefabs… / Replace All of Type with Clipboard</b>

Swap prefabs for another one, keeping their position, rotation and scale (with optional offsets). The replacement can be chosen inside the tool, so the Prefab Library is not needed.

1. Select the prefabs to replace.
2. Click <b>Replace Prefab…</b> in the Inspector (or open <b>Tools ▸ Prefabs ▸ Replace Prefabs…</b>).
3. Click <b>Choose Replacement…</b>, type a name and pick the new prefab; <b>Use Selected</b> or a double-click sets it. The list includes game prefabs and imported 3D models.
4. Optionally type position / rotation / scale offsets.
5. Click <b>Replace Selected</b> (only the selection) or <b>Replace All</b> (every instance of the selected types).
6. The Prefab Library still works too: arm a prefab there and it is used when the tool has no replacement of its own. Or copy a prefab (<kbd>Ctrl</kbd>+<kbd>C</kbd>), select one of the type to replace and use <b>Replace All of Type with Clipboard</b>.

<a name="tp-dupes"></a>

## Remove Duplicates

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Remove Duplicates…</b>

Find prefabs placed twice at exactly the same spot and remove the extras.

1. Click <b>Scan</b> to count them.
2. Click <b>Remove</b> (keeps the first of each, one undo step).

<a name="tools-break"></a>

## Break Prefab into Parts

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Break Prefab into Parts</b>

Replace a monument (or a custom prefab, PNG-cube group or other group) with the separate prefabs it is built from, so you can edit it piece by piece.

1. Select the prefab.
2. Choose <b>Break Prefab into Parts</b> (or <b>Break prefab</b> in the inspector). Big monuments show a progress window (<kbd>Esc</kbd> cancels).
3. Parts that have no name match are matched by their mesh. If a mesh has no exact match and <i>ask</i> is on, a window shows the part and the candidates: <b>Use selected</b>, <b>Skip</b>, <b>Skip all remaining</b> or <b>Cancel break</b>.
4. The parts arrive as a group (one undo step). Custom prefabs break back into their members.

| Control | What it does |
| --- | --- |
| deep (inspector) | also add prefabs nested inside matched parts (can duplicate geometry) |
| meshes (inspector) | match unnamed parts by their real mesh |
| ask (inspector) | ask when a mesh has no exact match; <i>Remember this choice</i> keeps the answer for the session |

<img src="../help/img/break_ask.webp" alt="Break: choosing a match for a part without an exact mesh match">

<sub>Break: choosing a match for a part without an exact mesh match</sub>

<a name="tp-text"></a>

## Generate Text Prefab

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Generate Text Prefab…</b>

Write words with Rust's sign letters and numbers (a–z, 0–9), the same way other map editors do.

1. Point the camera where the text should go: it is placed in the air <b>5 m in front of the camera</b>, centred on the view and facing you.
2. Open <b>Generate Text Prefab…</b> (the <b>Create Text</b> window) and type the text: letters, digits and spaces. <kbd>Enter</kbd> starts a new line.
3. Optionally set <b>Extra letter spacing</b> (0 = the sign letters' own spacing).
4. Click <b>Generate</b> or press <kbd>Ctrl</kbd>+<kbd>Enter</kbd>. The letters are placed left to right, lines below each other, all selected, as one undo step.
5. Move, rotate or drop them with the gizmo and the Transform tools while they are still selected; <kbd>Ctrl</kbd>+<kbd>G</kbd> groups them.

> **Tip:** The text always faces the camera and stands upright, so it reads correctly from where you stood.

> **Tip:** Upper and lower case give the same letters; characters without a sign letter become spaces (the window says how many).

<img src="../help/img/text_window.webp" alt="The Create Text window with two lines">

<sub>The Create Text window with two lines</sub>

<img src="../help/img/text_result_1.webp" alt="The generated text, 5 m in front of the camera">

<sub>The generated text, 5 m in front of the camera</sub>

<a name="tp-png"></a>

## Create Prefabs from PNG

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Create Prefabs from PNG…</b>

Turn a picture into coloured modding cubes: logos, signs, pixel art.

1. Click <b>Select PNG…</b> (png, jpg, webp, bmp).
2. Set <b>Width / Height</b> in pixels (aspect kept), <b>Smoothing</b> and <b>Likeness</b> (colour tolerance).
3. Untick colours you don't want; set the <b>Scale</b> (metres per pixel, cube thickness).
4. Leave <b>Merge into fewer, bigger cubes</b> ticked: each colour is covered with as few big cubes as possible. <b>Turned cubes for slanted edges</b> turns cubes along slopes and diagonal lines instead of building them from many small steps; <b>Edge tolerance</b> sets how far a turned cube may reach over the next colour (higher = fewer cubes, rougher edges).
5. Watch the preview (it shows the cubes themselves) and the count before → after, then <b>Place at screen centre</b>, <b>Save as custom prefab</b>, or <b>Save + place with mouse</b>.

> **Tip:** Up to 20,000 cubes. Anything that stops you placing (too many cubes, fewer than 2 colours, no image) shows in red above the buttons, with what to change.

> **Tip:** Turned cubes need the same Scale X and Z, and work on images up to 300 × 300 pixels.

<img src="../help/img/png_prefabs.webp" alt="Create Prefabs from PNG with its live preview">

<sub>Create Prefabs from PNG with its live preview</sub>

<a name="tp-wire"></a>

## Wire / Stretch

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Wire / Stretch</b> &nbsp; <kbd>F19</kbd>

A wire prefab stretched between two points (cables, ropes).

1. Turn the tool on.
2. Click point A (a yellow marker appears), then point B. One undo step. On a pole, roof or wall the wire ends where you click, on bare ground 2 m above it.

<a name="tp-capture"></a>

## Create Custom Prefab (copy an area)

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Create Custom Prefab…</b>

Copy a whole area (prefabs <i>and</i> terrain: height, textures, biome, holes, topology, roads) into a custom prefab and place it again anywhere. Compatible with other map editors' custom prefabs.

1. Open <b>Create Custom Prefab…</b> (also in the Prefab Library).
2. Pick the shape: <b>Box</b> (drag a rectangle), <b>Polygon</b> (click the corners; click the first point, double-click or press <kbd>Enter</kbd> to close, <kbd>Backspace</kbd> removes a point) or <b>Lasso</b> (hold the left mouse button and draw freehand; single clicks add straight corners). Press <b>Draw region</b> and draw on the map; the outline stays on the terrain. <kbd>Esc</kbd> cancels.
3. The lasso stays open when you let go of the mouse: draw it in several strokes and, in between, fly the camera (right mouse button, <kbd>W</kbd> <kbd>A</kbd> <kbd>S</kbd> <kbd>D</kbd>, mouse wheel) or drag the selected prefabs with the gizmo. <b>Double-click</b> (or press <kbd>Enter</kbd>) to close it; <kbd>Backspace</kbd> removes the last point.
4. Type a <b>Name</b> (<i>folder/name</i> saves into a sub-folder) and tick what to copy: <b>Prefabs</b>, <b>Height</b>, <b>Splat</b>, <b>Biome</b>, <b>Alpha</b>, <b>Topology</b>, <b>Roads / paths</b>.
5. <b>Save</b> (or <b>Save &amp; place</b> to arm it straight away). It appears in the Prefab Library under <b>Custom</b>.
6. When you place it, the <b>Place Custom Prefab</b> window opens: set the <b>Rotation</b>, choose what to apply and how to blend the terrain, then left-click. Prefabs, terrain and paths come back as one undo step.

| Control | What it does |
| --- | --- |
| Rotation ° | turn the copy (<kbd>R</kbd> / <kbd>Shift</kbd>+<kbd>R</kbd>: 15° steps) |
| Apply: Prefabs, Height, Splat, Biome, Alpha, Topology, Roads / paths | untick a part to leave it out |
| Height: Replace / Raise only / Lower only | copy the heights, or only where the copy is higher / lower than the ground |
| Topology: Replace / Add | replace the ground's topology or add the copied bits to it |
| Edge falloff (m) | blend the copy into the ground over this width inside the region's edge (0 = hard edge) |
| Snap to terrain grid (exact copy) | places on the terrain grid so every height, texture and topology cell lands exactly as captured |
| Height offset | raise (+) or lower (−) the prefabs from the ground at the cursor, for custom prefabs whose anchor point is above or below their base; the ghost shows it, it is remembered for each custom prefab, and <b>0</b> clears it. Terrain copied with the prefab is not moved |

> **Tip:** With the snap on, no rotation and no edge falloff the copy is identical to the area you captured.

> **Tip:** Custom prefabs made in other map editors keep their terrain in image files next to the <code>.prefab</code> (<i>.heights</i>, <i>.splat0</i>, <i>.splat1</i>, <i>.biome</i>, <i>.alpha</i>, <i>.topology</i>). Rust Build reads and writes those too, so copy them along with the <code>.prefab</code>.

<a name="tp-custom"></a>

## Custom prefabs (save the selection)

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Save Selection as Custom Prefab…</b> &nbsp; <kbd>Insert</kbd>

Save the selected prefabs (with their building block grades and IO wiring) as a reusable <code>.prefab</code> that other map editors can read too. To copy terrain as well, use <a href="tools-prefabs-sub.md#tp-capture">Create Custom Prefab</a>.

1. Select the prefabs.
2. Press <kbd>Insert</kbd> (or <b>From Selection…</b> in the Prefab Library) and type a name. Tick <b>Group them together</b> to make the selected prefabs one group as well (the choice is remembered). The file goes to your custom prefab folder and is armed.
3. Left-click to place copies; <kbd>R</kbd> / <kbd>Shift</kbd>+<kbd>R</kbd> rotate 15°; <kbd>Insert</kbd> or <kbd>Esc</kbd> stops. If the copies float or sink because the custom prefab's anchor point is not at its base, set <b>Height offset</b> in the Place Custom Prefab window (remembered for that custom prefab). Each copy is one group: click any part to select it all, double-click a part to edit it alone.
4. Find them later in the Prefab Library under <b>Custom</b>.

> **Tip:** Every prefab keeps its exact position, rotation and scale, including prefabs turned on their side and mirrored (negative scale) cubes. In custom prefabs saved with version 0.4 or older, prefabs standing on their side (turned 90°) or mirrored can be turned the wrong way: select the original prefabs on the map and save the custom prefab again.

> **Tip:** See <a href="menu-edit.md#edit-group">Groups</a> for working with groups.

<a name="tp-online"></a>

## Online Custom Prefabs (share and download)

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Online Custom Prefabs…</b>

Download custom prefabs other Rust Build users have shared, and publish your own on the Rust Build website. Also <b>Online Prefabs…</b> at the bottom of the Prefab Library, and the <a href="https://bmgjet.com/rustbuild/prefabs.php">custom prefabs page</a> of the Rust Build website.

1. <b>Browse:</b> type in the search box (title, description, tags, author) and press <kbd>Enter</kbd>, pick a tag, and sort by <b>Newest</b>, <b>Most downloaded</b> or <b>Top rated</b>. Click a picture to see its details: description, tags, what it contains, rating and downloads (hover the contents line for the list of prefabs it uses).
2. Click <b>Download</b> to save it in your custom prefab folder (sub-folder <i>Online</i>); it appears in the Prefab Library under <b>Custom</b>. <b>Download &amp; place</b> (or a double-click on the picture) arms it straight away: left-click on the map places it, like any custom prefab.
3. If the custom prefab uses prefabs your game files don't have (made with a newer or modded game), a message lists them; they are left out when you place it.
4. <b>Vote:</b> click 1 to 5 stars under the details; click your star again to remove your vote. You can change your vote at any time.
5. <b>Publish:</b> open the <b>Publish</b> tab (or right-click a custom prefab in the Prefab Library ▸ <b>Publish Online…</b>), choose the custom prefab, give it a title, a description, up to 8 tags and, if you like, an author name. The picture is rendered from the custom prefab (<b>Render the picture again</b> if it isn't right yet). Tick <b>I made this custom prefab (or may share it)</b>, read <i>What will be sent</i>, click <b>Publish…</b> and confirm.
6. Every upload is checked by the site owner first: <b>My uploads</b> shows <i>Waiting for approval</i> until then, <i>Listed</i> once it is online, or <i>Not approved</i> with the reason.
7. <b>My uploads ▸ Edit…</b> changes the title, description, tags, author, file or picture; the change waits for approval again while the current version stays listed. <b>Delete…</b> removes it from the website (your own file stays).

| Control | What it does |
| --- | --- |
| Report… | tell the site owner about a broken, offensive, stolen or spam custom prefab; after several reports it is hidden until the site owner has looked at it |
| Open on the website | the custom prefab's page on the Rust Build website |

> **Tip:** Only the file, its picture, the title, description, tags and author name are sent; there are no accounts. The key that lets you edit or delete your uploads is kept on your PC with Rust Build's settings, so publish from the PC you want to manage them from.

> **Tip:** Custom prefabs from other map editors with terrain image files next to them are packed into one file when you publish them. The website takes files up to 5 MB.

> **Tip:** Without an internet connection the window says it can't reach the online library; everything else keeps working.

<img src="../help/img/online_prefabs.webp" alt="Online Custom Prefabs: shared custom prefabs with their pictures, ratings and details">

<sub>Online Custom Prefabs: shared custom prefabs with their pictures, ratings and details</sub>

<a name="tp-buried"></a>

## Find Buried / Floating Prefabs

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Find Buried / Floating Prefabs…</b>

List monuments, tunnel entrances and power lines whose anchors are more than 1 m off the ground.

1. Open the window; click a row to fly there.
2. Click <b>Fit terrain to selected</b>, then <b>Rescan</b>.

<a name="tp-floatrocks"></a>

## Ground Floating Rocks

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Ground Floating Rocks</b>

Lower rocks and cliffs that hang in the air onto the ground, or remove them.

1. Run the item. Every rock and cliff on the map is checked by its real shape: the underside of a solid rock, or the bottom edge of a rock that is open underneath.
2. A rock floating or hanging over the ground is lowered onto it (up to 2 m); one that would need more, or would sink out of sight, is removed. A message says how many; the whole change is one undo step.

> **Tip:** On a map you made in this session (New Procedural Map, Rerun Generation Steps) only rocks over ground that changed after they were placed are touched, so rocks the generator set on a slope on purpose stay as they are. On other maps only rocks clearly in the air are changed; the game's coastal cliffs standing in the sea are left alone.

> **Tip:** New Procedural Map and Rerun Generation Steps do this by themselves as their last step (<b>Ground floating rocks</b>).

<a name="tp-nearby"></a>

## Prefabs Near Camera

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Prefabs Near Camera…</b>

Every prefab within a distance of the camera, nearest first (also the toolbar <b>Nearby</b> button).

1. Set <b>Within</b> (metres) and an optional name filter.
2. Tick <b>Live</b> to update while you fly; click a row to select and focus it.

<img src="../help/img/nearby.webp" alt="Prefabs Near Camera">

<sub>Prefabs Near Camera</sub>

<a name="tp-grid"></a>

## Prefab Test Grid

<b>Tools</b> ▸ <b>Prefabs</b> ▸ <b>Prefab Test Grid (library search)…</b>

Place every library prefab that matches the library search in a grid, to compare them side by side.

1. Type a search in the Prefab Library (e.g. <i>barrel</i>).
2. Run the item and confirm: the prefabs are laid out in rows from the map corner.
3. A progress window shows how far it is; the camera keeps flying, and <b>Cancel</b> (or <kbd>Esc</kbd>) removes what was placed so far.
4. When it is done a window tells how many were placed. The whole grid is one undo step.

> **Tip:** Prefabs that have nothing to draw (sounds, triggers, spawn points) show as small grey markers with their name.

<img src="../help/img/grid_progress.webp" alt="Prefab Test Grid: every prefab laid out in rows on a flat map (here the rocks, cliffs and buildings of a &quot;rock&quot; search)">

<sub>Prefab Test Grid: every prefab laid out in rows on a flat map (here the rocks, cliffs and buildings of a "rock" search)</sub>

---

← [Tools ▸ Terrain](tools-terrain-sub.md) · [How-to contents](README.md) · [Tools ▸ Entities](tools-entities-sub.md) →
