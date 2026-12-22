<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [File ▸ Co-op](menu-coop.md) · [How-to contents](README.md) · [Help](menu-help.md) →

# Tools ▸ Simulations

Watch server events on your map before you publish it: the cargo ship patrol and harbor docking, the CH47 assault on the oil rigs and the Bradley APC driving its route. Simulations are view only: nothing is selectable, nothing is saved, and everything is removed when you stop, close the window or open another map. In a co-op session they run on the host and everyone sees them (see <a href="menu-coop.md#coop-world">Simulations and Server Spawns together</a>).

- [Cargo Ship Test](#sim-cargo)
- [CH47 assault](#sim-ch47)
- [CH47 route / crate event run](#sim-ch47route)
- [APC (Bradley) Test](#sim-apc)
- [Train Test](#sim-train)
- [Road Bradley](#sim-roadbradley)

<a name="sim-cargo"></a>

## Cargo Ship Test

<b>Tools</b> ▸ <b>Simulations</b> ▸ <b>Cargo Ship Test…</b>

A cargo ship sails the map's cargo path and docks at the harbors, with the server's own speeds, turns and timings.

1. Open <b>Tools ▸ Simulations ▸ Cargo Ship Test…</b>.
2. Choose where the ship starts in <b>Start</b>: <i>Offshore, like the server event</i>, or <i>Near &lt;harbor&gt; (docking test)</i> to see a docking straight away.
3. Choose the <b>Speed</b> (×1 to ×32) and tick <b>Follow camera</b> to fly along with the ship (you can still look around).
4. Click <b>Start</b>. The status line shows what the ship is doing: patrolling to the next path node, approaching a harbor, docked (and when it leaves), or leaving the map.
5. Click <b>Stop</b> to remove the ship.

> **Tip:** If the map has no cargo path, the path a server would generate is used (it is not saved); make your own on the <b>Cargo</b> tab of <a href="tools-paths-sub.md#tpath-tools">Path Tools</a>.

> **Tip:** While docked, the harbor's swing bridges and container blocks move like in the game.

> **Tip:** The test sails the path and the harbors only. Your own cargo stops and no-leave areas (<b>Path Tools ▸ Cargo</b>) are run by the RustBuildHelper plugin on the server, not here.

<img src="../help/img/cargo_sim.webp" alt="Cargo Ship Test: the ship approaching a harbor at ×8">

<sub>Cargo Ship Test: the ship approaching a harbor at ×8</sub>

<img src="../help/img/menu_sim.webp" alt="Tools ▸ Simulations">

<sub>Tools ▸ Simulations</sub>

<a name="sim-ch47"></a>

## CH47 assault on the oil rigs

<b>Tools</b> ▸ <b>Simulations</b> ▸ <b>CH47 Assault (nearest oil rig)… · CH47 Clearance Check (nearest oil rig)… · Oil Rig Locked Crates</b>

Hacking an oil rig's locked crate calls in a CH47 that flies in from about 300 m out, lands on the rig and drops off heavy scientists, like on the server.

1. With <b>Oil Rig Locked Crates</b> ticked (on by default), each oil rig shows a dummy locked crate at the server's spawn spot, labelled <i>Locked Crate (click: CH47 assault)</i>.
2. Click the crate and confirm <b>Simulate CH47 assault</b>, or use <b>CH47 Assault (nearest oil rig)…</b> for the rig nearest the camera.
3. The crate counts down its hack while the CH47 flies in, lands and drops the heavy scientists (11 on the large rig, 6 on the small one). They stay for 30 seconds; then the CH47 takes off and leaves the map.
4. Set the <b>Speed</b> and <b>Follow camera</b> in the window; <b>Stop</b> ends it.

> **Tip:** The flight is the server's own helicopter logic. Stock oil rigs are clear from almost every direction; moving or rotating a rig, or building next to the helipad, can change that, so check again after editing around a rig.

#### Is the oil rig clear enough for the CH47?

1. Use <b>Tools ▸ Simulations ▸ CH47 Clearance Check (nearest oil rig)…</b>, or <b>Check clearance only</b> in the CH47 window: the whole assault runs instantly, without the animation.
2. The CH47's body and both rotors are tested against the terrain and every prefab near its flight path, including your own builds and the rig's cranes and towers. It climbs over and steers around obstacles the way the server's CH47 does.
3. The result pops up and stays in the window: <b>✓ Clear</b>, or <b>✗ Blocked</b> with a list of what it hits (name, part, approach / landing / departure, distance along the path). Click a row to fly there; <b>Select blockers</b> selects them so you can move or delete them.
4. The flight path is coloured by how much room there is, and each hit gets a marker. A slow bump, a rotor blade brushing something or a near miss inside the <b>Safety margin</b> is shown as a warning, not a block.
5. The CH47 always comes in from the map edge nearest the rig. Tick <b>Check clearance only: also test 8 approach directions</b> to see if the rig is clear from every side, for example <i>clear from 7 of 8, blocked from S</i>.

Options: <b>Check collisions</b> (on by default) for the normal fly-through too, and <b>Stop at first hit</b> to freeze the CH47 where it first touches something.

<img src="../help/img/ch47.webp" alt="The CH47 inbound to the oil rig">

<sub>The CH47 inbound to the oil rig</sub>

<img src="../help/img/ch47_landed.webp" alt="Landing on the helipad">

<sub>Landing on the helipad</sub>

<a name="sim-ch47route"></a>

## CH47 route run and crate event run

<b>Tools</b> ▸ <b>Simulations</b> ▸ <b>CH47 Route Run (crate drops)… · Crate Event Run (CH47 + heavy scientists)…</b>

Watch your <a href="tools-paths-sub.md#tpath-ch47">CH47 route</a> and your <a href="tools-paths-sub.md#tpath-crateevent">crate events</a> work before you put the map on a server, like the oil rig CH47 assault: the CH47 flies with the game's own flight model, drops its crates on parachutes or lands and lets the heavy scientists out. View only: nothing is added to the map.

1. <b>CH47 Route Run</b>: the CH47 comes in from outside the route, flies one lap (on the server it patrols for the Patrol time), flies to the drop points and hovers 30 m above each, drops a locked crate that floats down on its parachute, circles the last drop point (or keeps flying the route), then leaves the map.
2. <b>Crate Event Run</b>: select a crate that has a crate event (or the one nearest the camera is used). The CH47 starts at the beginning of the flight path, flies it, lands on the landing point, the heavy scientists get out one by one, run to the crate and stand guard around it, and the CH47 takes off and leaves.
3. Use <b>Speed</b> (×1 to ×32) to watch it faster, untick <b>Follow camera</b> to look around on your own, and <b>Stop</b> to end it and clear the crates and scientists. The window shows what is happening and the time.
4. If the CH47 clips a building or lands badly in the run, move the path or the landing point and use <b>Check Clearance</b> in the CH47 tab or the crate's Inspector.

> **Tip:** The scientists run straight to the crate here; on the server they walk on the game's navigation mesh, so they go round rocks and buildings.

> **Tip:** The run uses the settings saved in the map: number of crates, after-the-drop choice, number of heavy scientists.

<img src="anim/sim_crate_event.webp" alt="Crate Event Run: the CH47 flies the path, lands, and the heavy scientists run to the crate">

<sub>Crate Event Run: the CH47 flies the path, lands, and the heavy scientists run to the crate</sub>

<img src="anim/sim_ch47_route.webp" alt="CH47 Route Run: the CH47 flies its loop and drops locked crates on parachutes at the drop points">

<sub>CH47 Route Run: the CH47 flies its loop and drops locked crates on parachutes at the drop points</sub>

<img src="../help/img/sim_ch47_route.webp" alt="CH47 Route Run: a locked crate on its parachute below the CH47 at a drop point">

<sub>CH47 Route Run: a locked crate on its parachute below the CH47 at a drop point</sub>

<img src="../help/img/sim_crate_event.webp" alt="Crate Event Run: the heavy scientists guard the crate after the CH47 has left">

<sub>Crate Event Run: the heavy scientists guard the crate after the CH47 has left</sub>

<a name="sim-apc"></a>

## APC (Bradley) Test

<b>Tools</b> ▸ <b>Simulations</b> ▸ <b>APC (Bradley) Test… · APC (Bradley) Check Only…</b>

The Bradley APC drives your map's APC route the way the server drives it, and its hull is checked against the terrain and every prefab on the way, so you can see whether it gets past everything.

1. Make an APC route first (Path Tools, type <b>APC (Bradley)</b>, see the <a href="tools-paths-sub.md#tpath-tools">APC tab</a>).
2. Open <b>Tools ▸ Simulations ▸ APC (Bradley) Test…</b> and pick the <b>Route</b>.
3. Choose how it drives: <b>Drive the whole route</b> (every node in order, once round a closed route, so every metre is tested) or <b>Patrol like the server</b> (it picks random interest nodes and drives there along the route).
4. Set the <b>Speed</b> (×1 to ×32) and <b>Follow camera</b>, then click <b>Start</b>; or click <b>Check only</b> (or use <b>APC (Bradley) Check Only…</b>) to run the drive instantly without the animation.
5. The result stays in the window: <b>✓ Clear</b>, or <b>✗ Blocked</b> with what it runs into (and where it gets stuck). Click a row to fly there; <b>Select blockers</b> selects those prefabs so you can move or delete them. <b>Clear</b> removes the markers.

> **Tip:** When the Bradley runs into something it stops, backs up and tries again like on a server; after a minute without getting any further it counts as stuck.

> **Tip:** The driven path is drawn green, near misses inside the <b>Safety margin</b> yellow and contacts red, with the obstacles boxed in red.

> **Tip:** Route problems are listed too: no interest node (the server can't spawn the Bradley), or a node floating above or sunk below the ground (the Bradley can never reach it).

> **Tip:** Untick <b>Check collisions</b> to just watch it drive; <b>Stop at first hit</b> stops where it first touches something.

<a name="sim-train"></a>

## Train Test

<b>Tools</b> ▸ <b>Simulations</b> ▸ <b>Train Test…</b>

The game's train drives over every rail of your map and is checked against everything on the way: power poles, rocks, trees, buildings, monuments, other prefabs and terrain over the track. Each collision is marked on the map and listed, so you can find and fix it before players do.

1. Open <b>Tools ▸ Simulations ▸ Train Test…</b>.
2. Pick the <b>Train</b>: <i>Like the game</i> uses the locomotive on rails above ground and the workcart in the train tunnels, or choose the locomotive or a workcart for all rails. Add <b>Wagons</b> (and which kind) to test a longer train, which swings wider on curves.
3. Set the <b>Clearance</b>: the space the train should keep to the sides and above (anything closer is listed as a near miss). Untick <b>Terrain</b> to skip the check for ground over the track.
4. Click <b>Run all rails</b> to test every rail: map rails, trainyard and station tracks, train tunnels and track pieces, every branch of every junction. Or choose one in the <b>Rail</b> list (the rail selected in Path Tools, or a selected prefab with tracks, is picked when the window opens) and click <b>Run selected rail</b>.
5. With <b>Show the train</b> ticked you watch it drive; use <b>Speed</b> (×1 to ×32) and <b>Follow camera</b>. Untick it to test as fast as possible with a progress bar. <b>Cancel</b> stops the run and keeps what was found so far.
6. <b>Instant check</b> tests every rail right away without the animation, whatever <b>Show the train</b> is set to: the same list of collisions and near misses and the same Auto fix, usually in a few seconds.
7. Bends are checked too: every bend of a map rail tighter than 25 m is listed as <i>Bend too tight</i> with its radius, and a place where a wagon would turn back on the car in front (the game's train jams there) as <i>The train jams</i>. Auto fix offers <b>Widen the bend</b>: the rail is laid on a wider curve between two points further out (a loop where the rail runs out and back over the same ground is cut off, and a siding that starts on the bend is removed with it), bridge decks and junctions stay where they are, and the new line is drawn in blue before you apply it. Where there is no room the row says so: move that rail by hand. The ground in the way of the new line is lowered with it, and the check runs again by itself.
8. Dips and humps are checked too: a dip sharper than a 120 m curve or a hump sharper than an 80 m curve is listed as <i>Slope kink</i> with its radius (the locomotive's overhanging ends scrape the track bed in a sharp dip, its middle on a sharp hump). Auto fix offers <b>Ease the slope</b>: the rail's heights near the kink are laid on a smooth curve that meets the rail's own slope on both sides, and the ground under the rail follows it; bridge decks, junctions and tunnels keep their height.
9. The result stays in the window: <b>✓ Clear</b>, or <b>✗</b> with the number of collisions. Each row shows the prefab (or <i>Terrain over the track</i>), the rail and how far along it the collision is. Click a row to fly there and select the prefab; <b>Select hit prefabs</b> selects all of them so you can move or delete them. <b>Clear</b> removes the markers.
10. <b>Auto fix…</b> suggests a fix for every collision and draws it on the map before anything changes: a prefab moved sideways off the track (green box = its new place), a rock, cliff or tree deleted (red), the ground over the track lowered to the track bed (blue), or the map rail moved away from a monument or anything else that should stay (blue line). Pick another fix in a row's list, untick the ones you don't want, then click <b>Fix</b> on one row or <b>Fix all</b>. Everything applied is one undo step, and the check runs again by itself.

> **Tip:** Collisions get a red marker with a tall line and a name you can see from far away; the driven track is drawn green, near misses yellow, collisions red, and the hit objects are boxed.

> **Tip:** Nothing on the map is changed unless you use Auto fix: the train is only shown, never saved.

> **Tip:** Tracks inside monuments that are not joined to any other track (for example harbour sidings with parked wagons) are never reached by a train in the game, so <b>Run all rails</b> skips them; you can still pick them in the <b>Rail</b> list.

> **Tip:** The terrain check runs on rails above ground; tracks in the train tunnels are under the ground on purpose.

> **Tip:** Wagons are only tested where the whole train fits on the track: at a dead end the engine stops at the last metre and wagons that would stand past the end are left out, and a wagon still on a rail tunnel entrance's own track is not reported for the hill above that tunnel.

> **Tip:** The game's own monuments and tunnel pieces (trainyard, harbours, train stations, tunnels) are built around their tracks: their platforms, buffer stops, parked wagons and the walls behind their track ends are where the game wants them, so they are not listed while the train is on that monument's own tracks. Anything you place on or next to those tracks is still found, and so is a map rail you lay through a monument.

<img src="anim/sim_train_run.webp" alt="Train Test driving the rails of a power plant: hits are marked and listed as it goes">

<sub>Train Test driving the rails of a power plant: hits are marked and listed as it goes</sub>

<img src="../help/img/sim_train.webp" alt="Train Test: all rails driven, a power pole on the track and terrain over a junction marked and listed">

<sub>Train Test: all rails driven, a power pole on the track and terrain over a junction marked and listed</sub>

<img src="../help/img/sim_train_drive.webp" alt="Train Test: the locomotive with two wagons driving through a power pole placed on the track">

<sub>Train Test: the locomotive with two wagons driving through a power pole placed on the track</sub>

<img src="../help/img/sim_train_fix.webp" alt="Auto fix: the power pole moved off the track, the rock deleted and the ground lowered, shown before it is applied">

<sub>Auto fix: the power pole moved off the track, the rock deleted and the ground lowered, shown before it is applied</sub>

<a name="sim-roadbradley"></a>

## Road Bradley

<b>Tools</b> ▸ <b>Simulations</b> ▸ <b>Road Bradley (road patrol)…</b>

On a server the road Bradley event sends Bradley APCs out to patrol your roads. This window shows which roads they can use, drives the Bradley along them the way the server does, and lists what you should fix: no usable road, sharp corners, road nodes it can't reach, slopes that are too steep and prefabs in the way.

1. Open <b>Tools ▸ Simulations ▸ Road Bradley (road patrol)…</b>. With <b>Show roads</b> ticked every road is coloured: green = the Bradley can use it, yellow = warnings, red = problems, grey = not used by the Bradley. The window says how many Bradleys the event keeps on your roads (two for every started 1000 m of map size).
2. Click <b>Check Roads</b>: the Bradley's hull is swept along every road it can use and it drives each road from end to end. The result lists each problem (red ✗) and warning (yellow ⚠) with the road it is on. Click a row to fly there; if a prefab is in the way it is selected so you can move or delete it.
3. To watch it, pick a <b>Road</b> (or <i>Random road</i>, which picks one the way the event does) and how it should <b>Drive</b>: <b>Patrol like the server</b> (it spawns at a random spot on the road, drives to random points along it, waits and turns back at the end of an open road, and keeps going until you stop it) or <b>Drive the whole road</b> (from the first node to the last, once round a loop).
4. Set the <b>Speed</b> (×1 to ×32) and <b>Follow camera</b>, then click <b>Start</b>; <b>Stop</b> ends the drive. Tick <b>Check collisions</b> to have anything it drives into added to the list.

> **Tip:** Roads that run into a monument (a fishing village pier, for example) are often listed as blocked: the Bradley drives right to the end of every road.

> **Tip:** Only paths whose name contains <b>Road</b> (with a capital R) are given to the Bradley. A road path you renamed to something else is shown grey and listed as <i>not used</i>.

> **Tip:** A road is a loop only when its first and last node are exactly the same point. If the ends just come close, the Bradley drives to the end, stops and turns back.

> **Tip:** The Bradley has to get within 2 m of every road node. A node left floating above the ground (or sunk below it) after terrain edits is never reached: the Bradley circles there and gets stuck. Snap the road to the terrain.

> **Tip:** On corners sharper than about 60° it slows to walking pace; on tight bends with many small steps it can swing wide off the road. Slopes over 24° are listed as warnings and over 35° as problems.

> **Tip:** The Bradley destroys barricades and building blocks it touches, so those are listed as warnings, not blockers.

> **Tip:** While road Bradleys are out on a server, the Travelling Vendor does not come.

> **Tip:** Nothing on the map is changed: the Bradley and the colours are only shown, never saved.

<img src="../help/img/sim_roadbradley.webp" alt="Road Bradley after Check Roads: usable roads coloured and named, problems listed (roads running into fishing villages, a satellite dish on a road)">

<sub>Road Bradley after Check Roads: usable roads coloured and named, problems listed (roads running into fishing villages, a satellite dish on a road)</sub>

<img src="../help/img/sim_roadbradley_drive.webp" alt="The Bradley driving a whole road with the camera following it">

<sub>The Bradley driving a whole road with the camera following it</sub>

---

← [File ▸ Co-op](menu-coop.md) · [How-to contents](README.md) · [Help](menu-help.md) →
