<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Tools ▸ Prefabs](tools-prefabs-sub.md) · [How-to contents](README.md) · [Path Tools, Train Tunnels](tools-paths-sub.md) →

# Tools ▸ Entities

NPC spawners, vehicle spawns, IO (electricity and industrial), the vending / loot data maps can store, and Rust Build's own entity data (sign images, skins, scale) with its server plugin.

- [Entities Overview](#te-overview)
- [NPC spawners, vehicles and animals](#te-npc)
- [IO entities and wiring](#te-io)
- [Circuit Simulator](#te-circuit)
- [Door locks](#te-locks)
- [Teleport doors](#te-tpdoor)
- [AI zones](#te-aizones)
- [Mission Creator](#te-missions)
- [Scene Creator](#te-scenes)
- [Dig loot areas](#te-dig)
- [Spray decals](#te-sprays)
- [Skin Creator](#tools-skineditor)
- [Tattoo Editor](#tools-tattoo)
- [Boombox stations](#te-boombox)
- [Loot and vending profiles](#te-vending)
- [Entity Data (signs, skins)](#te-data)
- [Server settings](#te-serverset)
- [Spawn loadout](#te-loadout)
- [Server plugin](#te-plugin)

<a name="te-overview"></a>

## Entities Overview

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Entities Overview (NPC / vehicle / IO)…</b>

Every NPC spawner, vehicle spawn and IO entity in one list.

1. Filter by type or by name / coordinates.
2. Click a row to fly there and open its editor.

<a name="te-npc"></a>

## NPC spawners, vehicles and animals

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>NPC Spawners… / Vehicles… / Animals…</b> &nbsp; <kbd>Z</kbd> / <kbd>Q</kbd>

Place NPC spawners (scientists, bandits, murderers…), vehicle spawns (minicopter, boats, cars, bikes, workcarts, horses…) and respawning animals (bears, polar bears, wolves, boars, deer, chickens, panthers, tigers, crocodiles, snakes). Vehicles and animals show their real model.

1. Press <kbd>Z</kbd> or <kbd>Q</kbd>: the <b>NPC Spawners &amp; Vehicles</b> window opens on its NPC or vehicle tab.
2. NPC tab: set the <b>NPC Type</b> and <b>Respawn Min / Max</b> (seconds) for new spawners, click <b>Place NPC Spawner (click terrain)</b> and click the ground. The spawner is a red sphere with its type written above it.
3. Vehicles tab: type in <b>Search…</b>, click a vehicle (its model follows the mouse) and click the ground to place it.
4. Animals tab (<b>Tools ▸ Entities ▸ Animals…</b>): set <b>Count</b> and <b>Radius</b>, click an animal and click the ground. With a count above 1 the animals are scattered around the click as one undo step. A green label above each one says what it is.
5. The lower list of the Animals tab has the game's own animal spawners: they work on every server without a plugin, with the game's fixed numbers and times.
6. Click a placed spawner or vehicle to select it. Move and rotate it with the gizmo (vehicles turn on every axis), <kbd>Ctrl</kbd>+<kbd>D</kbd> duplicates, <kbd>Del</kbd> deletes, <kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes.
7. With an NPC spawner selected, the NPC panel edits its type and respawn times, and the NPC's own settings: <b>Health</b>, <b>Damage ×</b> (2 = hits twice as hard), <b>Aim cone ×</b> (below 1 aims better) and <b>Corpse loot</b>, a loot profile of the map its corpse is filled with instead of the game's loot. Leave a box blank for the game's own value. A map whose spawners use these settings saves them in its prefab and entity data, where the server extension reads them.

> **Tip:** NPC spawners and vehicles can also be placed from the Prefab Library (search <i>scientistspawn</i> or a vehicle name). They are saved in the map's own NPC and vehicle lists, like other map editors do, not as world prefabs.

> **Tip:** Box selection picks them up too; copy / paste skips them for now.

> **Tip:** On the server the animals appear when it starts and come back 5 minutes after they die, once no player is within 100 m. That needs the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> (or another server extension that reads these maps; wolves, panthers, tigers, crocodiles and snakes come back with the RustBuildHelper plugin only). The horse is a vehicle spawn and comes back like the other vehicles.

<img src="../help/img/vehicles.webp" alt="A minicopter and an NPC spawner, with the Vehicles tab">

<sub>A minicopter and an NPC spawner, with the Vehicles tab</sub>

<img src="../help/img/npc_spawners.webp" alt="NPC Spawners tab: defaults for new spawners">

<sub>NPC Spawners tab: defaults for new spawners</sub>

<img src="../help/img/animals_tab.webp" alt="Animals tab: a bear and four wolves placed with Count 4">

<sub>Animals tab: a bear and four wolves placed with Count 4</sub>

<img src="../help/img/animals_wolves.webp" alt="Four wolves scattered in a 15 m radius, with their labels">

<sub>Four wolves scattered in a 15 m radius, with their labels</sub>

<a name="te-io"></a>

## IO entities and wiring

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Place / Wire IO Entities</b> &nbsp; <kbd>E</kbd>

Place and wire switches, lights, timers, generators, doors and industrial conveyors; the wiring is saved in the map.

1. To place IO prefabs, press <kbd>E</kbd>: <b>IO place mode</b> turns on, the IO window opens with <i>place mode (E)</i> ticked and the status line says what a click places.
2. Choose the type in <b>Place</b> (<kbd>-</kbd> steps through the 27 types) and click the ground. Press <kbd>E</kbd> again to stop. Arming any prefab in the Prefab Library also ends IO place mode, so a library prefab is never placed as an IO type.
3. Select an IO prefab: green handles are inputs, orange handles outputs.
4. Click an orange output (or <b>Connect Output To…</b>): the wire follows the mouse. Click the target prefab or one of its inputs; if several inputs are free, pick one from the menu.
5. Right-click or <kbd>Esc</kbd> cancels. Click a wired end to re-route it, or click empty ground to disconnect.
6. Change settings (timer length, frequency, branch amount, counter target…) in the IO window and press <b>Set</b>.
7. Door controllers: while you place or move one, green text at the top says which door it will link to and a green box marks that door; red text says no door is within 1 m. The game links a door controller to the nearest door within 1 m when the server starts. The IO window shows the same as <b>Is Valid Placement</b> True / False.
8. Buttons give power for their <b>Timer Length</b>: new buttons get the game's 5 seconds, enough for a door controller's door to open and let a player through.
9. A button also has <b>Power Time</b> and <b>Power Amount</b> (0 = the game's values), and a computer station has <b>Camera Bookmarks</b>: the RC identifiers of the cameras it starts with, separated by commas. These three are used by the other server extension, on maps saved with its data.

| Control | What it does |
| --- | --- |
| Place + place mode (E) | the IO type a click places: 22 electric and 5 industrial types |
| Visible wire | also lay a real wire prefab along new connections (IO wires are invisible in game) |
| Disconnect all | remove all input or output wires |
| Remove IO | remove the record and its wires (the prefab stays) |

> **Tip:** Items that hang or mount on a wall (ceiling lights, chandeliers, wall switches, timers…) are lifted when you place them on the ground or a floor, so the whole item and its wire plug stay above the surface instead of sinking in. Placing them on a ceiling or wall works as before.

> **Tip:** Test the circuit in <a href="tools-modes.md#tools-play-io">play mode</a>: flip the switches and watch the lights and doors react, or step through it with the <a href="tools-entities-sub.md#te-circuit">Circuit Simulator</a> (<b>Simulate…</b>).

> **Tip:** Wires are drawn as thin cables (about 1.6 cm, never thinner than 2 pixels) that sag a little like in the game, coloured by type. Where a visible wire prefab is laid, only that wire is shown.

> **Tip:** Electric and industrial slots can't be connected to each other.

> **Tip:** Duplicate and copy/paste keep the wires between the copies.

<img src="../help/img/io_wiring.webp" alt="A switch wired to a light: the thin sagging cable">

<sub>A switch wired to a light: the thin sagging cable</sub>

<img src="../help/img/io_place.webp" alt="IO place mode (E): the IO window with place mode ticked">

<sub>IO place mode (E): the IO window with place mode ticked</sub>

<img src="../help/img/ceilinglight_ground.webp" alt="A ceiling light placed on the ground: the lamp sits on the grass and its wire plug is above it">

<sub>A ceiling light placed on the ground: the lamp sits on the grass and its wire plug is above it</sub>

<a name="te-circuit"></a>

## Circuit Simulator

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Circuit Simulator…</b>

Step through an IO circuit one connection at a time to find where it breaks: follow a button to everything it triggers, or follow a light back to where its power comes from, on the same rules the server uses. Works in the editor (nothing on the map is saved) and in play mode, monument IO included.

1. Select an IO entity and open <b>Tools ▸ Entities ▸ Circuit Simulator…</b>, or press <b>Simulate…</b> in the IO window. In play mode it starts at the entity under the crosshair. <b>Start at…</b> lists sources, switches and buttons, nearest first.
2. Choose <b>Forward ▸</b> to follow the outputs to what they power, or <b>◂ Backward</b> to follow the inputs back to the power source (a light back to a splitter, the switch before it and the battery).
3. The panel shows the entity, its state, the power arriving, what it uses and what it passes on, what feeds it, and in red why a path stops here (the switch is OFF, not enough power, an AND gate missing an input, no fuse, no broadcaster on the frequency…).
4. Click a connection under <b>Next connection</b> to step to it, or press <b>Next ▸</b>. At a splitter, branch or gate you choose the path; <b>⤺ Back to (fork)</b> returns there in one go, with the paths already tried ticked, and <b>Next Untried</b> takes the next one.
5. <b>Use</b> presses the button, flips the switch, swipes the card, inserts or removes the fuse or starts the generator. The circuit settles, everything that changed is listed (click one to start there) and lights light, doors open and the effects and sounds of what is powered play. <b>Wait 1 s / 10 s</b> lets timers, buttons and batteries run on.
6. Click a step in <b>Path</b> to go back to it, or <b>Step Back</b> to undo one step. Close the window to stop: doors go back and nothing on the map changes.

| Control | What it does |
| --- | --- |
| Forward / Backward | follow outputs to what they power, or inputs back to the source |
| Next connection | every wire from here with its power; ticked = already tried |
| Back to Fork | back to the last splitter / branch / gate |
| Use / Wait | the player's action on this entity, or time passing |
| Move the camera to each step | the editor camera flies to every step |

> **Tip:** Power runs out along the way like in the game: each light uses its share, splitters divide what is left, and the summary says how much the sources supply, how much is used now and how much is left or short. Test generators are unlimited; solar panels follow the daylight, batteries their output limit and charge.

> **Tip:** In the world the walked path is drawn yellow (red where no power arrives) and the next connections cyan, also through walls.

> **Tip:** RF broadcasters and receivers on the same frequency are followed like a wire.

> **Tip:** The editor simulates a copy: switches, fuses and doors go back when the window closes and the map is not changed.

<a name="te-locks"></a>

## Key locks and code locks on doors

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Place / Wire IO Entities</b>

Put the game's key lock or code lock on a door, like a door controller: the editor tells you which door it locks. A code lock gets a 4-digit code players have to enter; a key lock keeps its door locked for good, so only a door controller opens it. Both work in play mode, and the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> fits them to their doors on your server.

1. Place a door (for example <i>door.hinged.metal</i>) from the Prefab Library.
2. Click <b>Place Code Lock</b> or <b>Place Key Lock</b> in the IO window (press <kbd>E</kbd> to open it; <b>Door locks</b> row), or search the Prefab Library for <i>lock.code</i> or <i>lock.key</i>.
3. Move the mouse to the foot of the door: the lock jumps onto the door's lock spot. Green text at the top says which door it locks and a green box marks that door; red text says why it won't lock one. Click to place it.
4. Click a code lock: a keypad opens like the game's. Type the 4 digits with its buttons (or the keyboard while the mouse is over the keypad); the 4th digit sets the code. <b>Random code</b> picks one, <b>No code</b> removes it. The Inspector shows the code and has <b>Code…</b> to open the keypad again.
5. Moved a lock away from its door? Select it and click <b>Snap to door</b> in the Inspector.
6. Many doors and boxes? Select them and click <b>Add locks…</b> in the Inspector, or use <b>Tools ▸ Entities ▸ Add Locks Automatically…</b> (also in the IO window) for the selection or the whole map: choose code lock or key lock and a random code for each lock, one code for all, or no code. Every door and storage box that can take a lock and has none gets one on its lock spot; a message says how many were added and skipped. One undo step.
7. Save the map. The code is saved inside the map; every change is one undo step.

| Control | What it does |
| --- | --- |
| Which door | a lock locks the nearest door within 1 m of it that can take a lock (measured to the door's lock spot); one lock per door, the closest lock wins |
| Code lock | players need the code to open the door. A code lock without a code stays unlocked, as in the game |
| Key lock | always locked: nobody opens the door by hand. Wire a door controller to the door to open it with power |
| Boxes | storage boxes the game lets you lock (large and small wooden boxes, their skins, and other lockable containers) take code and key locks too, on their lock spot |
| Play mode | <kbd>E</kbd> on a door with a code lock opens the keypad: the right code unlocks it until you leave play mode, a wrong one is denied. A door with a key lock says it is locked; its door controller still opens it. The lock swings with the door |

> **Tip:** New code locks have no code until you set one, so the check text says <i>no code set: unlocked</i>: click the lock and type a code.

> **Tip:** In co-op everybody sees code changes straight away; view-only players can't change them.

> **Note:** Codes are part of the Rust Build data in the map: the game ignores them without the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a>, and saving the map in another map editor removes them.

<img src="anim/codelock.webp" alt="Placing a code lock on a door, setting the code, then opening the door with it in play mode">

<sub>Placing a code lock on a door, setting the code, then opening the door with it in play mode</sub>

<img src="../help/img/locks_codelock.webp" alt="A code lock on a metal door: the green text names the door it locks, the keypad sets the code">

<sub>A code lock on a metal door: the green text names the door it locks, the keypad sets the code</sub>

<img src="../help/img/locks_play.webp" alt="Play mode: the door is locked until you enter the code">

<sub>Play mode: the door is locked until you enter the code</sub>

<img src="../help/img/locks_auto.webp" alt="Add locks automatically: two doors and two boxes get code locks in one go">

<sub>Add locks automatically: two doors and two boxes get code locks in one go</sub>

<a name="te-tpdoor"></a>

## Teleport doors

Link a door to another door: opening it takes the player to the other one, in front of it and facing away from it. Buttons work too. Links can go both ways or one way. Try it in play mode; the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> does the same on your server.

1. Place two doors (for example <i>door.hinged.industrial&#95;a&#95;a</i>) or a door and a button (<i>pressbutton</i>) from the Prefab Library.
2. Select the first one. The Inspector shows a <b>Teleport</b> section.
3. Click <b>Link to…</b> and click the other door in the 3D view (<kbd>Esc</kbd> cancels), or choose it from <b>Pick from list</b> (nearest first).
4. Lines with arrows now join the two doors and green markers show where the player arrives. Tick <b>Show all links</b> to see every link on the map.
5. Untick <b>Two-way</b> if only this door should teleport. The other door then works as a normal door.
6. Set where the player arrives: <b>In front</b> (metres from the door), <b>Up</b> (height) and <b>Other side</b>. The selected door sets the arrival point at the door it leads to.
7. Save the map. Every change is one undo step.

| Control | What it does |
| --- | --- |
| Unlink | remove the selected door's link |
| Go to other end | select the linked door and fly to it |
| Loading text | shown while the player is moved (on the server: a message when the player arrives) |
| Sound effect / Server command | server only: an effect played where the player leaves, and a console command run when they arrive (<code>$player</code> = name, <code>$steamid</code> = Steam ID) |
| Play mode | open a linked door with <kbd>E</kbd> (or press a linked button): the screen fades, you arrive at the other door and the door closes behind you |

> **Tip:** Links stay with the doors: move a door and its arrival point moves with it. Delete a door and its link is gone until you undo.

> **Tip:** A door can lead to one place only, but several one-way doors can lead to the same door.

> **Tip:** A locked door (key or code lock) teleports only once it is opened.

> **Tip:** In co-op everybody sees the links straight away.

> **Note:** Links are part of the Rust Build data in the map: the game ignores them without the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a>, and saving the map in another map editor removes them.

<img src="anim/tpdoor.webp" alt="Linking two doors with Link to…, then using the door in play mode: a fade and you arrive at the other door">

<sub>Linking two doors with Link to…, then using the door in play mode: a fade and you arrive at the other door</sub>

<img src="../help/img/tpdoor_arrival.webp" alt="A linked door: the Teleport section in the Inspector and the green arrival markers in front of the door">

<sub>A linked door: the Teleport section in the Inspector and the green arrival markers in front of the door</sub>

<img src="../help/img/tpdoor_links.webp" alt="Show all links: a two-way link (blue) and a one-way link from a button (orange)">

<sub>Show all links: a two-way link (blue) and a one-way link from a button (orange)</sub>

<a name="te-aizones"></a>

## AI zones (where scientists walk, hide and sleep)

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>AI Zones…</b>

An AI zone is a box with the places scientists may walk to (move points) and hide at (cover points). A scientist in a zone uses its points, and the zone pauses its scientists while no player is near, which saves server time. The server extension (2.0.10 or newer) makes a small zone round every scientist spawner by itself; draw your own where you want to decide the area, the points or the sleeping.

1. Open <b>Tools ▸ Entities ▸ AI Zones…</b> and click <b>New Zone</b>: a 60 × 30 × 60 m box appears at the middle of the view. Set its <b>Position</b>, <b>Size</b> and <b>Turn</b>, or use <b>Move Here</b>.
2. Click <b>Generate Points</b>. Green dots are move points (flat, dry ground and the tops of prefabs inside the box); orange posts are cover points, placed next to anything at least 1 m high and facing it. <b>Spacing</b> sets how far apart the move points are.
3. Add points by hand where you want them, for example on floors inside a building, which Generate does not find: click <b>Add Move</b> or <b>Add Cover</b>, then click in the map. <b>Remove</b>, then a click on a point, takes it away. <b>Clear Points</b> removes them all.
4. Choose how the zone sleeps: <b>Sleep</b> on pauses its scientists while no player is within the <b>Wake distance</b> of the box for the <b>Sleep delay</b>; off keeps them always awake.
5. Save the map. The zones are saved in the map's entity data for the server extension; every change is one undo step.

| Control | What it does |
| --- | --- |
| NPC spawn points inside use this zone | on: every NPC spawn point inside the box is saved with this zone, so its scientist uses these points and sleeps with the zone |
| Linked only | the zone is used only by the spawn points saved with it; scientists that merely stand in the box ignore it |
| Wake distance | how far outside the box a player wakes the zone (100 m is the extension's own value) |
| Show when this window is closed | keep the boxes and points drawn in the map |

> **Tip:** A zone without points makes its scientists stand still: the window warns about it.

> **Tip:** NPC patrols get a zone over their whole route by themselves; you do not need to draw one for them.

> **Tip:** Zones made in another editor show in the same list and are saved back unchanged unless you edit them.

> **Tip:** Zones are not shared in co-op yet: draw them on the host.

<img src="../help/img/ai_zones.webp" alt="A zone with generated points: green move points, orange cover points round three blocks">

<sub>A zone with generated points: green move points, orange cover points round three blocks</sub>

<a name="te-missions"></a>

## Mission Creator (Rust Royale PVE missions)

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Mission Creator (Rust Royale)…</b>

Makes mission files for Rust Royale's PVE mode (mission file format 1). A mission is one JSON file: a name, how the players start, named places on the map, and a list of stages. Each stage does some things when it starts (spawns scientists, a Bradley or a crate, calls a Chinook, puts a marker on the map), shows the players an objective, and ends when its condition is true. The last stage ending wins. The game runs the mission; the editor only writes the file.

1. Open <b>Tools ▸ Entities ▸ Mission Creator (Rust Royale)…</b>. <b>New ▾</b> starts an empty mission or one of the two missions the game ships (<b>Oil rig</b>, <b>Bradley</b>) to change.
2. <b>Mission</b> tab: the <b>Id</b> (letters, digits and &#95;; the file is saved as <code>&lt;id&gt;.json</code>), the <b>Name</b> and <b>Description</b> players see, the number of players, the start (from the plane, or on the ground at a place: <b>Pick…</b> it on the map), an intro and an end video, and optional <b>Fail when</b> conditions.
3. <b>Points</b> tab: click <b>Add Point</b>, then click the map. A click on a monument stores the spot in the monument's own frame (metres right, up and forward of its origin, so it turns with the monument) under <code>name@monument</code>, and works on every map with that monument; anywhere else it is a fixed spot of this map. Type its name and press Enter. <b>Facing</b> stores which way it faces (a barricade or crate turns to it); <b>Move</b> puts the selected point somewhere else, <b>Go To</b> flies to it.
4. The list at the bottom of the Points tab shows the points the stages use that do not exist yet (for each monument a <code>set … pick</code> may choose). Double-click one, then click on that monument to place it.
5. <b>Stages</b> tab: add, copy, move and remove stages; give each an <b>Id</b> and the <b>Objective</b> players see. <b>Do</b>, <b>Until</b> and <b>Then</b> are JSON: <b>Add Action ▾</b> adds any action of the format to Do (or Then), <b>Add Condition ▾</b> sets Until (a second one makes "all" of them), <b>Insert Place ▾</b> types a point, a monument of this map or a spot you click at the cursor. A box that is not valid JSON turns red and is not used until it is fixed.
6. <b>Check</b> tab: the problems the game would refuse the mission for (unknown actions or conditions, an id used twice, a goto to a stage that does not exist, a stage that never ends) and warnings (an id nothing spawns, a {variable} nothing sets, a video that is not there), and whether it can run on the open map: every monument and point the stages use, for each choice of a pick list.
7. <b>Save</b>: <b>Saved for</b> This map writes <code>&lt;map file&gt;.missions/&lt;id&gt;.json</code> beside the map; Any map asks for a folder (the server's <code>missions/</code>). The videos are copied next to it as <code>&lt;id&gt;&#95;intro.mp4</code> and <code>&lt;id&gt;&#95;end.mp4</code>. <b>Open…</b> reads any mission file.

| Control | What it does |
| --- | --- |
| Add Point / Fixed spots only | a click on a monument makes a point of that monument; with Fixed spots only every click is a fixed spot of this map |
| Offset | for a monument point: metres right, up and forward of the monument's origin in its own axes; for a fixed spot: its x, y, z as the editor shows them |
| Drop onto the ground or floor under it | off writes "ground": false: the height is used as it is |
| Add Action | spawn scientists (also heavy, carrying items, respawning), the Bradley, a barricade, a crate, items; call a Chinook; a marker; variables; say; give; remove; goto; win; fail |
| Add Condition | dead, destroyed, have, near, started, opened, landed, aboard, timer, all players dead, not |
| Insert Place | a point, a monument of this map, a random monument, where something spawned is, the middle of the players, or a spot clicked on the map |

> **Tip:** Points of a monument work on any map that has it, so one mission (missions/ next to the server) runs on many maps; a mission with fixed spots belongs beside its map.

> **Tip:** Keys the window does not know are kept when a mission is opened and saved again.

> **Tip:** The mission is not part of the map: it has no undo steps and stays open when you open another map, so you can place the same mission's points on several maps.

> **Tip:** The mission file format is described in the game's docs/MISSIONS.md.

<img src="../help/img/mission_creator.webp" alt="The oil rig mission's points on the small oil rig: each is stored in the rig's own frame, so it fits every map with that rig">

<sub>The oil rig mission's points on the small oil rig: each is stored in the rig's own frame, so it fits every map with that rig</sub>

<img src="../help/img/mission_stages.webp" alt="A stage: its actions, the condition that ends it, and the menus that add them">

<sub>A stage: its actions, the condition that ends it, and the menus that add them</sub>

<a name="te-scenes"></a>

## Scene Creator (Rust Royale cut scenes)

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Scene Creator (Rust Royale)…</b>

Makes cut scenes for Rust Royale, and plays them on the open map while you work. A scene is one JSON file: a cast, named places on the map, and a list of shots. A shot has a camera, people with their paths, faces, looks and moves, machines, things, lights, animals, zombies, and a list of what happens and when. Nothing in the game has to change for a new scene.

1. Fly to where the scene plays and look at the spot. Open <b>Tools ▸ Entities ▸ Scene Creator (Rust Royale)…</b>. <b>New ▾</b> starts an empty scene there, or one that is ready to change: two people talking, a jump, a flight, or a gun fight on a space station.
2. <b>Cast</b> in the tree on the left: give everybody a name, clothes, a gun and a look (head, hair, beard). Every part you select shows its settings on the right; <b>Add ▾</b> adds a part to it.
3. Select a shot and click <b>+ Person</b>. With the person selected, <b>Click its path on the map</b> and click the points where they go; &#91;kbd&#93;Esc&#91;/kbd&#93; ends it. <b>Path clicks</b> sets how fast they go, which gives each point its second. Drag a point to move it, with &#91;kbd&#93;Shift&#91;/kbd&#93; to move it up or down.
4. <b>+ Voice</b>: choose a .wav, .ogg or .mp3 and write out its <b>Words</b>. The lips follow the sound and the words, and the words are the subtitle. For a narrator or somebody on the radio set how it sounds to <code>over</code> or <code>radio</code>: they need not be in the shot.
5. <b>+ Face</b>, <b>+ Look</b>, <b>+ Move</b> and <b>+ Hand</b> set the expression, where eyes and head turn, what the body does and what a hand reaches for, each from a second on. <b>+ Shooting</b> makes them shoot at a person, a thing or a spot.
6. <b>+ Voice / action</b> on the shot adds anything else that happens: explosions, fire, somebody dies, a title, music, the weather or the hour. <b>Waits for</b> starts it when something else has happened, such as <code>dead:ben</code> or <code>broken:barrel</code>.
7. <b>+ Camera key</b> adds where the camera is and what it looks at. <b>Camera rides on</b> lets it go along with somebody or a machine; <b>Sharp</b> keeps one of them sharp and the rest soft.
8. Press <b>Play</b>. <b>Through the camera</b> shows what the film shows; without it you fly round the scene. Drag the bars and points in the timeline to change when things happen.
9. The button at the top right says <b>OK</b>, or how many problems there are; click it for the list. <b>Save</b> writes the scene and copies its sounds beside it. Drop the file on the game's <code>play&#95;cutscene.bat</code> to play it.

| Control | What it does |
| --- | --- |
| ⌖ | flies to the stage of the shot |
| Place | where a shot plays. All positions in the shot are metres from it: forward, right, up |
| Scenery sets | a group of things (walls, floors, crates) that several shots use |
| Sky | the game's sky, or space with stars and a planet |
| Sits in / Goes with | puts somebody in a seat of a machine, or lets them move along with somebody or something |
| All shots | goes on with the next shot instead of repeating this one |

> **Tip:** A scene can be anywhere: give the place a height and build the floor out of boxes in a scenery set. The space station does that.

> **Tip:** The preview shows at most 12 zombies and simple effects. The game shows all of them, its own explosions and its own sound.

> **Tip:** The scene is not part of the map. It has its own undo buttons, and stays open when you open another map.

> **Tip:** A new scene needs a version of Rust Royale that knows free scenes; its cutscene.md describes every word of the file.

> **Tip:** An AI assistant can write scenes too: <code>scene&#95;open</code>, <code>scene&#95;get</code>, <code>scene&#95;set</code>, <code>scene&#95;preview</code>, <code>scene&#95;save</code>.

<img src="../help/img/scene_creator.webp" alt="Two people talking: the cast and shots on the left, the selected person on the right, the timeline below">

<sub>Two people talking: the cast and shots on the left, the selected person on the right, the timeline below</sub>

<img src="../help/img/scene_faces.webp" alt="Through the camera: the lips follow the voice clip and its words">

<sub>Through the camera: the lips follow the voice clip and its words</sub>

<a name="te-dig"></a>

## Dig loot areas (metal detector)

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Dig Loot Areas…</b>

Paint areas on the map and give each one its own loot table: when a player digs up a metal detector find inside an area, they get an item from that area's table instead of the game's normal finds. The <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> does it on your server.

1. Open <b>Tools ▸ Entities ▸ Dig Loot Areas…</b> and click <b>New Area</b>. The areas show on the terrain in their colours while the window is open.
2. Pick a tool: <b>Paint</b> and drag on the terrain (hold <kbd>Shift</kbd> to erase), <b>Erase</b>, or <b>Rectangle</b> / <b>Circle</b> and drag to fill a shape (<kbd>Esc</kbd> cancels). <b>Brush radius</b> sets the brush size; <b>Clear Area</b> erases the whole area.
3. Give the area a <b>Name</b> and <b>Colour</b>.
4. Click items in the <b>Items</b> list on the right (search by name) to add them to the <b>Loot table</b>. Set <b>Min</b> / <b>Max</b> (the amount), <b>Weight</b> (how often it is picked), and if you like a <b>Skin</b> ID and a custom <b>Name</b> (<b>Details…</b> adds attachments, ammo, water and more, see <a href="tools-entities-sub.md#te-vending">Item details</a>). The <b>Chance</b> column shows how often each item comes up.
5. Set <b>Chance of nothing</b> for digs that find nothing at all, and <b>Extra dig spots</b> to have more places to dig in this area (per km²).
6. Add more areas the same way. Where they overlap, the one higher in the list wins: use <b>Move Up</b> / <b>Move Down</b>.
7. Save the map. Every change is one undo step.

| Control | What it does |
| --- | --- |
| Enabled | switch an area off without deleting it: the game's own finds are used there |
| Weight | an item with weight 30 comes up three times as often as one with weight 10; 0 = never |
| No items | an area with an empty loot table keeps the game's own finds; only its chance of nothing applies |
| Show on terrain | show or hide the coloured areas on the terrain |

> **Tip:** The status line under the window names the area under the mouse.

> **Tip:** In co-op everybody sees the areas and loot tables straight away.

> **Tip:** On the server <code>rustbuild.dig test &lt;x&gt; &lt;z&gt;</code> shows which area a spot belongs to and what 1000 digs there would give.

> **Note:** The areas are part of the Rust Build data in the map: the game ignores them without the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a>, and saving the map in another map editor removes them.

<img src="../help/img/dig_areas.webp" alt="Three dig areas painted on the map and the selected area's loot table">

<sub>Three dig areas painted on the map and the selected area's loot table</sub>

<img src="../help/img/dig_table.webp" alt="The loot table with weights and chances, and the item list to add from">

<sub>The loot table with weights and chances, and the item list to add from</sub>

<a name="te-sprays"></a>

## Spray decals

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Spray Decals…</b>

Spray the game's spray can decals on walls, rocks, roads and the ground: the game's own sprays, your own pictures from the <a href="tools-entities-sub.md#tools-skineditor">Skin Creator</a>, or any spray from the Steam Workshop by its ID. Each spray is the game's spray entity in the map with its skin, so players see it on your server.

1. Open <b>Tools ▸ Entities ▸ Spray Decals…</b>.
2. Click a spray in the list (the game's sprays first, then your own pictures), or paste any Steam Workshop spray's ID or link into <b>Skin ID</b>: the Workshop icon and name show next to it, and the spray shows its real picture at full size.
3. Set the <b>Size</b> (the game sprays 1 m) and <b>Turn</b>, and switch on <b>Spray on Click</b>. A see-through spray follows the mouse on whatever surface is under it.
4. Click to spray. The picture's top points the way you look, like in the game, and it is projected onto the surface like the game's spray: it follows a rock's bend and wraps round a wall's edge onto the floor. <kbd>&#91;</kbd> / <kbd>&#93;</kbd> turn it, <kbd>-</kbd> / <kbd>=</kbd> change the size, <kbd>Esc</kbd> stops.
5. Every spray is one undo step. Select sprays and click <b>Apply to Selected</b> to give them another spray; move, turn, copy or delete them like any prefab.

> **Tip:** In <a href="tools-modes.md#tools-play-items">play mode</a> the hotbar has a <b>Spray Can</b> (<kbd>9</kbd>): <kbd>LMB</kbd> sprays on what you look at (within 4.5 m), <kbd>R</kbd> picks the spray: one of the list, or type or paste any skin ID or Workshop link and press <kbd>Enter</kbd> (a preview shows the picture first), or click one of your saved or recent sprays. When you leave play mode you choose whether to keep the sprays (one undo step) or remove them.

> **Tip:** Workshop sprays show the picture the game draws: when Rust has already downloaded the spray it is the game's own texture, otherwise the item's full-size Workshop picture. Pictures are kept on your PC, so they also show offline. While a picture loads the spray shows <i>LOADING</i>; offline (or for an ID that is not a Rust Workshop item) it shows <i>NO IMAGE</i> with the ID, and the spray still keeps its skin ID in the map.

> **Tip:** Every skin ID field has ☆ and ▾ next to it: ☆ saves the ID in your <b>Saved</b> list (with a name if you like), ▾ opens your <b>Saved</b> IDs and the <b>Recent</b> ones (the last 12 you used), each with its Workshop picture and name; click one to use it. The lists are the same in every window and for every map: sprays, wallpapers and item skins are kept apart, and item skins can show only the ones made for that item.

> **Tip:** In co-op everybody sees the sprays and your pictures straight away.

> **Tip:** A picture without a Workshop ID shows only in Rust Build; in the game such a spray shows the game's default spray. Publish it from the Skin Creator first.

> **Note:** The game washes sprays off in the rain and lets them fade after a few hours. With the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a> on your server the map's sprays stay and keep their size.

<img src="../help/img/spray_decals.webp" alt="Three of the game's sprays on the ground and your own picture sprayed on a wallpapered wall">

<sub>Three of the game's sprays on the ground and your own picture sprayed on a wallpapered wall</sub>

<img src="../help/img/play_spray.webp" alt="The Spray Can in play mode (slot 9)">

<sub>The Spray Can in play mode (slot 9)</sub>

<a name="tools-skineditor"></a>

## Skin Creator: your own sprays, wallpapers and icons

<b>Tools</b> ▸ <b>Skin Creator (sprays, wallpapers, icons)…</b>

Make your own spray, wallpaper or item icon from a picture, see how it looks in the game, keep it in the map and, on Windows, publish it to the Steam Workshop so the game shows it on your server.

1. Open <b>Tools ▸ Skin Creator</b> and click <b>New from Picture…</b>: a PNG, JPG, WebP, BMP or GIF (its first frame).
2. Choose what it is in <b>Use as</b>: <i>Spray decal</i> (512 × 512), <i>Wallpaper</i> for walls, floors or ceilings (1024 × 1024) or <i>Item icon</i> (512 × 512).
3. Frame it on the canvas: drag to move, mouse wheel or <b>Zoom</b> to scale, <b>Rotate</b>, <b>Mirror</b>, and <b>Fill</b> (crop to the square) or <b>Fit</b> (whole picture with see-through borders). <b>In the game</b> shows it as a spray on a wall, as wallpaper on a wall, floor or ceiling, or in an inventory slot. Click <b>Apply Changes</b> to keep it.
4. Give it a <b>Name</b>. Pictures are saved in the map file (one undo step per change); <b>Save PNG…</b> saves a copy.
5. To show it in the game it needs a Steam Workshop item: type a <b>Description</b>, pick the <b>Visibility</b> and click <b>Publish to Steam Workshop</b>, or paste the ID of an item you published another way into <b>Workshop ID</b>.
6. Use it: <b>Spray It on the Map</b> opens <a href="tools-entities-sub.md#te-sprays">Spray Decals</a> with your picture; for a wallpaper select building blocks and click <b>Put on Selected Blocks</b> (choose the inside, outside or both sides of walls). Wallpapers with a Workshop ID are also in the wallpaper lists of the <a href="tools-modes.md#tools-bskins">Building Planner and the Inspector</a> as <i>Custom &lt;ID&gt;</i>.

| Control | What it does |
| --- | --- |
| Publish to Steam Workshop | uploads through the Steam client running on your PC, signed in as you: Rust Build never asks for your Steam password. Steam may show you as playing Rust while it uploads. The first upload creates the item; later ones (<b>Update Workshop Item</b>) replace its picture |
| Save Workshop Folder… | writes the Workshop item files (manifest.txt, &#95;MainTex0.png, icon.png, icon&#95;background.png) to a folder, for uploading another way |
| Delete | removes the picture from the map; sprays that used it keep their skin ID |

> **Tip:** Sprays that use your picture get its Workshop ID by themselves once it is published.

> **Tip:** Accept the Steam Workshop terms on the Workshop page if Steam asks: until then only you can see the item.

> **Tip:** Item icons stay in Rust Build: the game makes item skins from 3D models, not from a picture.

> **Note:** Publishing works in the Windows (x64) version of Rust Build with Steam running and signed in. On Windows ARM64, Linux and Android you can still make the pictures, keep them in the map and enter a Workshop ID.

<img src="../help/img/skin_editor.webp" alt="The Skin Creator: a picture framed as a spray and how it looks on a wall">

<sub>The Skin Creator: a picture framed as a spray and how it looks on a wall</sub>

<a name="tools-tattoo"></a>

## Tattoo Editor: paint the player model

<b>Tools</b> ▸ <b>Tattoo Editor</b>

Paint tattoos on the player model's head and body with worn items hidden. Choose the body, face, hair and beard first, then draw, erase, cover a whole part with a PNG, or place a PNG stamp with its own scale, opacity and rotation. The model is only a preview: your co-op avatar is not changed.

1. Open <b>Tools ▸ Tattoo Editor</b> (it is also a start screen button). In <b>Model</b>, choose <b>Body</b> (Male or Female), <b>Face</b>, <b>Hair</b> and <b>Beard</b>: the preview rebuilds at once, so you can paint on a bald head, long hair, a beard or a female model.
2. Choose <b>Head view</b> or <b>Body view</b>; right-drag turns the model and the wheel zooms. The <b>Part</b> list shows the texture you paint on: head (512 × 512) or body (2048 × 1024).
3. Paint with the mouse: <b>Brush size</b>, the <b>Ink</b> colour and <b>Erase</b>. <b>Clear</b> empties the selected part. <kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes a whole stroke, a placed stamp, Load PNG or Clear.
4. Cover a whole part: <b>Load PNG</b>, choose the picture and leave <b>Remove</b> on when its background is white. Or click <b>PNG stamp</b>, pick a picture and set <b>Scale</b>, <b>Opacity</b> and <b>Rotate</b> (0° to 360°); a see-through preview follows the model and a click places it.
5. <b>Save</b> keeps the head and body in Rust Build's data folder for the next time; <b>Save PNG</b> exports the current part as a picture. <b>Cancel</b> closes without saving.

| Control | What it does |
| --- | --- |
| Body / Face / Hair / Beard | choose the preview model; Female Daisy and female bodies now render with the game's skeleton, and the hair and beard lists follow the face |
| Brush size / Ink / Erase | the brush radius in texture pixels, its colour and the eraser |
| Load PNG / Remove | put a picture over the whole selected part; Remove keys out a white background |
| PNG stamp / Clear stamp | load a picture as a stamp, or remove the loaded stamp |
| Scale / Opacity / Rotate | the stamp size, see-through strength and angle; the preview follows the model before you click |
| Save / Save PNG / Cancel | keep both textures, export the selected part, or close |

> **Tip:** The model selector only changes this preview; use <b>Preferences ▸ Appearance</b> to change your co-op avatar.

> **Tip:** The stamp preview is drawn on the model at the position and angle it will use, so check it before clicking.

> **Tip:** A PNG stamp keeps its see-through edges, so a picture with a transparent background needs no Remove.

> **Note:** <b>Save</b> writes tattoo&#95;head.png and tattoo&#95;body.png in Rust Build's data folder: they are loaded again next time you open the Tattoo Editor, not stored in the map file.

<img src="../help/img/tattoo_editor.webp" alt="The Tattoo Editor with the model picker: Female Daisy, a pony tail and the body texture selected">

<sub>The Tattoo Editor with the model picker: Female Daisy, a pony tail and the body texture selected</sub>

<img src="../help/img/tattoo_head.webp" alt="Head view: paint the face and neck; Female Daisy's eyes and face are visible on the model">

<sub>Head view: paint the face and neck; Female Daisy's eyes and face are visible on the model</sub>

<a name="te-boombox"></a>

## Boombox stations

Give a boombox on your map a radio station: one of the game's built-in stations or a link of your own (an internet radio stream or an mp3 file), with its volume, and choose whether it needs electricity or always plays. Try it in play mode; the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> sets it on your server.

1. Place a boombox from the Prefab Library (<i>boombox.deployed</i>, or <i>boombox.static</i> / <i>boombox.deployed.static</i>, which the game keeps powered).
2. Click it. A small <b>Boombox</b> window opens next to it, and the Inspector shows the same settings in its <b>Boombox</b> section.
3. Pick a <b>Station</b> from the list, or type a link starting with <code>http://</code> or <code>https://</code> into <b>Link</b> and press <kbd>Enter</kbd> (or <b>Set</b>). A link that is not a web address is refused.
4. Choose the <b>Volume</b> (20 to 100 %, the game's steps).
5. Choose <b>Needs IO power</b> (it plays while its power input gets 10 power: wire a generator, switch, timer or sensor to it in the IO editor) or <b>Always powered</b> (it plays without electricity).
6. A label over the boombox shows its station and power mode. Save the map. Every change is one undo step.

| Control | What it does |
| --- | --- |
| Game default | the boombox keeps whatever station the game gives it |
| Test link | checks in the background that your link answers and shows what it is (mp3 file or stream) |
| ▶ Listen | plays the station in the editor: built-in stations play their songs from the game files, mp3 links are downloaded first (a stream plays its first minutes); other streams only play on the server |
| Play mode | a powered boombox shows <i>Playing &lt;station&gt;</i> and you hear the nearest one; <kbd>E</kbd> stops and starts it. Speakers wired after a boombox play the same station while they have power |

> **Tip:** Connected speakers show which boombox they play when you select them.

> **Tip:** The station stays with the boombox when you move it.

> **Tip:** In co-op everybody sees the stations straight away.

> **Note:** Stations are part of the Rust Build data in the map: the game ignores them without the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a>, and saving the map in another map editor removes them.

> **Note:** Players' games play the link themselves, so it has to be reachable from the internet.

<img src="../help/img/boombox_station.webp" alt="A boombox with a custom link, always powered: the Boombox window, the Inspector section and the labels over the boomboxes">

<sub>A boombox with a custom link, always powered: the Boombox window, the Inspector section and the labels over the boomboxes</sub>

<a name="te-vending"></a>

## Loot and vending profiles

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Edit Loot Profiles… / Edit Vending Profiles…</b> &nbsp; <kbd>&#96;</kbd>

Loot Profile Manager and Vending Profile Manager: make custom loot tables and vending machine offers, then give them to crates and vending machines on the map. Maps from the other editor keep their vending stock, refill and random price settings and a loot item's skin, name, text, condition range and pick weight; they are written back when you save.

1. Open <b>Edit Loot Profiles…</b> (or <b>Edit Vending Profiles…</b>, <kbd>&#96;</kbd>).
2. Pick a profile in the list and click <b>Load Preset</b>, or click <b>New Preset</b> and type a <b>Profile name</b>.
3. Loot: set <b>Respawn Rate</b>, <b>Refresh Rate</b> and <b>Items To Spawn</b> (min and max). Vending: each row is the <i>Selling</i> item and amount, the <i>Cost</i> item and amount, blueprint ticks and a weight.
4. Click items in the <b>Item List</b> (search by name) to add them to the <b>Contents</b>; set min / max or amounts; ✕ removes a row.
5. Click <b>Details…</b> on a row to give that item a skin, a name, attachments, ammo, text, a recording or a picture (see <i>Item details</i> below). A short summary appears under the item.
6. Click <b>Save Preset</b>: the profile is saved as a file you can use on every map, and added to this map.

| Control | What it does |
| --- | --- |
| Load Preset / New Preset | edit a saved profile or start a new one |
| Remove From Map | drop the profile from this map's data (the file is kept) |
| Open Folder | the <code>LootPresets</code> / <code>VendingPresets</code> folder in RustBuildData (standard .lprof / .vprof files from other editors work here too) |

> **Tip:** The choice is stored the standard way (in the prefab's category, e.g. <code>:::MyLoot</code>), so servers set up for custom loot maps read it. Only the profiles the map uses are written into the map.

> **Tip:** Item details are kept in the profile files too, so a profile with details works on your other maps.

> **Tip:** A vending machine selling a skinned item shows the skin in its shop.

> **Note:** Item details need the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a> on the server (feature <b>Item details and respawn timers</b>); without it the items come plain. Other map editors read these profiles but drop the details when they save the map.

#### Give a profile to a crate or vending machine

1. Select one or more loot containers (crates, barrels…) or NPC vending machines. The small <b>Loot / Vending</b> window appears.
2. Tick <b>Use Custom Loot Preset</b> (or <b>Use Custom Vending Preset</b>) and choose the profile. With several selected, all of them get it.
3. Untick it to go back to the game's default contents. Each change is one undo step; <b>Edit Loot Profiles</b> opens the manager.

#### Item details

The <b>Details…</b> button on an item (in loot and vending profiles, the <a href="tools-entities-sub.md#te-loadout">spawn loadout</a> and <a href="tools-entities-sub.md#te-dig">dig loot</a>) opens <b>Item Details</b>. It shows only what that item can have in the game:

- <b>Skin ID</b> and <b>Custom name</b> for any item; ☆ / ▾ save and pick skins like every other skin field.
- <b>Condition %</b> for items that wear out (0 = as the game spawns it).
- <b>Text on the note</b> for notes.
- <b>Liquid inside</b> for water jugs, bottles, buckets and water guns: water or salt water and how much.
- <b>Magazine</b> for guns, bows and launchers: which ammo is loaded and how many rounds.
- <b>Attachments</b> for weapons: only the attachments that fit that weapon, one per slot, each with its own skin.
- <b>Items inside</b> for backpacks and armour with plate slots.
- <b>Recording on the cassette</b>: choose an .ogg file (under 5 MB; the window warns when it is longer than that cassette holds) and play it with <b>▶ Play</b>.
- <b>Picture on the photo</b>: choose a PNG, JPG, WebP or BMP picture; it is stored as a JPG up to 1024 pixels wide.

Click <b>OK</b> to keep the details (<b>Clear All</b> makes it a plain item again). Recordings and pictures are stored in the map once, however many items use them.

<img src="../help/img/item_details.webp" alt="Item Details for an assault rifle: skin, name, condition, loaded magazine and attachments">

<sub>Item Details for an assault rifle: skin, name, condition, loaded magazine and attachments</sub>

<img src="../help/img/item_details_photo.webp" alt="Your own picture on a photo">

<sub>Your own picture on a photo</sub>

<img src="../help/img/vending_details.webp" alt="A vending profile selling a skinned rifle with a sight and a named rock">

<sub>A vending profile selling a skinned rifle with a sight and a named rock</sub>

<img src="../help/img/loot_profiles.webp" alt="Loot Profile Manager">

<sub>Loot Profile Manager</sub>

<img src="../help/img/vending_profiles.webp" alt="Vending Profile Manager">

<sub>Vending Profile Manager</sub>

<img src="../help/img/loot_assign.webp" alt="A crate using a custom loot profile">

<sub>A crate using a custom loot profile</sub>

<a name="te-data"></a>

## Entity Data: images on signs, skins and scale

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Entity Data (sign image, skin, scale)…</b>

Put a picture or an animated GIF on signs and picture frames, give doors, boxes and other entities a workshop skin, and keep the size you scaled an entity to. Rust Build saves this inside the map; the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> applies it in the game.

1. Click a sign, picture frame or other entity (doors, boxes, furnaces, deployables…). The <b>Entity Data</b> window opens (or open it from the Tools menu).
2. <b>Image on the sign</b>: click <b>Choose Image / GIF…</b> and pick a PNG, JPG, WebP, BMP or animated GIF. It is resized to the sign's own texture size and shown on the sign straight away (GIFs play in the editor too).
3. Or paste a web link to a picture into <b>Image URL</b> and click <b>Use</b>: Rust Build downloads it, fits it to the sign like a picture from your computer and keeps the link with the map, so the server can download the picture too.
4. Choose how a picture of another shape fills the sign with <b>Fit</b>: <i>Crop to fill</i>, <i>Fit inside (transparent bars)</i> or <i>Stretch</i>. <b>Rotate</b> turns the picture first: type any angle or click <b>⟲ 90°</b> / <b>⟳ 90°</b>, so a tall picture can fill a wide sign (GIFs turn frame by frame). Signs with several panels (neon signs, multi-panel signs) have a <b>Texture</b> list to pick the panel.
5. <b>Skin</b>: type the workshop skin ID (or paste the workshop link) and click <b>Apply</b>; <b>Clear</b> goes back to the default skin. Under the ID the skin's Steam Workshop picture and name appear; click them to open its workshop page.
6. <b>Scale</b>: scale the entity with the gizmo or the inspector as usual; the window shows the size the server plugin will use.
7. <b>Respawn</b> (crates, barrels, loot boxes and vending machines): set the <b>Minutes</b> from and to. The server plugin puts the entity back at its spot a random time in that range after it is destroyed or emptied; boxes that refill instead of breaking refill on that time. The time also holds when the server runs the server extension for map data: a box it puts back earlier stays hidden until the time is up. <b>Default</b> keeps the game's own time (or the loot profile's respawn rate).
8. Save the map. Every change is one undo step.

| Control | What it does |
| --- | --- |
| Signs and frames | wooden signs of every size, banners, picture frames and photo frames, neon signs, spinning wheels, carvable pumpkins |
| Spread GIF frames over the neon's animation frames | neon signs: put the GIF's first frames into the neon's own animation slots, so the game animates it by itself |
| Skins | any entity that can have a skin in the game; 0 = default |
| Image URL | an http:// or https:// link to a PNG, JPG, GIF, WebP or BMP picture (up to 20 MB). Downloaded pictures are kept on your computer, so the sign also shows without internet later. While the picture is still downloading, or when the link can't be reached or gives a web page instead of a picture, the sign stays grey, the window says why and the link is kept; the server plugin then downloads it when the server starts |
| Rotate | 0–360°, applied before Fit; each sign remembers its angle, and changing it again is one undo step |
| Workshop picture | every skin ID field (here, custom wallpaper IDs, dig loot skins, the save editor) shows the workshop item's picture and name; Rust Build looks them up in the background and keeps them, so they also show without internet. Without internet, or for IDs that are no workshop item, only the ID shows |
| Scale | the game can only scale entities evenly: an entity scaled differently on each axis gets one average size in the game |

> **Tip:** Clicking an entity opens the window automatically; switch that off in <b>Preferences ▸ Editing ▸ Entity Data window on click</b>.

> **Tip:** Every image makes the map file bigger, and players download the map: prefer small pictures and short GIFs (up to 200 frames).

> **Note:** The game itself ignores this data: install the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a> on the server. Other map editors can open these maps, but saving the map again in another editor removes the images and skins (the entity scale survives).

<img src="../help/img/sign_image.webp" alt="A picture on a large wooden sign, with the Entity Data window">

<sub>A picture on a large wooden sign, with the Entity Data window</sub>

<img src="../help/img/sign_row.webp" alt="An animated GIF on a huge wooden sign">

<sub>An animated GIF on a huge wooden sign</sub>

<img src="../help/img/sign_rotate.webp" alt="A picture turned 90° with Rotate: left and right half now fill the sign top and bottom">

<sub>A picture turned 90° with Rotate: left and right half now fill the sign top and bottom</sub>

<img src="../help/img/workshop_skin.webp" alt="A skin ID with its workshop picture and name; click it to open the workshop page">

<sub>A skin ID with its workshop picture and name; click it to open the workshop page</sub>

<img src="../help/img/entity_respawn.webp" alt="A crate that comes back 2–4 minutes after it is looted">

<sub>A crate that comes back 2–4 minutes after it is looted</sub>

<a name="te-serverset"></a>

## Server settings: safe zones, quarries, puzzle resets

<b>Inspector</b> ▸ <b>Server settings</b>

Change how monuments behave on your server: take the safe zone away from a monument, let players respawn at the Outpost or Bandit Camp, give a quarry or pump jack its own fuel and output, or change how often a monument's puzzles and loot reset. You set it on the monument in the Inspector; the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> applies it when the server starts.

1. Click a monument. When it has something you can change, the Inspector shows a <b>Server settings</b> section.
2. <b>Remove safe zone</b> (Outpost, Bandit Camp, fishing villages, stables, apartment complex and other monuments with a safe zone): tick it and the monument becomes a normal fighting area on your server. The safe zone's auto turrets and sentries are removed too. The editor draws the zone grey and crossed out; selecting a monument whose zone is still on shows it in green.
3. <b>Players can spawn here</b> (Outpost and Bandit Camp): tick it and every player on your server can pick this monument on the death screen, like a sleeping bag everyone has. It uses the game's own respawn point for the monument; as in the game, a hostile player waits until they are no longer hostile. When the map has too little beach for new players, they start here too.
4. <b>Quarry</b> / <b>Pump jack</b> (the stone, sulfur and HQM quarries and the pump jacks of monuments): pick the <b>Fuel</b> it burns (diesel, low grade fuel, crude oil, or <i>No fuel</i> so it runs whenever it is switched on), the <b>Work per fuel</b> (how long one fuel lasts), the <b>Work per tick</b> (how fast it works) and how much of each resource one fuel makes (0 = none). The text under it says how long one fuel lasts.
5. <b>Puzzle reset</b> (oil rigs, labs, missile silo, power plant, military tunnels, satellite dish and other monuments with card readers, fuses and doors that reset): set the <b>Reset time</b>, the <b>Player detection radius</b> (a reset waits while a player is this close) and <b>Scale with population</b>. The heading shows the game's own reset time for that monument.
6. <b>Game settings</b> removes a quarry's or a monument's settings again. Every change is one undo step.
7. Save the map, then make the plugin with <b>Tools ▸ Utilities ▸ Server Plugin…</b>: the features your map uses are ticked for you.

| Control | What it does |
| --- | --- |
| Remove safe zone | no safe zone and no safe-zone turrets on the server |
| Players can spawn here | the Outpost or Bandit Camp is a respawn point for every player |
| Fuel | the item the quarry or pump jack burns; <i>No fuel</i> = it runs for free |
| Work per fuel / Work per tick | how much work one fuel gives and how much it does every 5 seconds: more work per fuel = one fuel lasts longer, more per tick = faster |
| &lt;resource&gt; per fuel | how much of that resource one fuel makes; only the resources this quarry or pump jack makes are listed |
| Reset time | minutes between resets of the monument's puzzles and loot |
| Player detection radius | a reset waits while a player is within this distance |
| Scale with population | on: the more players are online, the shorter the reset time; off: always the same; game default: as the monument has it |

> **Tip:** The settings belong to the monument you clicked: two oil rigs can have different reset times.

> **Tip:** Some monuments wait until nobody is anywhere inside them before they reset; there the radius makes little difference (the Inspector says so).

> **Tip:** How much population scaling shortens the time is set by the server's spawn rate settings.

> **Note:** These settings are part of the Rust Build data in the map: a server without the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a> keeps the game's safe zones, quarries and resets, and saving the map in another map editor removes them.

<img src="anim/serverset_safezone.webp" alt="Ticking Remove safe zone on Outpost: the zone is drawn crossed out">

<sub>Ticking Remove safe zone on Outpost: the zone is drawn crossed out</sub>

<img src="../help/img/serverset_safezone.webp" alt="Remove safe zone: the Outpost's safe zone drawn grey and crossed out">

<sub>Remove safe zone: the Outpost's safe zone drawn grey and crossed out</sub>

<img src="../help/img/serverset_quarry.webp" alt="A quarry's own fuel, work and output in the Inspector">

<sub>A quarry's own fuel, work and output in the Inspector</sub>

<img src="../help/img/serverset_spawn30.webp" alt="Outpost with Players can spawn here ticked">

<sub>Outpost with Players can spawn here ticked</sub>

<a name="te-loadout"></a>

## Player spawn loadout

<b>Tools</b> ▸ <b>Entities</b> ▸ <b>Player Spawn Loadout…</b>

Choose what players get when they spawn on your map: clothes, tools, weapons, food, resources, with workshop skins, instead of (or on top of) the game's rock and torch. The loadout is saved with the map, and the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> gives it to players on your server.

1. Open <b>Tools ▸ Entities ▸ Player Spawn Loadout…</b>.
2. Click items in the <b>Game items</b> list on the right to add them. Pick a category or type in <b>Search…</b> to find one; each item shows its icon. Clothes go on the player, weapons, tools, medical items and food on the belt, everything else in the inventory. <b>Starter Kit</b> fills in a small kit to start from.
3. For each item set the <b>Amount</b>, the <b>Place</b> (Clothing, Belt or Inventory) and the <b>Slot</b> (<i>Any</i> = the first free one). Type a workshop <b>Skin</b> ID if you like: the skin's picture and name show next to it (click it to open its workshop page). <b>Details…</b> adds a name, attachments, ammo, water and more (see <a href="tools-entities-sub.md#te-vending">Item details</a>). Use the arrows to change the order and ✕ to remove an item.
4. Tick <b>First spawn</b> (players new to the server, or after a wipe) and / or <b>Every respawn</b> (after dying), and choose <b>Instead of the rock and torch</b> or <b>On top of the rock and torch</b>.
5. <b>How it looks in the player's inventory</b> shows the clothing slots, the belt and the inventory as the player will see them. Every change is one undo step.
6. Save the map and put the <a href="tools-entities-sub.md#te-plugin">server plugin</a> on your server (the Server Plugin window ticks <b>Player spawn loadout</b> for you).

> **Tip:** Players who wake up in their sleeping bag or bed with their things keep what they have; the loadout is for fresh spawns.

> **Tip:** Amounts bigger than an item's stack size become several stacks (5 bandages are a stack of 3 and one of 2).

> **Tip:** ☆ next to a skin saves it; ▾ lists your saved and recent skins with their pictures (only the ones for that item if you like): click one to use it.

> **Tip:** On the server, the plugin's config can turn the loadout off or change when it is given without editing the map.

> **Note:** The loadout is part of the Rust Build data in the map: the game ignores it without the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper plugin</a>, and saving the map in another map editor removes it.

<img src="../help/img/spawn_loadout.webp" alt="A spawn loadout: the starter kit's clothes and the tools on the belt">

<sub>A spawn loadout: the starter kit's clothes and the tools on the belt</sub>

<a name="te-plugin"></a>

## RustBuildHelper server plugin (for server owners)

<b>Tools</b> ▸ <b>Utilities</b> ▸ <b>Server Plugin…</b>

An Oxide (uMod) plugin that reads the entity data from the map when the server starts and puts the sign images, GIFs, skins and scale on the entities, and launches the boats built with the <a href="tools-modes.md#tools-boatplanner">Boat Building Planner</a>. It also flies the map's <a href="tools-paths-sub.md#tpath-ch47">CH47 route</a>, teleports players through linked <a href="tools-entities-sub.md#te-tpdoor">teleport doors</a>, sets the <a href="tools-entities-sub.md#te-boombox">boombox stations</a>, gives players the loot of your <a href="tools-entities-sub.md#te-dig">dig loot areas</a> when they dig with a metal detector, gives them your <a href="tools-entities-sub.md#te-loadout">spawn loadout</a>, grows the <a href="tools-map-sub.md#tm-spawnpop">trees to full size</a> and sets how many trees, ores and collectables the game keeps on the map, applies the <a href="tools-paths-sub.md#tpath-cargo-adv">cargo ship stops, no-leave areas and sinking</a> and lets the server use maps smaller than 1000 m or bigger than 6000 m. It also runs everything the map editors' NPC, vehicle, loot and IO data needs, so no other server extension is required: <a href="tools-entities-sub.md#te-npc">NPC spawners, animals and vehicle spawns</a>, loot and vending profiles, keycard desks, <a href="tools-entities-sub.md#te-io">IO wiring</a> and the map's cargo path. When such an extension is installed, the plugin leaves those parts to it.

1. Open your map and choose <b>Tools ▸ Utilities ▸ Server Plugin…</b>. The window lists every feature of the plugin and shows which ones your map uses (with how many items); those are ticked for you. Tick or untick features yourself, or tick <b>Include everything</b>.
2. Pick the <b>Game branch</b> your server runs: <b>Main</b> (the normal game) or <b>Staging</b> (the test branch). The plugin is made to work with that branch.
3. If your server already runs the server extension your map uses (its Harmony mod in HarmonyMods, or its Oxide / Carbon extension), tick it: the features that extension already runs (NPC spawners, vehicles, loot, vending, keycards, IO, the cargo path, and with the Harmony mod also animals, the hack alarm and CH47 landing) are left out. With neither ticked, the plugin does all of that itself.
4. <b>This map: the map extension runs everything it can</b> is saved with the map, for servers with that extension in version 2.0.19 or newer. The extension then also puts up signs with still pictures and skinned building blocks, and docks the cargo ship at your cargo stops, so these work without this plugin. The plugin still does GIF signs, photo frames, container colours, wallpaper, the time of each cargo stop, no-leave areas and sinking. On a server without the extension the plugin (1.30.0 or newer) does all of it, unless the map's prefab and entity data has a password.
5. The window shows the plugin's size with everything and with your choice. Click <b>Save…</b> and pick a folder: your server's <code>oxide/plugins</code> folder (Carbon: <code>carbon/plugins</code>), or simply the server folder (its plugins folder is used). The plugin is always saved as <code>RustBuildHelper.cs</code> with only the chosen features, so it stays small; if one is already there, you are asked before it is replaced. Next time <b>Save to &lt;folder&gt;</b> saves to the same place in one click.
6. Your server needs <a href="https://umod.org/games/rust">Oxide (uMod)</a>; Carbon loads Oxide plugins too.
7. Saved somewhere else? Copy <code>RustBuildHelper.cs</code> into the server's <code>oxide/plugins</code> folder (Carbon: <code>carbon/plugins</code>).
8. Start the server with your map as usual (<code>+server.levelurl</code> or <code>+server.level</code>). Nothing else is needed: the data travels inside the map file.
9. A few seconds after the start the console shows what was applied, for example <i>12 entities found, 0 not found; 5 signs painted (2 animated), 6 skins, 3 scaled</i>.

| Control | What it does |
| --- | --- |
| rustbuild.reapply | server console / RCON: apply the map data again (for example after an admin repainted a sign) |
| rustbuild.status | server console / RCON: show what was applied |
| rustbuild.tpdoors | server console / RCON: list the <a href="tools-entities-sub.md#te-tpdoor">teleport doors</a> and where they lead; <code>rustbuild.tpdoors reload</code> reads them again. Settings: section <i>Teleport doors</i> of the config |
| rustbuild.boombox | server console / RCON: list the map's <a href="tools-entities-sub.md#te-boombox">boomboxes</a> with their station and whether they play; <code>play</code> / <code>stop</code> / <code>reload</code>. Settings: section <i>Boombox stations</i> of the config |
| rustbuild.sprays &#91;apply&#93; | server console / RCON: how many of the map's <a href="tools-entities-sub.md#te-sprays">sprays</a> were found and kept; <i>apply</i> does it again |
| rustbuild.bskins &#91;apply&#93; | server console / RCON: how many building blocks got their <a href="tools-modes.md#tools-bskins">skin and wallpaper</a>; <i>apply</i> puts them on again |
| rustbuild.dig &#91;test x z &#124; spawn &#124; reload&#93; | server console / RCON: list the <a href="tools-entities-sub.md#te-dig">dig loot areas</a> and their loot tables; <i>test</i> shows which area owns a spot and what 1000 digs there give, <i>spawn</i> adds the extra dig spots now, <i>reload</i> reads them again. Settings: section <i>Dig loot areas</i> of the config |
| rustbuild.ext &#91;reload&#93; | server console / RCON: whether another server extension for map data was found and, if not, what the plugin runs itself: NPC spawners and NPCs alive, animals, vehicles and other respawning prefabs, loot boxes and loot profiles, vending machines, keycard desks, IO wires, the cargo path and Bradley (APC) paths; <i>reload</i> reads the map again. Each part can be switched off in the config (section <i>Map extension features</i>). Admin chat: <code>/showanimalspawns</code>, <code>/showlootspawns</code>, <code>/showvendingspawns</code>, <code>/showentityspawns</code>, <code>/showiowires</code>, <code>/showcargopath</code> |
| rustbuild.safezones &#91;apply &#124; restore&#93; | server console / RCON: how many <a href="tools-entities-sub.md#te-serverset">safe zones</a> were switched off and turrets removed; <i>apply</i> does it again, <i>restore</i> switches the zones back on and brings the turrets back until the next apply |
| rustbuild.quarries &#91;apply&#93; | server console / RCON: how many <a href="tools-entities-sub.md#te-serverset">quarries and pump jacks</a> got their own settings; <i>apply</i> sets them again |
| rustbuild.puzzles &#91;apply&#93; | server console / RCON: how many monument <a href="tools-entities-sub.md#te-serverset">puzzle resets</a> were changed; <i>apply</i> sets them again |
| rustbuild.spawn &#91;test N &#124; reload&#93; | server console / RCON: how much beach the game has for new players, how many safe spots the plugin found and gave, and the <a href="tools-entities-sub.md#te-serverset">Outpost / Bandit Camp respawn points</a>; <i>test 500</i> asks the server for 500 spawn points the way a joining player gets one and counts any that would land at the map centre, inside the ground or under water |
| rustbuild.items &#91;reload&#93; | server console / RCON: how many loot and vending items got their <a href="tools-entities-sub.md#te-vending">item details</a> and the respawn timers of boxes and vending machines (in place, waiting, respawned, boxes of the server extension held until their time); <i>reload</i> reads the config and the map again. Settings: section <i>Item details and respawn timers</i> of the config |
| rustbuild.loadout &#91;give &lt;player&gt; &#124; reload&#93; | server console / RCON: the map's <a href="tools-entities-sub.md#te-loadout">spawn loadout</a> and how often it was given; <i>give</i> gives it to a player now, <i>reload</i> reads the config and the map again |
| rustbuild.populations &#91;count &#124; list&#93; | server console / RCON: the map's <a href="tools-map-sub.md#tm-spawnpop">spawn population settings</a> and how many trees came up full-grown; <i>count</i> counts the full-grown trees and the saplings left on the map |
| rustbuild.tropical | server console / RCON: whether the map is a <a href="tools-map-sub.md#tm-tropical">tropical map</a> and whether the tropical look is on |
| rustbuild.locks &#91;attach&#93; | server console / RCON: how many key and code locks were fitted to their doors; <i>attach</i> fits the ones that aren't on a door yet |
| rustbuild.boats &#91;launch &#124; relaunch&#93; | server console / RCON: the boats' status; <i>launch</i> launches the map's boats that weren't launched for this save yet, <i>relaunch</i> launches all of them again |
| rustbuild.crate &#91;now &lt;n&gt; &#124; reset &#91;n&#93; &#124; reload&#93; | server console / RCON: every crate event with its number, the crate (locked, being hacked, gone and when the new one comes), its CH47 and the scientists still alive; <i>now 2</i> sends event 2's CH47 at once (for testing), <i>reset</i> removes the CH47 and scientists and puts a fresh locked crate back, <i>reload</i> reads the events from the map again. Chat for admins: <code>/rustbuild crate …</code> |
| rustbuild.ch47 &#91;now &#124; drop &#124; leave &#124; reload&#93; | server console / RCON: the CH47 route's status (where the CH47 is, what it is doing, when the next one comes); <i>now</i> starts a flight at once, <i>drop</i> ends the patrol and goes to drop, <i>leave</i> sends it away, <i>reload</i> reads the route from the map again. Chat for admins: <code>/rustbuild ch47 …</code> |
| /rustbuild, /rustbuild reapply | chat: status for everyone; reapply for admins or the permission <code>rustbuildhelper.admin</code> |
| oxide/config/RustBuildHelper.json | every feature has its own on / off switch here, and a feature that is off does nothing at all on the server. Also: sign images, animated GIFs, lock painted signs (players can't repaint them), power for neon signs, skins, scale, match distance, start delay, log every entity, map size override, boats and the boats' owner (a SteamID, 0 = no owner), the CH47 route on or off, minutes before the first CH47 after a start (-1 = the map's respawn time) and whether to replace the game's CH47 event (-1 = as set in the map), building skins and wallpapers on or off and whether to keep wallpaper on sides that are outside, the sections <i>Teleport doors</i>, <i>Dig loot areas</i>, <i>Boombox stations</i>, <i>Player spawn loadout</i> (on or off, add or replace, first spawn / respawn, a chat message) and <i>Spawn populations and full-grown trees</i>, when each feature starts after the server started, and the chat messages. A config from an older plugin is updated by itself on the first start, and the teleport door, boombox and dig settings from their old files in <code>oxide/data</code> are moved in |

#### What it applies, and the limits

- <b>Boats</b> are launched only on the first start of a save: the plugin builds each boat the way the game finishes one at a Boat Building Station, as a floating player boat with its blocks, sails, engines and steering wheel, owned by nobody (or the SteamID in the settings). The boats are then saved by the server like boats players built; later restarts don't add them again, and a wipe (a new save) launches them again. Pieces this server's Rust version doesn't have are left out with a warning.
- <b>Key and code locks</b> (see <a href="tools-entities-sub.md#te-locks">Door locks</a>) are fitted to their doors when the server starts, the way a player puts a lock on a door, and locked: code locks take the code from the map and nobody is authorised, so every player has to enter it; key locks get a key code no key has, so only door controllers open their doors. Players can't pick the map's locks up or change their codes. A lock with no door within 1 m is left where it is and the console says so. The server keeps the locks with their codes in its save; a new code in the map applies after a wipe.
- <b>Building skins and wallpapers</b> (see <a href="tools-modes.md#tools-bskins">Building skins and wallpaper</a>) are put on the map's building blocks when the server starts, with each block's grade. These blocks never collapse, lose their ground or decay. A skin that doesn't belong to a block's grade is left out. The game takes wallpaper off a side that is outside; map buildings are often open, so the plugin keeps the map's wallpaper (setting <i>keep wallpaper on sides that are outside</i>, needs Harmony support in Oxide or Carbon).
- <b>Spray decals</b> (see <a href="tools-entities-sub.md#te-sprays">Spray decals</a>) get their spray (skin) and keep their size; rain and time no longer remove them (water and damage still do). Sprays from a picture without a Workshop ID show the game's default spray.
- <b>Player spawns.</b> A new player is put on a beach the game accepts (see <a href="menu-view.md#view-beachspawn">Beach Spawn Areas</a>). When the map has none, the game drops the player at the map centre inside the ground. The plugin then gives a safe spot instead: an Outpost or Bandit Camp respawn point the map has, else a dry beach or low shore away from monuments, roads, rivers and cliffs with nothing standing on it. Maps where the game finds its own spots are left alone. The Server Plugin window ticks this by itself when your map has little beach spawn area or monument respawn points.
- <b>Safe zones, quarries and puzzle resets</b> (see <a href="tools-entities-sub.md#te-serverset">Server settings</a>) are applied a few seconds after the start. Unloading the plugin gives the monuments their safe zones and turrets back and returns quarries and puzzle resets to the game's values. A quarry's own fuel needs Harmony support in Oxide or Carbon.
- <b>Images</b> go into the server's file storage like player-painted signs; re-applying replaces them, so they don't pile up.
- <b>Animated GIFs</b> play while the plugin is loaded. Each frame change is a small network update, so keep the number of animated signs reasonable. Neon signs can animate by themselves (the <i>spread GIF frames</i> option).
- <b>Skins</b> need a workshop skin that exists for that item. Some entities only show the new skin after players walk away and come back.
- <b>Scale</b> works by attaching the entity to an invisible scaled entity, the way scale plugins do. Only even scaling is possible; entities already attached to something else are not scaled. Unloading the plugin returns them to their normal size.
- <b>Map size override.</b> The game only accepts maps from 1000 to 6000 m and squeezes any other map into that range. With the plugin installed the server uses the size stored in the map (250–8000 m, a bigger map runs at 8000 m; <i>Map size override</i> settings: allow, or force a size). Install the plugin <b>before</b> starting the server: the size is decided while the map loads, so loading it later only shows a warning until the next restart. Generated maps (<code>server.worldsize</code>) keep the game's limits. Needs an Oxide or Carbon build with Harmony support. Rust does not officially support these sizes: test the map with a game client before going live.
- <b>Maps with NPC patrols or protected data.</b> On a map with NPC patrols (or <i>Also protect prefab and entity data</i> in the map password, or a map started in another editor that has such data) the other server extension reads only that data. Rust Build saves everything else there too: IO wires and settings, vending machines and loot crates with their profiles, NPC spawners, vehicle spawns, the cargo path and APC (Bradley) paths, so the extension runs all of it and the plugin doesn't do it twice. Maps saved by an older Rust Build still work: the plugin runs those parts itself until you save the map again.
- The plugin only reads the map file; it never changes it.
- <b>Re-saving the map in another map editor drops the Rust Build data</b> (other editors only write the data they know): keep editing images and skins in Rust Build. The entity scale survives either way.

<img src="../help/img/server_plugin.webp" alt="The Server Plugin window: features this map uses are ticked">

<sub>The Server Plugin window: features this map uses are ticked</sub>

---

← [Tools ▸ Prefabs](tools-prefabs-sub.md) · [How-to contents](README.md) · [Path Tools, Train Tunnels](tools-paths-sub.md) →
