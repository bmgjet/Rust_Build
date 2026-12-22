<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [The editor at a glance](tour.md) · [How-to contents](README.md) · [File ▸ Server Save](menu-serversave.md) →

# File menu

Maps, saving, passwords, import and export, and the <a href="menu-coop.md">Co-op</a> submenu. Shortcut: <kbd>F5</kbd> saves.

- [New Map](#file-new)
- [Open, Recent Files, Reload](#file-open)
- [Demo Player](#file-demo)
- [Relay Server](#file-relay)
- [Save, Save As, Verify Map](#file-save)
- [Map Password](#file-password)
- [Autosave](#file-autosave)

<a name="file-new"></a>

## New Map

<b>File</b> ▸ <b>New Map…</b>

Start an empty, flat map of any size.

1. Open <b>File ▸ New Map…</b> (or use the start screen).
2. Drag <b>Map size</b> or type a size in metres.
3. Set the <b>Base height</b> (ground level above the sea).
4. Click <b>Create</b>. The map is created in memory; use <b>Save Map As…</b> to give it a file.

| Control | What it does |
| --- | --- |
| Map size | 300–8000 m, or up to 100,000 m when the editor was started with <code>--no-map-limit</code> (for example <code>RustBuildEditor.exe --no-map-limit</code>). An orange warning appears outside 1000–6000: Rust servers only accept those sizes. Above 8192 m the heightmap stays 4097 × 4097, so the ground gets coarser (about 24 m per height sample at 100 km) |
| Base height (m) | −60 to 300; 20 m gives land with a beach-free flat |
| Create | replaces the open map (asks first when it has changes that are not saved) |

<img src="../help/img/new_map.webp" alt="File ▸ New Map…">

<sub>File ▸ New Map…</sub>

<a name="file-open"></a>

## Open, Recent Files, Reload

<b>File</b> ▸ <b>Open Map… / Recent Files / Reload Map</b>

Open a <code>.map</code> from disk, reopen one of the last eight, or reload the current file.

1. <b>Open Map…</b> and pick a <code>.map</code>. Password-protected maps ask for their password first.
2. <b>Recent Files</b> lists the last maps (hover for the full path).
3. <b>Reload Map</b> reads the file again from disk and throws away unsaved edits (it asks first).

> **Note:** A map that fails to load returns you to the start screen with the error.

<a name="file-demo"></a>

## Demo Player: review a Rust demo (.dem)

<b>File</b> ▸ <b>Open Demo (.dem)…</b>

Play back a demo recorded by a Rust server (<code>demo.record</code>) or game client over its map, like a video: any speed, forwards or backwards, from any player's point of view. Made for server admins reviewing a fight or a suspected cheater: where each player looked, who could see whom, every shot and hit.

1. Open <b>File ▸ Open Demo (.dem)…</b> and pick the demo. A window shows when and on which map it was recorded.
2. Choose the map: the demo's custom map is found in your Rust <code>maps</code> folder when you have played on that server (<b>Open … (found in the Rust maps folder)</b>), or <b>Choose a .map file…</b>; a procedural demo can be <b>generated</b> from its size and seed; <b>Use the map that is open now</b> plays over the current map. A map of a different size is reported, and players then float off the terrain.
3. The <b>Demo Player</b> opens. Press ▶ to play; click or drag on the timeline to jump. The marks on the timeline are kills and deaths (red), hits (orange), the watched player's shots (yellow) and explosions (white).
4. The window starts small: click <b>▸ Overlays</b>, <b>▸ Players</b> or <b>▸ Events</b> to open those parts (click again to fold them away; Rust Build remembers which are open). To see more of the view, press <b>–</b> on the title bar: the window rolls up into its title bar and the demo keeps playing. Drag the bar to the top or bottom edge of the screen to park it there; <b>+</b> or a double-click on the title opens it again.
5. Click a player in the list to watch them, then pick a <b>Camera</b>: <i>Follow</i> (behind them; hold the right mouse button and move to orbit, <b>Dist.</b> sets how far), <i>First person</i> (their eyes, their view), <i>Barrel</i> (from the weapon along the aim), <i>Bullet / projectile</i> (rides along the next bullet, rocket or cannon ball they fire until it lands, then back to their eyes) or <i>Free camera</i> (fly as usual).
6. Click an event (kill, death, hit, headshot, shot) to jump just before it and watch the player involved.
7. To save a clip, set <b>In</b> and <b>Out</b> on the timeline, press <b>● Save MP4…</b>, choose the video size, frame rate and speed, then where to save the file.
8. <b>Close Demo</b> or the ✕ on the title bar stops the playback and removes the demo.

| Control | What it does |
| --- | --- |
| ⏮ −5s ◂ ▶ ▸ +5s ⏭ | start / back 5 s / one frame back / play-pause / one frame forward / forward 5 s / end (In and Out when set) |
| Speed | 0.1× to 16×; ◂ speeds play backwards |
| Loop | repeats the In–Out range |
| Aim pointers | a line from each player's eyes along their view, with a dot where it hits something |
| Boxes | a wireframe box around every player: <b>green</b> = the watched player can see them, <b>red</b> = something is in the way, <b>blue</b> = the watched player, grey = dead or sleeping |
| Labels | name, health, held item and distance over each player, and names over animals, ores, loot, vehicles and other things; which ones and how far away: see <b>Labels by category</b> below |
| Labels by category | <b>View ▸ Overlays ▸ Relay / Demo Player Labels</b> turns the labels for <i>Players</i>, <i>NPCs</i>, <i>Animals</i>, <i>Ores</i>, <i>Loot</i> (crates, barrels, supply drops, dropped items, bodies), <i>Vehicles</i> and <i>Other</i> on or off. <b>Label Distances…</b> (Preferences ▸ General) sets how far from the camera each kind still gets a label: players 1000 m, NPCs 150 m, animals, ores and loot 100 m, vehicles 300 m to begin with; <i>Other</i> starts off. The same settings are used by the Relay Server live view |
| Players in the 3-D view | every player is the game's player model in the clothes they wore at that moment of the demo (changing when they change clothes), holding their active item; scientists wear their uniforms |
| Visibility colours | colours boxes, labels and the player list by line of sight from the watched player's eyes (terrain, the map's buildings and rocks, and the bases and boats in the demo) |
| Terrain blocks sight | counts the terrain in that test; switched off by itself when the map does not match the demo |
| Bullets | bullet tracers along their flight path with a flash where they land (red on a player); trails behind rockets and cannon balls |
| NPCs / Trees / ores | show or hide scientists and other NPCs, and the trees, ores and pickups the server spawned |
| Slow motion bullets | the bullet camera slows the playback while a bullet flies |
| Players | name, SteamID, team, health and kills / deaths, hits / shots; click to watch |
| Events | kills, deaths, hits and headshots (or every shot, everything, or only the watched player) |

> **Tip:** A demo only holds what the server sent to the recorded player: players and bases out of their range appear and disappear as they come into view. Boats, ships and everything on them stay with the player however far they sail.

> **Tip:** Bullets are drawn from the shot's start and speed with Rust's bullet drop; where the game reported an impact the tracer ends there, and a hit on a player counts towards the hits in the player list.

> **Tip:** Kills are credited to whoever hit the player last before they died.

> **Tip:** Videos use the encoder from Preferences ▸ Recording. A recording that is interrupted is kept in Cinematic Mode ▸ Video ▸ Recordings and can be encoded again.

<img src="anim/demo_player_boats.webp" alt="A demo playing: a player's wooden boat alongside the cargo ship, with the timeline running in the Demo Player window">

<sub>A demo playing: a player's wooden boat alongside the cargo ship, with the timeline running in the Demo Player window</sub>

<img src="../help/img/demo_player.webp" alt="The Demo Player at sea: a player's wooden boat beside the cargo ship, with aim pointers, boxes, labels and the player list">

<sub>The Demo Player at sea: a player's wooden boat beside the cargo ship, with aim pointers, boxes, labels and the player list</sub>

<img src="../help/img/demo_bullet.webp" alt="Bullet camera riding a bullet towards a boat">

<sub>Bullet camera riding a bullet towards a boat</sub>

<a name="file-relay"></a>

## Relay Server (admin): watch and run a live server

<b>File</b> ▸ <b>Relay Server (admin)…</b>

Run a live Rust server from the editor without joining the game: the server's map with its players and entities drawn in 3-D as things happen, the player list, the server console, chat, every server setting and the entities in the world. Kick, ban, mute, revive, set health, give items, teleport players to each other, lock, open or remove entities and change settings. Commands go over the server's RCON (its web console); the live world comes from Rust's own relay, which every Rust server has built in.

1. On the server, turn on web RCON: <code>rcon.web 1</code>, an <code>rcon.port</code> and an <code>rcon.password</code> of 8 characters or more. Nothing has to be installed on the server.
2. On the start screen click <b>Relay Server (admin)…</b> (or <b>File ▸ Relay Server (admin)…</b> with a map open). Type the server's address, its RCON port and the password. <b>Remember</b> keeps the password, encrypted for your user account on this PC.
3. Under <b>Live view</b> keep <b>Receive the server's relay on this PC</b> and pick a port. <b>Server reaches this PC at</b> is your PC's address as the server sees it: <i>automatic</i> works for a server on your own PC or network; for a rented server type your public address and open or forward that port to this PC.
4. Keep <b>Point the server's relay at this PC when connecting</b>: Rust Build sets the server's <code>relay.&#42;</code> settings over RCON (a new random token, the invisible relay player) and restarts its relay — it asks first. When you can't use RCON, <b>Copy server setup commands</b> and paste them into the server's console.
5. Click <b>Connect</b>. The server sends its map (it opens by itself), a save of the whole world and then the live stream. Profiles keep every server you use.
6. Work in the <b>Relay Server (admin)</b> window: pick a player in <b>Players</b> and use the buttons under the list, type commands in <b>Console</b>, double-click a setting in <b>Server</b> to change it, double-click an event or entity to fly the camera there.
7. <b>Disconnect</b> (Overview tab) stops the server's relay so it no longer sends to your PC.

| Control | What it does |
| --- | --- |
| Overview | the RCON and relay connections (packets per second, encryption), the server's name, players, frame rate and uptime; open the server's map, pick a <code>.map</code> or generate the procedural map from its size and seed; open the world save in the Server Save editor; show the live world, NPCs, trees and ores; <b>Labels…</b> chooses which names are shown over players, NPCs, animals, ores, loot and vehicles and up to what distance (also <b>View ▸ Overlays ▸ Relay / Demo Player Labels</b>; ore labels need <b>Trees / ores</b> on); camera: free, follow the selected player or their eyes; <b>Ask before changing the server</b> |
| Players | everyone online (name, SteamID, health, ping, time online, team, address) and the sleepers in the world; <b>Bots / NPCs</b> lists them too. Go to, Follow, Kick (or silent), Ban (permanent, 1 hour, 1 day, 1 week, 30 days), Mute, Unmute, Set health, Revive, Wound, Kill, Give item (every item by short name), Teleport to player, Bans (unban), Copy SteamID |
| Console | the server's console output live, and a command line with history (<kbd>Up</kbd> / <kbd>Down</kbd>); commands that only show information run at once, the others ask first |
| Chat | global, team and local chat as it is written; <b>Say</b> sends a message to everyone as SERVER |
| Server | every server setting with its value and help text, searchable; change a value, save the world, keep the changed settings after a restart, set the time of day, restart the relay |
| Events | players joining, leaving, dying, being wounded and respawning, explosions, admin actions, refused relay connections and errors, with where it happened |
| Entities | the entities nearest the camera or found by name, id or owner SteamID; every field the server sends for the selected one; Who owns it, Authorised, Lock, Unlock, Open, Close, Repair, Upgrade, Downgrade, Remove |
| Admin log | every change this window made on the server, with the command and the server's answer, also written to <code>relay&#95;admin.log</code> in the Rust Build data folder |

> **Tip:** The live stream carries what happens around players; the rest of the world comes from the save the server sends when its relay starts. Online players are also drawn where RCON reports them (every 5 seconds).

> **Tip:** Players on the server are drawn as the game's player model in their clothes, with their name and health above them.

> **Tip:** The server's map and save are kept in the <code>relay</code> folder of the Rust Build data folder.

> **Tip:** <b>Ask before changing the server</b> can be switched off from the confirmation itself; the Overview tab switches it back on.

> **Note:** Five wrong RCON passwords make the server refuse your PC for 5 minutes.

> **Note:** Keep the RCON password and the relay token private. The relay connection is not encrypted except chat and console (all of it with <b>Encrypt all relay traffic</b>), and neither is RCON unless the server has a certificate (<b>Secure (wss)</b>): use it over your own network or a VPN.

> **Note:** RCON can't move a player to a spot on the map, and kick, set health and give item only work on players who are connected.

<img src="../help/img/relay_overview.webp" alt="The live world over the server's map, with the Overview tab">

<sub>The live world over the server's map, with the Overview tab</sub>

<img src="../help/img/relay_players.webp" alt="Players tab, following a player">

<sub>Players tab, following a player</sub>

<img src="../help/img/relay_connect.webp" alt="Connecting: RCON and the relay receiver">

<sub>Connecting: RCON and the relay receiver</sub>

<a name="file-save"></a>

## Save, Save As, Verify Map

<b>File</b> ▸ <b>Save Map / Save Map As… / Verify Map</b> &nbsp; <kbd>F5</kbd>

Save your work, or check that the saved file reads back exactly.

1. <b>Save Map As…</b> picks the file name. Do this first for new and generated maps.
2. <b>Save Map</b> (<kbd>F5</kbd>) writes <code>&lt;name&gt;&#95;edited.map</code> next to the opened file, so the original is never overwritten.
3. <b>Verify Map</b> saves to a temporary file, reads it back with an independent reader and compares prefabs, paths, terrain and entity data. The result is shown at the bottom.

> **Tip:** To overwrite a file on purpose, use Save Map As and choose it.

> **Tip:** Autosave (Preferences ▸ Autosave) keeps timestamped copies next to the map.

<a name="file-password"></a>

## Map Password

<b>File</b> ▸ <b>Map Password…</b>

See whether the open map has a password (standard map data, other editors ask for it too). Protected maps ask for their password before they open, and saving keeps it.

1. Open the map (type its password if it has one).
2. Open <b>File ▸ Map Password…</b>.
3. The status line shows <i>This map has no password</i> or the current password.
4. Save as usual: a protected map keeps its password.

| Control | What it does |
| --- | --- |
| Status line | no password / current password (shown only after you unlocked the map) |

> **Tip:** Passwords use plain ASCII characters. There is no bypass: a forgotten password can't be recovered.

> **Tip:** In co-op only the host can change it; joiners keep a locked copy.

<img src="../help/img/map_password.webp" alt="File ▸ Map Password…">

<sub>File ▸ Map Password…</sub>

<a name="file-autosave"></a>

## Autosave

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>Autosave</b>

Timestamped backup copies while you work.

1. Open <b>Edit ▸ Preferences ▸ Autosave</b>.
2. Tick <b>Autosave enabled</b> and choose the <b>Interval</b> (minutes) and how many <b>Files to keep</b>.
3. Copies are written next to the map as <code>&lt;map&gt;&#95;autosave&#95;&lt;date&gt;.map</code>; the oldest beyond the limit is deleted.

---

← [The editor at a glance](tour.md) · [How-to contents](README.md) · [File ▸ Server Save](menu-serversave.md) →
