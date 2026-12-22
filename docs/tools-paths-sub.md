<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Tools ▸ Entities](tools-entities-sub.md) · [How-to contents](README.md) · [Tools ▸ Map](tools-map-sub.md) →

# Path Tools, Train Tunnels

Roads, rivers, rails, power lines, the cargo ship route, Bradley (APC) routes, the CH47 (Chinook) route and NPC patrols, plus the underground train tunnel network.

- [Path Tools window](#tpath-tools)
- [CH47 route](#tpath-ch47)
- [Crate events](#tpath-crateevent)
- [NPC patrols](#tpath-npc)
- [Cargo stops](#tpath-cargo-adv)
- [Trails (dirt paths)](#tpath-trails)
- [Rivers like the generator](#tpath-river)
- [Join rails: Snap to nearest rail node](#tpath-railsnap)
- [Train Tunnels](#tpath-tunnels)

<a name="tpath-tools"></a>

## Path Tools window

<b>Tools</b> ▸ <b>Path Tools</b>

Create and edit every kind of path; roads, rails and rivers get Rust's real meshes, trails are dirt only.

1. Open <b>Tools ▸ Path Tools</b> (it has no key by default; give it one in Preferences ▸ Keybindings).
2. Choose the <b>Type</b>: Road, River, Rail, Powerline, Cargo ship (ocean), APC (Bradley), Trail (dirt, no mesh), CH47 (Chinook) or NPC Patrol (scientists). Click <b>New at View</b> (three nodes at the screen centre) or <b>Draw New</b> (click nodes, <kbd>Enter</kbd> finishes).
3. Click a path to select it, click a node to select it and drag it along the terrain; <kbd>Shift</kbd>+click adds nodes to the selection.
4. <kbd>Ctrl</kbd>+click the terrain adds a node at the nearer end; <kbd>Ctrl</kbd>+click a node inserts one before it; <kbd>Del</kbd> deletes nodes.
5. Use the tabs for properties, terrain, APC, cargo, rivers, the CH47 route and NPC patrols.

| Control | What it does |
| --- | --- |
| Nodes tab | Select All, Insert After, Delete Nodes, Split Here, Reverse, Snap to Terrain, Resample 7.5 m, Smooth, node numbers, precise pick; on a rail node <b>Snap to nearest rail node</b> (see <a href="tools-paths-sub.md#tpath-railsnap">Join rails</a>) |
| Settings tab | the selected path's own settings, saved in the map: its name and kind at the top, <b>Tier</b> (rails: ring, branch or siding; roads: ring road, road or trail), spline / start / end, width, pads, fades, random scale, mesh and terrain offset, splat and topology, and <b>Game defaults</b> (the generator's values for that kind of path); power lines show only what they use plus the wires. Every change is one undo step. The line under the path name at the top of the window sums up the selected path; its <b>Settings</b> button opens this tab |
| Terrain tab | Apply to Terrain (height, splat, topology, one undo step); place the armed prefab along the path (spacing, offset, scale, yaw, face along) |
| APC tab | Bradley routes with interest nodes: New Route, Add Interest, Duplicate, To Route, Delete; red = more than 10 m from the route |
| Cargo tab | the cargo ship loop: Create Path / Select Path, Sea Level, <b>Generate new cargo ship path</b> (below) and <b>Advanced mode</b> (see <a href="tools-paths-sub.md#tpath-cargo-adv">Cargo ship stops and sinking</a>) |
| River tab | the procedural generator's river settings and <b>Apply River</b> (see <a href="tools-paths-sub.md#tpath-river">Rivers like the generator</a>) |
| CH47 tab | the CH47 (Chinook) route: drop points, its settings and Check Clearance (see <a href="tools-paths-sub.md#tpath-ch47">CH47 route</a>) |
| NPC tab | the selected NPC patrol: scientists, type, route, walking speed, respawn, aggro range, wait (see <a href="tools-paths-sub.md#tpath-npc">NPC patrols</a>) |

> **Tip:** While Path Tools is open, clicks go to the paths first: a node near the mouse, then a road, river or rail line, even where a monument covers it. Click a prefab away from the paths to select it.

> **Tip:** Node numbers (Nodes tab) follow their node while you drag, after undo / redo and when a co-op partner moves it; on long paths every 2nd or 3rd node is numbered. The cargo loop is drawn through every node in order and closes from the last node back to node 0, however long it is.

> **Tip:** The loop stays in open water and keeps clear of the coast; the sea outside the map counts as open ocean, so islands near the edge get a loop that hugs the map instead of running far outside it.

> **Tip:** If the status says the path could not be finished, raise Max passes or lower the shore distance.

#### Generate a cargo ship path

1. Open the <b>Cargo</b> tab and choose the <b>Method</b>: <i>Game (server)</i> works like a Rust server (a circle that shrinks towards the land until it is <b>Shore distance</b> metres from it), <i>Fast (corners)</i> makes four corners just outside the map.
2. Set the <b>Shore distance (m)</b> (the game uses 200) and, if needed, <b>Max passes</b>.
3. Click <b>Generate new cargo ship path</b>. A progress window shows while it works; the new loop replaces the old one as one undo step.

The loop keeps the shore distance from icebergs, rocks and cliffs in the sea and from oil rigs too, as well as from the land. Place icebergs or other sea prefabs after making the path? <b>Double Check Work</b> lists every place where the path now runs through or next to one; generate the path again to go around them. New procedural maps make the cargo path last, after everything else is placed.

<img src="anim/path_draw.webp" alt="Drawing a new road and dragging its nodes">

<sub>Drawing a new road and dragging its nodes</sub>

<img src="../help/img/path_tools.webp" alt="Path Tools window with a new road">

<sub>Path Tools window with a new road</sub>

<img src="../help/img/path_cargo.webp" alt="Cargo tab: a generated cargo ship loop">

<sub>Cargo tab: a generated cargo ship loop</sub>

<img src="../help/img/path_cargo_close.webp" alt="A 628-node cargo loop closing from node 627 to node 0, numbers on the nodes">

<sub>A 628-node cargo loop closing from node 627 to node 0, numbers on the nodes</sub>

<a name="tpath-ch47"></a>

## CH47 (Chinook) route and crate drops

<b>Tools</b> ▸ <b>Path Tools</b> ▸ <b>Type: CH47 (Chinook) · CH47 tab</b>

Decide where the CH47 flies on your map and where it drops its locked crates, like the APC route with its interest nodes. The route is saved inside the map; the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> flies it on your server. Without the plugin the game ignores it.

1. Open <b>Tools ▸ Path Tools</b>, choose the type <b>CH47 (Chinook)</b> and open the <b>CH47</b> tab.
2. Set the <b>Flight height</b> first (height above the ground or the sea for new nodes, default 50 m).
3. Click <b>New Route</b> (a 600 m circle round the screen centre with one drop point in the middle) or <b>Draw New</b> and click the route node by node, <kbd>Enter</kbd> finishes. A map has one CH47 route.
4. Edit the nodes like any path: drag them (they keep their height above the ground), <kbd>Ctrl</kbd>+click to add, <kbd>Del</kbd> to remove, <b>Smooth</b>, <b>Set Height</b> to put nodes back at the flight height.
5. Click <b>Add Drop Point</b> to put a drop point at the screen centre, then drag the orange spheres to open ground. The orange post shows where the CH47 hovers to drop (30 m up).
6. Set the timings (below) and click <b>Check Clearance</b>. Fix anything it lists (<b>Show Problem</b> flies the camera there), save the map and put the plugin on your server.

| Control | What it does |
| --- | --- |
| Respawn (min) | how often a CH47 comes (default 60 minutes); the next one waits while one is still flying |
| Patrol time (min) | how long it flies the route before it goes to drop (default 20) |
| Crates | how many locked crates it drops (default 1). More drop points than crates: it picks drop points at random each time. Fewer: it visits every drop point and drops the rest there again |
| Leave after (min) | minutes after the last drop before it flies off the map (default 10) |
| After the drop | circle the drop point (like the game's CH47 guarding its crate) or keep flying the route until it leaves |
| Replace the game's CH47 event | the server's own random CH47 crate event is stopped while your route is used, so only your CH47 drops crates; the oil rig CH47s still come |
| Check Clearance | flies the real CH47 (hull and rotors, plus a 2 m margin) along the whole loop at the height the server flies it and tests it against every placed prefab and the terrain; drop points are checked for the CH47 hovering above them, a roof or rock under the crate, and water |

> **Tip:** The CH47 tab shows the loop length and about how long a lap takes, and warns when the route is too short or has fewer drop points than crates.

> **Tip:** Saving the map in another map editor removes the route (it only keeps the data it knows).

#### Making a good route

- <b>Height:</b> 40–80 m above the ground is a good start. The game never lets a CH47 fly lower than 30 m above the ground; parts of the route below that are drawn yellow and the CH47 is lifted there.
- <b>Tall monuments:</b> the launch site, the excavator, the power plant, the oil rigs and the airfield hangars are taller than most routes. Go round them or raise the nodes near them. The server's CH47 climbs over what it sees ahead, but it bobs up and down doing it. Red on the route and red spheres = Check Clearance found something in the way.
- <b>Node spacing:</b> 50–200 m between nodes with gentle bends. The CH47 cuts corners and needs about 100 m to turn, so tight zig-zags are flattened out.
- <b>Make it a loop:</b> the CH47 flies from the last node back to node 0 (the darker leg) and around again. Ending near the start gives an even loop.
- <b>Drop points:</b> flat, open ground away from roofs, trees, rocks, cliffs and water. The crate falls on its parachute from the CH47 hovering 30 m above the point.
- <b>Length:</b> a loop shorter than 800 m (or with fewer than 3 nodes) is too short to follow. The plugin then patrols random monuments instead, the way the game's own CH47 does, and still drops at your drop points.

#### On the server

The CH47 spawns out at sea like the game's CH47, flies to your route, patrols it for the patrol time, flies to the drop points and drops the game's locked crates (with its scientists on board, as usual), then leaves after the leave time and despawns past the map edge. If players shoot it down, the next one comes at the next respawn time. Server owners can check it with <code>rustbuild.ch47</code> and start one at once with <code>rustbuild.ch47 now</code> (see <a href="tools-entities-sub.md#te-plugin">Server plugin</a>).

<img src="../help/img/path_ch47.webp" alt="A CH47 route round a power plant: Check Clearance found a cooling tower in the way (red sphere); orange posts are drop points">

<sub>A CH47 route round a power plant: Check Clearance found a cooling tower in the way (red sphere); orange posts are drop points</sub>

<img src="../help/img/path_ch47_tips.webp" alt="CH47 tab: timings, what to do after the drop, and tips for a good route">

<sub>CH47 tab: timings, what to do after the drop, and tips for a good route</sub>

<a name="tpath-crateevent"></a>

## Crate events (locked crate + CH47 reinforcements)

<b>Inspector</b> ▸ <b>Crate event (on a hackable locked crate)</b>

Make your own oil rig style event anywhere on the map: when a player starts hacking a locked crate you placed, a CH47 flies in along your flight path, lands at your landing point and heavy scientists jump out, run to the crate and guard it. After the crate was looted or destroyed it comes back, locked again, after the respawn time. Every crate can have its own event. The event is saved inside the map; the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> runs it on your server. On maps that carry data for the other server extension the event is also saved as one of its CH47 landing zones, so that extension (version 2.0.8 or newer) can run it without the plugin: its CH47 flies straight in from the map edge and lands with your number of scientists, and the crate respawns on your respawn time. The flight path, hack time and flight height are used only when the plugin runs the event. With both installed the plugin leaves the event to the extension, so only one CH47 comes.

1. Place a hackable locked crate from the prefab library (search <i>codelockedhackablecrate</i>; the normal one and the oil rig one both work) and select it.
2. In the <b>Inspector</b> click <b>Add Crate Event</b>. Rust Build picks a flat, open landing spot about 50 m from the crate (green pad) and a flight path that comes in from the nearer map edge (purple), with a yellow line from the pad to the crate.
3. Set the <b>Respawn</b> time, the number of <b>Heavy scientists</b> (1–11, the oil rigs bring 6–11) and, if you like, the <b>Hack time</b> (0 = the server's normal 15 minutes).
4. Click <b>Edit Flight Path</b> to edit the path in Path Tools: drag the nodes (they keep their height above the ground), <kbd>Ctrl</kbd>+click to add nodes, <b>Snap to Terrain</b> puts them back at the flight height. Drag the white sphere on the pad to move the landing point. Click the crate again for its settings.
5. Or move the landing point with <b>Find Landing Spot</b> (the best open spot near the crate) or <b>Landing at View</b> (the ground at the screen centre).
6. Read the warnings under the buttons and click <b>Check Clearance</b>, then save the map and put the plugin on your server.

| Control | What it does |
| --- | --- |
| Event enabled | switch the event off without losing the path and settings |
| Respawn (min) | minutes after the crate was looted or destroyed before a new locked crate appears at the same spot (default 30) |
| Heavy scientists | how many the CH47 brings (1–11, default 6) |
| Hack time (min) | how long the hack takes; 0 = the server's setting (normally 15 minutes) |
| Flight height (m) | height above the ground or the sea for new path nodes and Set Height (default 60) |
| Check Clearance | flies the real CH47 (hull and rotors) along the path and parks it on the landing point, and lists every placed prefab in the way |
| Remove Event | removes the event from this crate; <kbd>Ctrl</kbd>+<kbd>Z</kbd> brings it back. Deleting the flight path in Path Tools does the same |

> **Tip:** Each crate keeps its own event, so you can have a quiet crate with 2 scientists and a hard one with 11.

> **Tip:** The event follows the crate when you move it; deleting the crate hides the event and Undo brings both back.

> **Tip:** Saving the map in another map editor removes the events (it only keeps the data it knows).

#### A good landing spot and flight path

- <b>Landing spot:</b> flat, open ground 30–100 m from the crate. A CH47 needs a space about 30 m across: no trees, rocks, roofs, walls or power lines within about 15 m. The pad turns orange and the Inspector warns when the spot is not flat, under water, too close to the crate (the CH47 would land on it), more than 150 m away (the scientists have far to run) or has prefabs next to it.
- <b>Not in water:</b> heavy scientists can't swim to the crate. Keep the pad on dry land, also at low spots near the coast.
- <b>Flight path:</b> start it out at sea or at the map edge, where the CH47 appears, and bring it in over low ground. 50–80 m above the ground clears most things; go round or over tall monuments. The CH47 slows down and lands from the last node, so end the path 40–100 m before the pad, coming in from the open side.
- <b>Monuments:</b> landing inside a monument's walls or between buildings often fails. A spot just outside works better: the scientists walk the rest of the way.
- <b>Check Clearance</b> before you save: red on the path or a hit at the landing point means the CH47 would touch something there.

#### On the server

Nothing happens until a player starts hacking the crate. Then the CH47 appears at the first node of the path, flies it, lands on the pad, the heavy scientists get out and run to the crate, and the CH47 takes off and leaves the map. The scientists attack players who come close to the crate and despawn a few minutes after the crate was looted. If the landing spot is blocked the CH47 gives up after a few minutes and leaves (the scientists get out if it is close). Server owners can list the events with <code>rustbuild.crate</code> and send a CH47 at once with <code>rustbuild.crate now 1</code> (see <a href="tools-entities-sub.md#te-plugin">Server plugin</a>).

<img src="../help/img/crate_event.webp" alt="A crate with its event: the flight path in from the sea, the landing pad (green = no warnings) and the Inspector's Crate event settings after Check Clearance">

<sub>A crate with its event: the flight path in from the sea, the landing pad (green = no warnings) and the Inspector's Crate event settings after Check Clearance</sub>

<img src="../help/img/crate_event_path.webp" alt="Editing the flight path in Path Tools: node numbers, the descent to the pad, the landing point (white sphere) and the dashed line to the crate">

<sub>Editing the flight path in Path Tools: node numbers, the descent to the pad, the landing point (white sphere) and the dashed line to the crate</sub>

<a name="tpath-npc"></a>

## NPC patrols (scientists that walk a path)

<b>Tools</b> ▸ <b>Path Tools</b> ▸ <b>Type: NPC Patrol (scientists) · NPC tab</b>

Draw a path and scientists walk it on your server: up and down a road, round a monument, along a wall. When a player shoots them or comes close enough to be seen, they attack; when the player is dead or gets away, they walk back to their path and carry on. A map can have as many patrols as you like, each with its own scientists and settings. The patrols are saved inside the map. On your server they need the server extension that runs the map's NPC spawners and NPC paths (the one map makers use for map NPCs); play mode lets you try them out.

1. Open <b>Tools ▸ Path Tools</b>, choose the type <b>NPC Patrol (scientists)</b> and open the <b>NPC</b> tab.
2. Click <b>New Patrol</b> (four nodes on a 40 m square round the screen centre) or <b>Draw New</b> and click the path node by node on the ground, <kbd>Enter</kbd> finishes. The path is drawn pink with arrows in the walking direction; blue posts show where each scientist starts.
3. Edit the nodes like any path: drag them over the ground, <kbd>Ctrl</kbd>+click to add a node, <kbd>Del</kbd> to remove one, <b>Smooth</b>. Inside a monument, drag a node there and raise it onto the floor with the gizmo's up arrow.
4. Set the patrol (below): how many scientists, which scientists, the route, the walking speed, respawn time, aggro range and the wait at each node. While the patrol is selected a ring around every start post shows how far the scientists see.
5. Press <kbd>Ctrl</kbd>+<kbd>P</kbd> to try it in play mode, then save the map and put it on a server that has the server extension.

| Control | What it does |
| --- | --- |
| Scientists | how many walk this path (0–50, default 2); they start spread evenly along it. 0 keeps the path without scientists |
| Scientist type | the game's scientists: patrol, patrol (arctic), roaming, night vision, heavy (300 health and a big gun), oil rig, cargo ship, or with an LR-300, MP5, shotgun, pistol or any gun, or the junkpile scientist. Their outfit and weapons are the game's; health, damage, aim and loot too unless you set them below |
| Route | <b>Loop</b>: from the last node back to the first and round again (needs 3 nodes or more). <b>Back and forth</b>: to the last node, turn round, back to the first, and again. <b>Once, then stop</b>: to the last node, where they stay |
| Respawn (s) | seconds after a scientist was killed before a new one appears at its start (default 300 = 5 minutes) |
| Aggro range (m) | how far they see a player in front of them with nothing in the way (default 30); they hear players all round at a third of it, and gunshots at twice it. A player who shoots them is attacked from any distance |
| Wait at nodes (s) | how long every scientist stands at each node before it walks on (default 0) |
| Health (0 = game) | the health each scientist spawns with (a patrol scientist has 150, a heavy one 300); 0 keeps the game's |
| Damage × | multiplies all damage they deal: 2 = twice as hard, 0.5 = half; 0 or 1 keeps the game's |
| Aim cone × (0 = game) | how wide their shots spread: below 1 they aim better, above 1 worse; 0 keeps the game's |
| Corpse loot | a loot profile of the map their corpses are filled with instead of the game's own loot (made in the Loot Profile Manager; picking a preset file copies it into the map) |
| Walking speed | how fast they move along the path: the game's default pace, sneak, walk, jog, run, sprint or full sprint |
| Select Next | selects the next patrol of the map and flies the camera there |

> **Tip:** Each patrol keeps its own settings, so you can have two quiet scientists on a road and six heavies round a bunker.

> **Tip:** Maps with NPC paths made elsewhere open with those paths as NPC patrols you can edit; paths you don't change are saved back exactly as they were.

#### What the scientists do

- <b>Patrol:</b> each one first walks to the nearest node, then from node to node at the walking speed, and stands at each node for the wait time.
- <b>Notice you:</b> when you come within the aggro range and one of them can see you, when you get within a third of the range from any side, or when you hit one.
- <b>Fight:</b> they come after you and shoot when they can see you, with the game's own scientist fighting.
- <b>Go back:</b> when you are dead or more than 2.5 times the aggro range away, they walk back to the nearest node of their path and patrol on.
- <b>Killed:</b> a scientist killed by a player lies there and a new one comes at its start point after the respawn time.

#### Making a good patrol

- Keep the path on open ground the scientists can walk on: roads, fields, monument floors. They can't climb rocks or walk through walls; a node they can't reach is skipped.
- 5–30 m between nodes works well. A loop needs at least 3 nodes; back and forth works with 2.
- An aggro range of 20–40 m is like the game's own scientists. Much more and they start shooting from far away.
- Many scientists on a short path walk close together; the NPC tab warns about it.

#### Try it in play mode

In play mode the scientists walk the path in their real outfits with a gun. Walk up to them or shoot them to see them react: they come after you, shoot, and walk back to the path when you get away or die. Your health is shown at the bottom left; the PvP weapons hurt them (a hatchet does 25, the revolver 35 up to 10 m). When they kill you, you stand up again after 5 seconds where you started play mode. Play mode only shows how the patrol behaves; nothing is changed in the map.

#### On the server

The server extension spawns the scientists at their start posts when the server starts and walks them along the path. They fight with the game's own scientist fighting, with the patrol's aggro range, and go back to their path when the fight is over. Play mode copies this closely but not exactly: there scientists also hear gunshots, call in the others of their patrol and give up after 10 seconds without seeing you. The RustBuildHelper plugin is not needed for patrols.

<img src="anim/npc_patrol_draw.webp" alt="Drawing a patrol round a lighthouse: Draw New, click the ground node by node, Enter, then four scientists and one node dragged further out">

<sub>Drawing a patrol round a lighthouse: Draw New, click the ground node by node, Enter, then four scientists and one node dragged further out</sub>

<img src="../help/img/path_npc.webp" alt="NPC tab: a back-and-forth patrol of three heavy scientists (selected, with their aggro rings) and a loop next to it">

<sub>NPC tab: a back-and-forth patrol of three heavy scientists (selected, with their aggro rings) and a loop next to it</sub>

<img src="../help/img/play_npc.webp" alt="Play mode: a heavy scientist that was shot fights back">

<sub>Play mode: a heavy scientist that was shot fights back</sub>

<a name="tpath-cargo-adv"></a>

## Cargo ship stops, no-leave areas and sinking

<b>Tools</b> ▸ <b>Path Tools</b> ▸ <b>Cargo tab</b> ▸ <b>Advanced mode</b>

Make the cargo ship stop at chosen points of its path for as long as you like, keep it from leaving the map in certain areas, and let it sink at the end of its run instead of sailing away. The cargo path itself stays the game's normal cargo path; these settings are saved separately in the map and the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> applies them. Without the plugin the ship sails as usual.

1. Open <b>Tools ▸ Path Tools</b>, the <b>Cargo</b> tab, and make sure the map has a cargo ship path (Create Path or Generate).
2. Tick <b>Advanced mode: stops, no-leave areas, sinking</b>.
3. Set the <b>Stop time</b> (minutes and seconds), select a node of the cargo path and click <b>Add Stop</b> (with no node selected the stop goes on the path nearest the screen centre). A yellow post with its time marks the stop; the ring shows where the ship starts slowing down.
4. Click a stop's post and drag it: it slides along the path. Change the time of the selected stop with the Stop time boxes. <b>Delete Selected</b> (or <kbd>Del</kbd>) removes it.
5. Click <b>Add No-Leave Area</b> for a red circle at the screen centre. Drag its centre to move it and the handle on its edge to make it bigger or smaller (or type the <b>Area radius</b>).
6. For sinking, tick <b>Sink instead of leaving</b>, and <b>Spawn on the path</b> if the ship should appear right on its path. Set the <b>Run time</b> and save the map.

| Control | What it does |
| --- | --- |
| Stop time | how long the ship waits at the selected stop; new stops get this time |
| Snap Stops to Path | puts every stop back on the path after you moved nodes or generated a new path (stops more than 100 m from the path turn orange) |
| No-leave area | while the ship is inside the circle, or would sail out across it, it does not leave: it sails on along its path and tries again 30 seconds later |
| Run time (min) | minutes from spawning until it leaves or sinks; 0 = the server's own setting (50 minutes by default). Time spent at stops counts |
| Sink instead of leaving | at the end of the run a blast goes off at the bow, explosions run along the deck, the scientists die and the ship goes down where it is, with radiation; it is removed once nobody is near |
| Explosions after (s) / Sink speed (m/s) | how long after the first blast the deck explosions start (default 80 s) and how fast it sinks (default 0.85 m/s) |
| Spawn on the path | the ship appears at a random point of the cargo path, facing the way it sails, instead of out at the map edge |
| Also save stops as cargo stop markers | also writes a cargo stop marker at every stop, the kind of marker some other cargo server extensions use; those wait the server's dock time at each stop instead of your stop times |

> **Tip:** The ship sails its path from the last node towards node 0: turn on <b>Node numbers</b> on the Nodes tab to see which way it goes.

> **Tip:** Put no-leave areas round your bases' coast or a harbour so the ship never leaves (or sinks) right there; with sinking on, the wreck stays where it went down.

> **Tip:** Every change is one undo step and is shared with everyone in a co-op session.

> **Tip:** Opening a map that has cargo stop markers turns them into stops you can edit here.

<img src="anim/cargo_stops.webp" alt="Add Stop puts stops on the cargo path (drag them along it); a no-leave area is dragged into place and resized by its edge">

<sub>Add Stop puts stops on the cargo path (drag them along it); a no-leave area is dragged into place and resized by its edge</sub>

<img src="../help/img/path_cargo_adv.webp" alt="Advanced cargo settings: yellow stop posts with their times and a red no-leave area on the cargo path">

<sub>Advanced cargo settings: yellow stop posts with their times and a red no-leave area on the cargo path</sub>

<img src="../help/img/path_cargo_adv_tab.webp" alt="Cargo tab in Advanced mode: stops, no-leave areas, sinking and run time">

<sub>Cargo tab in Advanced mode: stops, no-leave areas, sinking and run time</sub>

<a name="tpath-trails"></a>

## Trails (dirt paths)

<b>Tools</b> ▸ <b>Path Tools</b> ▸ <b>Type: Trail (dirt, no mesh)</b>

Rust's trails are dirt tracks with no road surface. Rust Build draws them as a faint line with a marker on every node, over the dirt they paint.

1. In Path Tools choose the type <b>Trail (dirt, no mesh)</b>: it uses the game's trail settings (4 m wide, Dirt splat, Road topology).
2. Draw it with <b>Draw New</b> or <b>New at View</b>, then edit the nodes like any path.
3. Open the <b>Terrain</b> tab and click <b>Apply to Terrain</b> to paint the dirt and the Road topology under it.

> **Tip:** Any road narrower than 5 m counts as a trail (the standard rule), and so do the generator's own trails: widen a trail past 5 m and it becomes a road with a mesh again.

> **Tip:** Trails are saved unchanged, so maps keep working with Rust and other map editors.

<img src="../help/img/trail.webp" alt="A trail: dirt on the ground, a faint centre line and numbered nodes">

<sub>A trail: dirt on the ground, a faint centre line and numbered nodes</sub>

<a name="tpath-river"></a>

## Rivers like the generator

<b>Tools</b> ▸ <b>Path Tools</b> ▸ <b>River tab</b>

A river you draw gets the same settings and the same shape as the rivers of a generated map: the bed is carved, the banks fade out, it gets wider and deeper downstream and opens into a wide mouth, with gravel on the bed and River and Riverside topology.

1. In Path Tools choose the type <b>River</b> and draw it with <b>Draw New</b> from the source down to the mouth (or select an existing river). <b>Reverse</b> on the Nodes tab flips a river drawn the wrong way; the River tab warns when it runs uphill.
2. Open the <b>River</b> tab and click <b>Generator settings</b> to copy the river settings of <b>New Procedural Map ▸ Rivers</b> (width, depth, fades) onto it, or set them yourself: <b>Width</b>, <b>Depth</b>, <b>Inner fade</b> / <b>Outer fade</b> (how far the banks blend into the land), <b>Inner pad</b> / <b>Outer pad</b>, <b>Width noise</b> (the width varies along the river), <b>Water level</b> and the <b>Bed splat</b>.
3. Choose what to do: <b>Widen downstream</b>, <b>Flow downhill</b> (the nodes follow the land but never climb), <b>Smooth course</b>, <b>Smooth heights</b>, <b>Resample 7.5 m</b>, <b>Carve terrain</b>, <b>Paint splat</b>, <b>River topology</b> and <b>Riverside + cliffs</b>.
4. Click <b>Apply River</b>. The nodes, the terrain, the splat and the topology change together as one undo step.

> **Tip:** The settings are saved with the river, so the map keeps them; Apply River can be used again after you move nodes (undo first to start from the untouched land).

> **Tip:** Water shows wherever the River topology is, so the carved bed fills with water.

<a name="tpath-railsnap"></a>

## Join rails: Snap to nearest rail node

<b>Tools</b> ▸ <b>Path Tools</b> ▸ <b>Nodes tab</b> ▸ <b>Snap to nearest rail node</b>

Rails only join in the game when their ends sit at exactly the same position. This moves a rail node exactly onto the nearest rail end: a node of another rail, or the end of the track inside a trainyard, a train station, a tunnel or another rail prefab.

1. Select a rail and click the node to join (usually its first or last node).
2. The Nodes tab names the nearest rail end and how far away it is, and a cyan marker with a line shows it in the world.
3. Leave <b>Align direction</b> ticked so the last piece of the rail also turns onto the joined track's direction (the game needs them almost straight), then click <b>Snap to nearest rail node</b>. One undo step.
4. When it shows <i>Joined to …</i>, the rail connects in the game.

> **Tip:** A rail end snapped onto a prefab is marked as connected (Start / End on the Settings tab), like the rails the generator builds to stations.

> **Tip:** Rails up to 250 m away are found; the rail ends of prefabs you place yourself count too.

<a name="tpath-tunnels"></a>

## Train Tunnels

<b>Tools</b> ▸ <b>Train Tunnels</b>

Edit the underground train network on Rust's 216 m grid, with stations, monument shafts and entrances; pieces are chosen automatically.

1. Turn on <b>Train Tunnels</b>; a grid appears at tunnel depth. Tick <b>Hide terrain</b> to see underground.
2. <b>Draw</b>: drag across cells; <b>Erase</b>; <b>Select</b>; <b>Entrance</b>: click the terrain.
3. With a cell selected: toggle a station, add a shaft, link a station to an entrance, delete.
4. <b>Build Links</b> creates the connections the game would make. Red cells are dead ends.

<img src="../help/img/train_tunnels.webp" alt="Train tunnel grid with the terrain hidden">

<sub>Train tunnel grid with the terrain hidden</sub>

---

← [Tools ▸ Entities](tools-entities-sub.md) · [How-to contents](README.md) · [Tools ▸ Map](tools-map-sub.md) →
