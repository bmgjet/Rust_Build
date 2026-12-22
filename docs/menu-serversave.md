<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [File menu](menu-file.md) · [How-to contents](README.md) · [File ▸ Import](menu-import.md) →

# File ▸ Server Save

Change the map of a server that has already been running without wiping it: open the server's <code>.sav</code> over its map, fix whatever your map edits broke (bases now inside a hill, trees floating in the air, a base sitting where you put a monument) and save the <code>.sav</code> back. Everything players built, own and carry stays.

- [Open a server save](#sav-open)
- [Inspect and edit save entities](#sav-edit)
- [Check the save against the map](#sav-check)
- [Wipe or reset a server save](#sav-wipe)
- [Regenerate the world, keep the players](#sav-regen)

<a name="sav-open"></a>

## Open a server save

<b>File</b> ▸ <b>Server Save</b> ▸ <b>Open .sav…</b>

Shows every entity of the save on the map with its real model: buildings with their grade, deployables, boxes, loot, vehicles, sleeping players, trees, ore nodes and more.

1. Stop the server and copy its save out of the server folder (<code>server/&lt;identity&gt;/&lt;map name&gt;.&lt;number&gt;.sav</code>). Work on a copy.
2. Open the server's map with <b>File ▸ Open Map…</b> (the edited one, or the original).
3. Choose <b>File ▸ Server Save ▸ Open .sav…</b> and pick the save.
4. Rust Build warns when the save doesn't look like it belongs to the open map (different size, entities outside the map, an older save version).
5. The <b>Server Save</b> window opens: it lists how many entities of each kind the save holds. Models stream in around the camera while you fly.

| Control | What it does |
| --- | --- |
| Show server save entities | hide or show them all (also <b>View ▸ Show Server Save Entities</b>) |
| Category boxes | Players, Building blocks, Deployables, Storage, Loot, Vehicles, Trees, Ore nodes, Monument entities and more, with counts |
| Player-made only | shows just what players built, own or carry |
| Find | an entity id, a SteamID, a player name or a prefab name: selects the matches and flies there |
| Save .sav / Save As… / Close | write the save back, or close it |
| Check against map… | see below |

> **Tip:** Big saves (150,000+ entities) open in seconds; models are drawn in batches, so the camera stays smooth.

> **Tip:** Children (locks on doors, seats on vehicles, items on racks) move and delete with their parent.

<img src="../help/img/sav_nz.webp" alt="A server save over its map: player bases, sleepers and the world's trees and ore nodes">

<sub>A server save over its map: player bases, sleepers and the world's trees and ore nodes</sub>

<a name="sav-edit"></a>

## Inspect and edit save entities

<b>File</b> ▸ <b>Server Save</b> ▸ <b>Server Save Panel…</b>

Click any entity of the save to select it. The <b>Server Save Entity</b> window shows everything stored about it, with easy editors for the common values.

1. Click an entity (a wall, a box, a sleeper, a tree). It gets the usual selection outline and gizmo: move and rotate it like a prefab.
2. Change values in the window and press <kbd>Enter</kbd>: health, owner SteamID, building grade, skin, flags (on, open, locked), lock code and authorized players, tool cupboard authorizations, sleeping bag name and owner, player name, food, water, sleeping.
3. Inventories (boxes, furnaces, players' main / belt / clothing, corpses) list every item with its English name: change the amount, condition or skin, remove it with ✕, or type an item name and an amount and click <b>Add</b>. Players and sleepers are drawn wearing the clothes in their clothing inventory, so a change there shows on them at once.
4. <b>All fields</b> at the bottom shows every value the server saved for the entity; double-click a value to change it.
5. <b>Select building</b> selects every block and deployable of that building, so you can move a whole base at once. <b>Delete</b> (<kbd>Delete</kbd>) removes entities (with their children); <b>Duplicate</b> (<kbd>Ctrl</kbd>+<kbd>D</kbd>) copies them with new ids.
6. Every change is one undo step (<kbd>Ctrl</kbd>+<kbd>Z</kbd>).

> **Tip:** With several entities selected, a value you type applies to all of them (for example the health of every wall of a base).

> **Tip:** Copy the server's database files (<code>player.identities.&#42;.db</code>, <code>sv.files.&#42;.db</code> and the other <code>&#42;.db</code> files, with their <code>-wal</code> files) next to the <code>.sav</code>: the window then shows owners' player names, players' learned blueprints and the images painted on signs and picture frames (read only).

> **Tip:** Moving a base or a single entity: drag the gizmo, or type a <b>Position</b>. <b>Drop to ground</b> puts the selection (or its whole building, by its lowest foundation) on the terrain.

<img src="../help/img/sav_inspector.webp" alt="Server Save Entity window: a large wood box with its loot">

<sub>Server Save Entity window: a large wood box with its loot</sub>

<a name="sav-check"></a>

## Check the save against the map

<b>File</b> ▸ <b>Server Save</b> ▸ <b>Check Against Map…</b>

Lists what your map edits broke for the save, so you can fix it before the server starts.

1. Edit the map first (or open the edited map), then open the save.
2. Choose <b>Check Against Map…</b> (or the button in the Server Save window).
3. The list shows each problem: <i>Inside the terrain</i>, <i>Floating</i>, <i>Under water</i>, <i>Inside a monument</i> (a player base where you placed a monument), <i>Monument part without a monument</i> (doors, recyclers… of a monument you removed or moved), <i>Outside the map</i>, <i>Prefab no longer in the game</i>, <i>Orphaned child</i> (its parent is gone).
4. Click a row to select the entity, double-click to fly to it. Ctrl / Shift pick several rows.
5. <b>Drop to ground</b> puts the chosen entities (whole buildings) on the terrain; <b>Delete</b> removes them; <b>Check again</b> refreshes the list.
6. Save with <b>File ▸ Server Save ▸ Save .sav</b> and copy the file back to the server (keep the original file name).

> **Tip:** Things resting on rocks, cliffs or inside monuments are not reported as floating.

> **Tip:** Monuments you add or move get their doors, recyclers and other parts only on a fresh save; monuments you remove leave their parts in the save: the check lists them as <i>Monument part without a monument</i>, ready to delete. To rebuild all of them in one go, use <b>Regenerate World (Keep Players)</b> below.

> **Note:** Always keep a copy of the original save. Saving over the opened file keeps one <code>.sav.bak</code> of it, and closing the map with unsaved save edits keeps a recovery copy in the Rust Build data folder.

<img src="../help/img/sav_check.webp" alt="Check Against Map after the terrain under a base was raised">

<sub>Check Against Map after the terrain under a base was raised</sub>

<a name="sav-wipe"></a>

## Wipe or reset a server save

<b>File</b> ▸ <b>Server Save</b> ▸ <b>Wipe / Reset…</b>

Reset a save for a new wipe without starting a fresh map: take away explosives or guns, empty every box, remove sleeping bags, players' inventories, vehicles or whole bases, downgrade buildings, clear lock codes and authorisations — with presets, a preview of exactly what changes, and one undo step.

1. Open the server's map and its save (<b>File ▸ Server Save ▸ Open .sav…</b>), then choose <b>Wipe / Reset…</b>.
2. Pick a <b>Preset</b>: <i>Full wipe (players gone)</i>, <i>Gun wipe</i>, <i>Explosives wipe</i>, <i>Loot wipe (empty boxes)</i> or <i>Soft wipe (keep buildings, clear inventories)</i>, or tick the settings yourself. Hover any setting for what it does.
3. The tabs hold every setting: <b>Where</b> (zones, monuments, players to keep), <b>Items</b>, <b>Containers</b>, <b>Players</b>, <b>Entities</b> and <b>Buildings &amp; locks</b>.
4. Press <b>Preview</b>: the list shows how many entities and items each setting removes or changes. Open a line to see the entities; click one to fly to it.
5. Press <b>Apply to the open save</b>. The save in the editor is wiped as one undo step (<kbd>Ctrl</kbd>+<kbd>Z</kbd> brings everything back).
6. Press <b>Save as new file…</b>: it suggests <code>&lt;name&gt;.wiped.&lt;number&gt;.sav</code> next to the original, so the original stays untouched. Rename it to the server's save name when you copy it back.

| Control | What it does |
| --- | --- |
| Items | explosives, explosive ingredients, guns, launchers, bows, melee weapons, attachments (with a lowest workbench tier), ammunition, armour, clothing, resources (or keep a percentage), components, tools, medical, food, unplaced building / deployable / trap / electrical items, blueprints, door keys, plus lists of item short names to always or never remove |
| Item rules apply to | only players' inventories and containers players placed (with corpses, backpacks and dropped items), or also the world's loot crates |
| Containers | empty storage boxes, furnaces, lockers, vending machines, tool cupboards, vehicle storage and every other player container separately; remove world loot so the server spawns fresh crates |
| Players | remove sleepers, clear inventories and worn clothing, heal, move every sleeper to one point (<b>Use camera target</b>), disband teams |
| Entities | everything players made, buildings, sleeping bags and beds, shelters, tool cupboards, turrets, traps, electrical, deployables by kind, corpses, backpacks, dropped items, vehicles by type (owned or locked ones, or all) |
| Buildings &amp; locks | set, cap or raise the building grade, restart decay and upkeep timers, clear authorisations, clear lock codes, remove locks |
| Where | everywhere, only inside or only outside zones you draw on the map (<b>Add circle</b> / <b>Add rectangle</b> at the centre of the view), leave monuments alone, SteamIDs whose things are never touched |
| Load… / Save… | keep your settings as a <code>.json</code> file and use them again on the next wipe |
| Export report… | the preview or the wipe as a text list or JSON: every entity removed or changed, with its id and position |

> **Tip:** A building counts as inside a zone when its centre is, so bases are never cut in half.

> **Tip:** Weapons and tools in players' hands go with their items, so nothing is left behind.

> **Tip:** Learned blueprints and clans are not in the <code>.sav</code>: delete the server's <code>player.blueprints.&#42;.db</code> for a blueprint wipe.

> **Note:** Stop the server before copying its save, and keep a copy of the original.

<img src="../help/img/sav_wipe.webp" alt="Wipe / Reset: the Loot wipe preset previewed on a server save">

<sub>Wipe / Reset: the Loot wipe preset previewed on a server save</sub>

<a name="sav-regen"></a>

## Regenerate the world, keep the players

<b>File</b> ▸ <b>Server Save</b> ▸ <b>Regenerate World (Keep Players)…</b>

Rebuilds everything a server creates when it starts a map for the first time — monument doors, recyclers, vending machines, loot, NPCs, animals, trees, ore nodes, world vehicles — for the map as you edited it, and puts back everything players own from the open save. Use it after moving, adding or changing monuments: their parts and spawns come back in the right places and no player loses anything.

1. Open the <b>edited</b> map, then the server's save with <b>File ▸ Server Save ▸ Open .sav…</b>.
2. Choose <b>Regenerate World (Keep Players)…</b> (or <b>Regenerate world…</b> in the Server Save window).
3. Pick where the new world comes from: <b>Run my Rust server for a first start of this map</b> (exact; needs a Rust Dedicated Server installed on this PC — set its folder with <b>Server folder…</b> or in <b>Preferences ▸ Folders</b>), or <b>Use a first-start .sav I already made</b>.
4. Choose what else to keep from the open save, then press <b>Start</b>. The server starts the map on this PC only (not listed, nobody can join), saves and stops by itself; the bar shows each step and <b>Cancel</b> stops it.
5. Check the preview: how many entities of each kind are kept, dropped and added, and a list of player entities that now clash with the edited map (inside a monument, buried, floating). Double-click a row to fly there.
6. Press <b>Write &lt;name&gt;.regen.sav</b> (next to the original), or <b>Write and open it</b> to fix the listed clashes right away with <b>Check Against Map</b>.
7. On the server: stop it, put the edited map on it, give the new file the save name the server uses for the edited map (keep a copy of the old save), delete the old <code>.navmesh</code> file and start the server.

| Control | What it does |
| --- | --- |
| Vehicles the map never spawns | keeps unowned minicopters, scrap helicopters, submarines and other vehicles players bought or crafted |
| All other unowned vehicles | also keeps cars, boats, bikes and horses of kinds the world spawns itself |
| Selected save entities | keeps whatever you selected in the save, with its children |
| Original wipe ID | keeps the save's wipe ID (off: the first start's new one) |

> **Tip:** Kept: buildings, deployables, boxes and their loot, sleeping players with their inventories, sleeping bags, corpses, owned vehicles, tool cupboard authorizations, teams, clans, the time of day and buried items. Players' database files (<code>&#42;.db</code>) stay valid as they are.

> **Tip:** A first start of a big map takes a few minutes and a lot of memory (8 GB or more); close other big programs first.

> **Tip:** Mods installed in the server (Oxide, Carbon, Harmony mods) also run during the first start. If one changes or blocks the start, use a server folder without mods, or make the first-start save yourself: start the server on the edited map with no <code>.sav</code>, stop it, and choose that save.

> **Note:** Always keep a copy of the original save. The original file is never changed.

<img src="../help/img/sav_regen.webp" alt="Regenerate World preview after a monument was moved onto a player base">

<sub>Regenerate World preview after a monument was moved onto a player base</sub>

---

← [File menu](menu-file.md) · [How-to contents](README.md) · [File ▸ Import](menu-import.md) →
