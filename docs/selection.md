<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Toolbar](toolbar.md) · [How-to contents](README.md) · [Main windows](windows.md) →

# Selecting and moving prefabs

Click to select, drag to move, or use the gizmo for exact moves, rotations and scaling.

- [Click, Ctrl+click, Alt+click, middle-click](#sel-click)
- [Selection boxes &amp; outline](#sel-look)
- [Box selection and the filter window](#sel-box)
- [Transform gizmo](#sel-gizmo)

<a name="sel-click"></a>

## Click, Ctrl+click, Alt+click, middle-click

Picking uses the visible triangles, so you get the prefab you actually see, even from inside a building, and a click selects almost at once even on big maps (the editor prepares a prefab while your mouse is over it, and selecting a recent one again is instant).

1. Click a prefab to select it; drag it to move it over the terrain.
2. <kbd>Ctrl</kbd>+click adds or removes prefabs.
3. <kbd>Alt</kbd>+click selects the next prefab under the cursor (nearest first) when several overlap.
4. Middle-click lists every prefab under the cursor; click one in the list.
5. Click empty ground (or <kbd>Esc</kbd>) to deselect.

<a name="sel-look"></a>

## How the selection is shown: boxes and outline

Every selected prefab is boxed, so you can see at a glance what a box select, Ctrl+click or Select All picked up.

1. The main selected prefab (the one the inspector shows) gets a <b>green box</b> and a thin <b>green outline</b> around its shape. The box turns, tilts and scales exactly with the prefab.
2. Every other selected prefab gets a <b>light-blue box</b> that turns and moves with it, also with thousands selected.
3. The outline is drawn on top of everything, so it also shows through walls, terrain or other prefabs in front of the selected one, and it stays steady while the camera moves.
4. <b>View ▸ Selection Outlines</b> switches the outline and all the boxes off and on. In play mode they are hidden.

> **Tip:** Big selections stay fast: selecting, moving and undoing thousands of prefabs is several times quicker than before.

<img src="../help/img/sel_boxes.webp" alt="61 trees selected: the main one in a green box, every other one in a light-blue box">

<sub>61 trees selected: the main one in a green box, every other one in a light-blue box</sub>

<a name="sel-box"></a>

## Box selection and the filter window

<b>Edit</b> ▸ <b>Select</b> ▸ <b>Filter Selection…</b>

Drag a box to select many prefabs, then narrow the result by type and distance.

1. Drag on empty ground, a road or a river to draw a box. Where prefabs are packed tight, hold <kbd>Alt</kbd> and drag: the box starts even on top of a prefab or the gizmo, and nothing is picked or moved. <kbd>Shift</kbd> adds the boxed prefabs to the selection and <kbd>Ctrl</kbd> removes them from it (also together with <kbd>Alt</kbd>).
2. The <b>Box Selection Filter</b> opens beside the box: untick the types you don't want and set a <b>Max distance from camera</b>.
3. Click <b>Apply</b>. Turn the window off in Preferences ▸ Editing or with its checkbox (<i>Show this window after every box selection</i>).

> **Tip:** A plain drag that starts on a prefab moves that prefab instead: use <kbd>Alt</kbd>+drag there. <kbd>Alt</kbd>+click without dragging selects the next prefab under the cursor.

> **Tip:** The box keeps following the mouse over open windows, so you can drag it across the Inspector or other panels.

> **Tip:** The <kbd>Alt</kbd> key can be changed in <a href="preferences.md#prefs-keys">Preferences ▸ Keybindings</a> (<i>Box select over prefabs</i>), for example if your desktop moves windows with <kbd>Alt</kbd>+drag.

> **Tip:** NPC spawners and vehicles are included in box selections.

<img src="anim/box_select.webp" alt="Box selection with the filter window">

<sub>Box selection with the filter window</sub>

<a name="sel-gizmo"></a>

## Transform gizmo

<kbd>1</kbd> / <kbd>2</kbd> / <kbd>3</kbd> / <kbd>4</kbd> / <kbd>5</kbd>

Move, rotate and scale with handles, like in other map editors.

1. Select a prefab and press <kbd>1</kbd> (move), <kbd>2</kbd> (rotate) or <kbd>3</kbd> (scale), or use the toolbar.
2. Move: drag an arrow (one axis), a square (a plane) or the centre (in the view plane).
3. Rotate: drag a ring to spin about that axis, drag inside the rings to rotate freely, the outer ring spins about the view.
4. Scale: drag an axis cube or the centre cube (uniform).
5. Hold <kbd>Ctrl</kbd> to snap (1 m / 15° / 0.1 by default, set in Preferences). <kbd>4</kbd> switches global / local axes. <kbd>Esc</kbd> or <kbd>RMB</kbd> cancels a drag.
6. <kbd>5</kbd> or <b>Select</b> on the toolbar hides the gizmo: a drag that starts on a prefab then draws a selection box.

> **Tip:** The read-out next to the cursor shows the distance, angle or scale while you drag. Each drag is one undo step.

<img src="anim/gizmo_transform.webp" alt="Move, rotate and scale with the gizmo (1 2 3)">

<sub>Move, rotate and scale with the gizmo (<kbd>1</kbd> <kbd>2</kbd> <kbd>3</kbd>)</sub>

<img src="../help/img/gizmo_move.webp" alt="Move gizmo on a selected timer switch (its IO wire in yellow)">

<sub>Move gizmo on a selected timer switch (its IO wire in yellow)</sub>

<img src="../help/img/gizmo_rotate.webp" alt="Rotate gizmo: axis rings, free rotation inside, view ring outside">

<sub>Rotate gizmo: axis rings, free rotation inside, view ring outside</sub>

---

← [Toolbar](toolbar.md) · [How-to contents](README.md) · [Main windows](windows.md) →
