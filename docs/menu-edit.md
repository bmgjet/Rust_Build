<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [File ▸ Export](menu-export.md) · [How-to contents](README.md) · [View menu](menu-view.md) →

# Edit menu

Undo, clipboard, selection, transforms, groups, hiding and the Preferences window.

- [Undo, Redo, Undo History](#edit-undo)
- [Cut, Copy, Paste, Duplicate, Delete](#edit-clipboard)
- [Select submenu and Selection Tools](#edit-select)
- [Transform submenu](#edit-transform)
- [Groups](#edit-group)
- [Find](#edit-find)
- [Hide and Lock](#edit-hide)

<a name="edit-undo"></a>

## Undo, Redo, Undo History

<b>Edit</b> ▸ <b>Undo · Redo · Undo History…</b> &nbsp; <kbd>Ctrl</kbd>+<kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Y</kbd>

Every edit is undoable, including terrain strokes, generator runs and imports.

1. <kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes, <kbd>Ctrl</kbd>+<kbd>Y</kbd> (or <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>Z</kbd>) redoes.
2. <b>Undo History…</b> lists every step: click an entry to go back to it, click a later one to redo up to it. The bottom line shows how many steps are kept and the memory they use.
3. A new edit after undoing drops the redo steps.
4. Undoing or redoing a big step asks first, for example <i>Undo procedural steps? This reverts 4,210 prefabs and terrain across the whole map.</i> with <b>Undo</b> / <b>Cancel</b>. Big steps are whole procedural runs, Set Up the Terrain, height map imports, steps with 500 or more prefabs or 25 or more paths, and terrain changes over a quarter of the map or more. Small steps never ask. This works the same for <kbd>Ctrl</kbd>+<kbd>Z</kbd>, the Edit menu, Undo History and in co-op.

> **Tip:** Turn the question off with <b>Ask before undoing a big step</b> in <b>Edit ▸ Preferences ▸ Editing ▸ Undo</b>.

> **Tip:** How far back you can go is set in <b>Edit ▸ Preferences ▸ Editing ▸ Undo</b>: automatic (up to 1000 steps, sized from your memory limit) or a fixed number of steps (see <a href="preferences.md#prefs-editing">Editing</a>). When the limit is reached the oldest step is dropped.

<img src="../help/img/undo_history.webp" alt="Edit ▸ Undo History…">

<sub>Edit ▸ Undo History…</sub>

<img src="../help/img/undo_ask.webp" alt="Undoing a big step asks first: Undo or Cancel">

<sub>Undoing a big step asks first: Undo or Cancel</sub>

<a name="edit-clipboard"></a>

## Cut, Copy, Paste, Duplicate, Delete

<b>Edit</b> &nbsp; <kbd>Ctrl</kbd>+<kbd>X</kbd> / <kbd>Ctrl</kbd>+<kbd>C</kbd> / <kbd>Ctrl</kbd>+<kbd>V</kbd> / <kbd>Ctrl</kbd>+<kbd>D</kbd> / <kbd>Del</kbd>

The clipboard holds the whole selection with its layout and the IO wires between the copied prefabs.

1. Select prefabs and press <kbd>Ctrl</kbd>+<kbd>C</kbd> (or <kbd>Ctrl</kbd>+<kbd>X</kbd> to cut).
2. Press <kbd>Ctrl</kbd>+<kbd>V</kbd> (or <b>Edit ▸ Paste</b>): the group lands on the ground in the middle of the view, so fly to the spot first.
3. <kbd>Ctrl</kbd>+<kbd>D</kbd> duplicates 5 m to the side; <kbd>Del</kbd> deletes. Hidden and locked prefabs are never deleted.

<img src="anim/copy_paste.webp" alt="Ctrl+A selects two water wells, Ctrl+C copies them, Ctrl+V pastes them in the middle of the view, then the copy is moved with the gizmo">

<sub>Ctrl+A selects two water wells, Ctrl+C copies them, Ctrl+V pastes them in the middle of the view, then the copy is moved with the gizmo</sub>

<a name="edit-select"></a>

## Select submenu and Selection Tools

<b>Edit</b> ▸ <b>Select</b> &nbsp; <kbd>Ctrl</kbd>+<kbd>A</kbd> / <kbd>F3</kbd> / <kbd>Ctrl</kbd>+<kbd>I</kbd> / <kbd>Esc</kbd>

Select all, all of a type, invert, clear, filter a box selection, or select by name, area or terrain.

1. <b>Select All</b> <kbd>Ctrl</kbd>+<kbd>A</kbd>, <b>Select All of Type</b> <kbd>F3</kbd> (needs one selected), <b>Invert</b> <kbd>Ctrl</kbd>+<kbd>I</kbd>, <b>Clear</b> <kbd>Esc</kbd>.
2. <b>Filter Selection…</b> opens the box-selection filter for the current selection (types and distance).
3. <b>Selection Tools…</b>: type parts of prefab paths (comma separated, e.g. <i>rock, cliff</i>) and click <b>Select</b>; or select near a point, or by terrain (ocean, inland water, underwater, above the snow line, steep slopes).
4. Then act on the result: align (to normal, radial, to camera, on a plane, to surface), uniform scale, or lay it out on a grid.

| Control | What it does |
| --- | --- |
| path contains… / Select | any of the comma-separated words matches |
| Invert / All / None | selection shortcuts |
| near Unity point (x,z) radius | everything within the radius of a point (Rust/Unity coordinates) |
| Terrain + Select in terrain | Ocean, Inland water, Underwater, Snowline (snow m), Slope (slope°) |
| To normal, Radial, To camera, Plane X, Plane Z, To surface | align / distribute the selection |
| scale + Uniform | same uniform scale for all |
| grid m + Grid | lay the selection out in a square grid |

<img src="../help/img/selection_tools.webp" alt="Edit ▸ Select ▸ Selection Tools…">

<sub>Edit ▸ Select ▸ Selection Tools…</sub>

<a name="edit-transform"></a>

## Transform submenu

<b>Edit</b> ▸ <b>Transform</b> &nbsp; <kbd>Shift</kbd>+<kbd>G</kbd>

Drop to ground, align to the slope, snap to the grid, randomize, or move/rotate/scale by exact numbers.

1. <b>Drop to Ground</b> <kbd>Shift</kbd>+<kbd>G</kbd> rests each prefab's lowest point on the terrain. A selected group (or placed custom prefab) drops as one piece and keeps its shape: it moves down until its lowest part reaches the ground, and no part ends up under the terrain.
2. <b>Snap to Water Surface</b> puts the origin of each selected prefab that is over water on the water surface (the sea, a lake or river, or a pool under it); prefabs on dry land stay where they are.
3. <b>Align to Surface Normal</b> tilts prefabs to the slope (heading kept).
4. <b>Snap to Grid</b> rounds positions to the grid snap of Brush Options (4 m when free).
5. <b>Randomize</b> gives a random spin and ±10 % scale.
6. <b>Transform Selection…</b>: type a position offset, yaw and scale factor and click <b>Apply</b>.

> **Tip:** Each of these is one undo step.

> **Tip:** Nothing snaps to the ground by itself: dragging, duplicating, copying and pasting keep each prefab's height (oil rigs, fishing villages and floating builds stay where they are). Use <b>Drop to Ground</b> or <b>Move to cursor</b> when you want a prefab on the terrain.

> **Tip:** The inspector also has <b>Snap to ground</b>, which puts the prefab's origin (where the move arrows sit) on the terrain, and over water <b>Snap to sea bed</b> and <b>Snap to water</b> (see <a href="windows.md#win-inspector">Inspector</a>).

<a name="edit-group"></a>

## Groups

<b>Edit</b> ▸ <b>Group</b> &nbsp; <kbd>Ctrl</kbd>+<kbd>G</kbd> / <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>G</kbd>

Group prefabs so one click selects them all and they move, turn and scale as one; groups are saved with the map. Save a group to reuse it on other maps.

1. Select two or more prefabs and press <kbd>Ctrl</kbd>+<kbd>G</kbd>. Clicking any member now selects the group; the move, rotate and scale handles, <kbd>R</kbd> / <kbd>Shift</kbd>+<kbd>R</kbd> and <b>Drop to Ground</b> work on the whole group and keep its shape.
2. To change one prefab of a group, double-click it (or click <b>Edit one</b> in the Inspector's group row). Clicking it again later selects the whole group.
3. <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>G</kbd> (or <b>Ungroup</b> in the Inspector) ungroups; <kbd>Ctrl</kbd>+<kbd>Z</kbd> regroups.
4. <b>Prefab Groups…</b>: type a name and click <b>Save Selection</b> (a .json in <code>groups&#92;</code>), or type a saved name and click <b>Load</b> to place it again at its saved position.

> **Tip:** For groups you want to place anywhere, use custom prefabs (<kbd>Insert</kbd>) instead.

> **Tip:** A placed custom prefab is one group too; <b>Group them together</b> in the custom prefab name window groups the prefabs you saved it from.

> **Tip:** Clicking a very big group (thousands of prefabs) never stops the editor: the selection boxes appear over a few moments, and if that takes more than 2 seconds a small <i>This is taking a long time</i> window shows the progress. <b>OK</b> lets it finish while you keep working; <b>Cancel</b> puts your previous selection back. Only the effects (fire, smoke) nearest the camera play while a big group is selected.

<a name="edit-find"></a>

## Find

<b>Edit</b> ▸ <b>Find…</b> &nbsp; <kbd>Ctrl</kbd>+<kbd>F</kbd>

Search every menu item, toolbar button, tool window button, keyboard action and Preferences setting by name, then run or open it from the list.

1. Press <kbd>Ctrl</kbd>+<kbd>F</kbd> or choose <b>Edit ▸ Find…</b>.
2. Type part of a name, for example <i>flatten</i>, <i>weather</i> or <i>fps</i>. Several words match in any order.
3. Each result shows where it lives (the menu, the window or the Preferences page) and its key. Use <kbd>Up</kbd> / <kbd>Down</kbd> and <kbd>Enter</kbd>, or click a result.
4. Menu items and buttons run straight away; a window opens or comes to the front; a setting opens Preferences on its page and flashes the row; <i>Change key: …</i> opens the Keybindings page filtered to that action.
5. <kbd>Esc</kbd> or a click outside closes Find.

> **Tip:** The Find key can be changed in <a href="preferences.md#prefs-keys">Preferences ▸ Keybindings</a>.

> **Tip:** Items that are not available right now (for example editing as a co-op viewer) are greyed out.

<img src="../help/img/find.webp" alt="Find: typing terrain lists the menu items, toolbar buttons, windows and settings with that word">

<sub>Find: typing terrain lists the menu items, toolbar buttons, windows and settings with that word</sub>

<a name="edit-hide"></a>

## Hide and Lock

<b>Edit</b> ▸ <b>Hide / Lock</b> &nbsp; <kbd>H</kbd> / <kbd>Alt</kbd>+<kbd>H</kbd>

Hide prefabs that are in the way, or lock them so they can't be picked or moved.

1. Select and press <kbd>H</kbd> to hide; <kbd>Alt</kbd>+<kbd>H</kbd> unhides everything.
2. <b>Lock Selected</b> keeps prefabs visible but unclickable; <b>Unlock All</b> frees them.
3. Find hidden or locked prefabs again in the Scene Hierarchy (filter <i>Hidden only</i> / <i>Locked only</i>).

> **Tip:** Hide and lock are editor-only and are not saved in the map. <kbd>H</kbd> with nothing selected sets the time to golden hour instead.

---

← [File ▸ Export](menu-export.md) · [How-to contents](README.md) · [View menu](menu-view.md) →
