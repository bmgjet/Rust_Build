<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Tools ▸ Utilities](tools-util-sub.md) · [How-to contents](README.md) · [Tools ▸ Simulations](tools-sim.md) →

# File ▸ Co-op

Look at and edit the same map together over the network, from two people to a whole community. The host is the admin and decides who may edit: everyone else watches live as a viewer until the host lets them edit. The Co-op menu is a submenu of the File menu.

- [Host a session](#coop-host)
- [Join a session](#coop-join)
- [Public servers, the server browser and favorites](#coop-public)
- [Roles: host, editors and viewers](#coop-roles)
- [Session panel, chat and what syncs](#coop-panel)
- [Admin tools: teleport, go to, kick and ban](#coop-admin)
- [Zones: where players may edit or go](#coop-zones)
- [Private messages](#coop-dm)
- [Play mode together (PvP)](#coop-play)
- [Voice chat](#coop-voice)
- [Simulations &amp; spawns together](#coop-world)
- [Sessions with many players](#coop-many)

<a name="coop-host"></a>

## Host a session

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Host Session…</b>

Share the open map with other Rust Build users.

1. Open the map.
2. Choose <b>File ▸ Co-op ▸ Host Session…</b>, enter your name, the <b>Port</b> (default 28150) and a <b>Password</b>.
3. Optional: an <b>Editor password</b>. People who join with it can edit straight away; people who join with the normal password follow the <b>New players</b> setting (<i>join view-only</i>, the default, or <i>join as editors</i>).
4. Click <b>Start hosting this map</b>.
5. Give the others your IP address, the port and the password. Allow Rust Build through the Windows firewall (and forward the port for internet play).
6. When someone joins view-only, a popup at the bottom left offers <b>Allow editing</b>, <b>Keep view-only</b> or <b>Kick</b>. With more than a few players the popups stop and joins show as short notices; use the session panel instead.

> **Tip:** Give the normal password to people who should only watch and the editor password to the people you build with.

> **Tip:** Five wrong passwords in a row from one address make the host ignore that address for 30 seconds.

<img src="../help/img/coop_panel.webp" alt="File ▸ Co-op ▸ Host Session…">

<sub>File ▸ Co-op ▸ Host Session…</sub>

<a name="coop-join"></a>

## Join a session

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Join Session…</b>

Connect to someone else's map.

1. Choose <b>File ▸ Co-op ▸ Join Session…</b> (or <b>Connect to Co-op…</b> on the start screen).
2. Enter your name, the host's IP address or host name and the port (<i>host:port</i> works too), and click <b>Join session</b>. Or click <b>Public servers…</b> to pick a server from a list (see <a href="menu-coop.md#coop-public">Public servers</a>).
3. Type the password (or the editor password if the host gave you one). The map downloads with a progress line, then your view switches to the host's map, including their unsaved edits.
4. As a viewer you see a <i>VIEW ONLY</i> banner; press <b>Ask to edit</b> and the host can allow it.
5. Lost the connection? The map stays open and a <i>Connection lost</i> message offers <b>Reconnect</b> (also in the session panel), which joins the same session again; the host's choice of role for you is kept.
6. If the host kicks or bans you, you see their message and the shared map closes (back to the start screen; nothing of it is kept on your PC).
7. If joining fails (the host's map can't be opened on your PC, it arrived damaged or the session ended before the map was in), a <i>Could not join</i> message says why and offers <b>Reconnect</b>. Big maps need a lot of memory (a 6000 m map about 10 GB more while it loads): if your PC has too little free, a notice says so before loading; close other programs or use a lower graphics preset. If Rust Build closed while loading, the next start offers another graphics engine (see <a href="troubleshooting.md">Troubleshooting</a>).

> **Tip:** The host and the players need the same Rust Build version (0.1 and 0.2 can't share a session). Otherwise joining stops with <i>This Rust Build version is not compatible with the host's</i>: update to the same version.

> **Tip:** If two players use the same name, the second one is shown with a number, for example <i>Sam (2)</i>.

> **Tip:** When the session ends the map stays open: <b>File ▸ Save Map As…</b> keeps a copy.

> **Tip:** The host sees why a player left (for example <i>left while loading the map</i> or <i>disconnected while loading the map: their editor closed or the connection dropped</i>), and each player's memory and graphics engine are written to the host's log.

<a name="coop-public"></a>

## Public servers, the server browser and favorites

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Join Session… · Host Session…</b>

Find open sessions without swapping IP addresses, host your own for anyone to join, and keep a list of the servers you like.

1. <b>Host a public server:</b> in <b>File ▸ Co-op ▸ Host Session…</b> set <b>Max players</b> (you included), a <b>Server name</b> (3–40 characters) and an optional <b>Description</b>, tick <b>Advertise this server</b> and click <b>Start hosting this map</b>.
2. <b>Address</b>: leave it empty and the list shows the public IP address the Rust Build website sees (<b>Detect</b> shows it). If your IP changes often, enter a host name that points to it, such as a dynamic DNS name; the website only accepts a name that really points to your own IP.
3. A line under the window shows the list state: <i>listed</i> with the time of the last update, or why it isn't listed. Your server is updated once a minute and leaves the list when you stop hosting (or five minutes after the last update if your PC goes offline).
4. With <b>Advertise this server</b> ticked the password may be left empty: anyone can join, with the role you chose under <b>New players</b> (view-only by default). Set a password to keep the server listed but private (a lock is shown).
5. <b>Join a public server:</b> in <b>File ▸ Co-op ▸ Join Session…</b> click <b>Public servers…</b>. The browser lists every advertised server with its name, description, players / limit, ping, map, version and address. Click a column title to sort, type in the search box to filter, tick <b>Hide full</b>, click <b>Refresh</b> to load the list and ping again.
6. Double-click a server (or select it and click <b>Join</b>). Servers with a lock ask for the password; open servers join straight away. Servers of another Rust Build version are greyed out.
7. <b>Favorites:</b> select a server and click <b>Add to favorites</b>, or click <b>Add to favorites</b> in the join window, or type an address on the <b>Favorites</b> tab and click <b>Add</b>. Favorites work for any address, listed or not, and are pinged like the public list.

| Control | What it does |
| --- | --- |
| Players | people in the session / the host's limit; a full session refuses new players with <i>The session is full</i> |
| Ping | round trip to the server in milliseconds; <i>ms&#42;</i> = the server didn't answer the info request (older version or busy), the time is the connection time |
| 🔒 / ★ | password needed / one of your favorites |
| Greyed row | another Rust Build version, or the server didn't answer |

> **Tip:** What the website gets from an advertised server: the server name, description, map file name, players and limit, Rust Build version, port, whether a password is needed, and your address (IP or host name). Nothing is sent while <b>Advertise this server</b> is off, and the browser only downloads the list.

> **Tip:** Players see your address in the list, like for any game server. Advertise only when you are happy for strangers to connect; keep <b>New players</b> on <i>join view-only</i> and promote people you trust.

> **Tip:** Names and descriptions are plain text, shown exactly as typed: invisible characters and line breaks are removed, and words that are not allowed are refused with a message. Choose another name if the list refuses yours.

> **Tip:** For players on the internet the port must be forwarded on your router to this PC, and Rust Build allowed through the firewall.

> **Tip:** The website keeps a few limits so the list stays useful: at most three servers per address, and a short wait after many new listings in an hour.

<a name="coop-roles"></a>

## Roles: host, editors and viewers

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Session Panel…</b>

What each player may do. The host checks every change, so a viewer's map can never change the shared map.

1. For a viewer, every menu item, key and tool that would change the map is greyed out or does nothing, with a short note at the top of the screen saying why.
2. Each player's role is shown in the session panel and under their name over their avatar (<i>host</i>, <i>editor</i> or <i>viewer</i>).
3. If the host makes you a viewer while you are using a tool, the tool closes.

| Control | What it does |
| --- | --- |
| Host (★) | saves the map, sets the map password, decides who may edit and can remove players |
| Editor (✎) | changes the map like the host: prefabs, terrain, paths, entities and everything else; every change appears for everyone at once |
| Viewer (•) | flies around and sees every change live, sees the other players, their pings and the mini map, selects and copies, uses the view options, Map Statistics and Go To Coordinate, walks the map in play mode (and fights there, if the host allows it), chats and can ask to edit |

> **Tip:** Hiding and locking prefabs is shared with everyone, so viewers can't use it; use <b>View ▸ Prefab Visibility Filter…</b> to change only your own view.

<a name="coop-panel"></a>

## Session panel, chat and what syncs

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Session Panel… · Leave / Stop Session · Co-op Settings…</b>

Who is in the session, their roles, chat, and leaving.

1. The list shows everyone, the host first, then editors, then viewers, each with their ping (for example <i>· 42 ms</i>) and role. The heading counts them, for example <i>Players in this session: 12 (host, 2 editors, 9 viewers)</i>.
2. Host: select one or more players (Ctrl / Shift + click) and press <b>Allow editing</b>, <b>View only</b>, <b>Kick…</b> or <b>Ban…</b> (see <a href="menu-coop.md#coop-admin">Admin tools</a>). <b>New players join</b> changes the role of people who join from now on. <b>PvP in play mode</b> decides who can fight in play mode: <i>off</i>, <i>on, not viewers</i> or <i>on, everyone</i> (see <a href="menu-coop.md#coop-play">Play mode together</a>).
3. While someone is joining the host sees <i>downloading 40%</i> and then <i>loading the map</i> after their name; <i>asks to edit</i> marks a waiting request.
4. Type in the chat box and press Enter; with the panel closed, messages pop up on screen. Each player can send a few messages per 10 seconds.
5. <b>Leave / Stop Session</b> ends it (the host's stop ends it for everyone).
6. <b>Co-op Settings…</b> opens Preferences ▸ Co-op: your name and the port (your look is in Preferences ▸ Appearance).

| Control | What it does |
| --- | --- |
| Synced | prefabs (transform, grade, groups, hide/lock, category), terrain layers as tiles, live drags and strokes, paths, APC and cargo, NPC / vehicle / loot / vending / IO, custom topology with its names and colours, water, map resize and rotate; simulations and the host's Server Spawns with everything gathered, broken and looted in play mode (see <a href="menu-coop.md#coop-world">Simulations and Server Spawns together</a>) |
| Visible | each player as their Rust player in the outfit they picked, turning their head and eyes to where they look (from more than 25 m away a view cone shows it), with their name, ping and role, the editors' gizmos, brush rings and placement ghosts, the Building Planner block and grade they are about to build (green where it fits, red where it doesn't), and everyone on the mini map. In play mode the others are animated where they stand: walking, running, crouching, jumping and swimming, with the item in their hand, and the ghost of the block they aim with the Building Plan; players who are flying hover at their camera. A tool nobody has moved for 30 seconds is hidden until it moves again |
| Saving | only the host saves the shared map; joiners can Save As a local copy |
| Appearance | pick your body, face, hair and clothes in Preferences ▸ Appearance (see <a href="preferences.md#prefs-appearance">Appearance</a>) |

> **Tip:** The others' cameras, avatars and drags move smoothly: they are shown about a tenth of a second behind, so a short network hiccup doesn't make them jump.

> **Tip:** A map that arrives while you are still loading waits until your load is done, so nothing is placed twice.

> **Tip:** Whole-map changes are not sent change by change: when someone makes a new procedural map, runs <b>Rerun Generation Steps</b>, <b>Set Up the Terrain</b> or a height map import, or makes any other very big change (500 or more prefabs, 25 or more paths or a quarter of the terrain at once), everyone else is asked first, for example <i>Sam is making a new procedural map. Save a copy of your map first?</i> with <b>Save copy &amp; continue</b>, <b>Continue</b> and <b>Leave session</b> (after 20 seconds it continues by itself). <b>Save copy</b> keeps a copy of your map as it is, listed in <b>File ▸ Recent Files</b>. The change starts once everyone answered; the others then see the loading screen with the map picture and its progress, and get the finished map in one go. <b>Step by Step</b> runs stay live: each step shows up for everyone as soon as it is done.

> **Tip:** Large changes from another player that are not whole-map changes (a few hundred prefabs, for example) show a bar at the top of the screen: <i>Co-op: Receiving Sam's changes</i> while they download, then <i>Co-op: Loading Sam's changes</i> with the prefabs and terrain being added. Your editor keeps running, so you can look around meanwhile; your own edits made during the load are sent right after it. When you make a big change yourself, <i>Sending your changes</i> shows how much has gone out.

<img src="../help/img/coop_roles.webp" alt="Session panel with roles">

<sub>Session panel with roles</sub>

<a name="coop-admin"></a>

## Admin tools: teleport, go to, kick and ban

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Session Panel…</b>

The host, and players the host makes admins, look after the session from the session panel.

1. Select one or more players in the list (Ctrl / Shift + click).
2. <b>Teleport to me</b> brings them to you: their camera moves next to yours, or, if they are walking in play mode, they land on the ground beside you. Several players are placed in a small circle so nobody stands inside another.
3. <b>Go to player</b> (everyone can use it) moves your own camera, or your character in play mode, a few metres from the selected player.
4. <b>Kick…</b> disconnects them; type a message they will see (or leave it empty). They can join again.
5. <b>Ban…</b> disconnects them and stops them joining again, for <i>this session</i>, <i>1 hour</i>, <i>1 day</i>, <i>1 week</i> or <i>permanently</i>, with an optional message. A banned player trying to join gets your message before the password is even asked. Bans follow the player's Rust Build install, not their name, so a new name doesn't get round them.
6. <b>Bans…</b> (host) lists everyone who is banned; <b>Unban</b> lets them back in. Timed and permanent bans are kept after you close Rust Build.
7. <b>Make admin</b> (host) gives the selected players the admin tools (marked ♦ in the list); press it again (<b>Remove admin</b>) to make them editors again.

| Control | What it does |
| --- | --- |
| Host | everything below, plus roles, admins and the ban list |
| Admin (♦) | edits like an editor, teleports players, draws zones, kicks and bans for this session; can't remove the host or another admin |
| Everyone | Go to player and private messages |

> **Tip:** A kicked or banned player's copy of the map closes; a player who only lost the connection keeps theirs.

> **Tip:** Teleporting someone who is confined to a zone puts them at the nearest point inside their zone.

<a name="coop-zones"></a>

## Zones: where players may edit or go

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Zones…</b>

Draw areas on the map and give them to players. An <b>edit zone</b> lets a player change the map only inside it (outside is view-only); a <b>confine zone</b> keeps a player inside it.

1. Open <b>File ▸ Co-op ▸ Zones…</b> (or <b>Zones…</b> in the session panel). Only the host and admins can change zones.
2. Pick the <b>Type</b> (<i>Edit zone</i> or <i>Confine zone</i>), then a shape under <b>Draw new</b>: <b>Rectangle</b> (drag on the map or click two corners), <b>Circle</b> (drag from the centre) or <b>Polygon</b> (click the corners; Enter or double-click finishes, Backspace removes the last corner, Esc cancels).
3. Select the zone in the list to rename it, change its type or colour, <b>Redraw</b> or <b>Delete</b> it.
4. Under <b>Applies to</b> tick the players it is for, or <b>All editors</b> / <b>All viewers</b>. Players are remembered by name, so a player who reconnects is limited again.
5. Zones show as coloured walls on the map and outlines on the mini map for everyone; <b>Show zones on the map</b> hides them on your screen only. Tick <b>Save zones with the map</b> to keep them in the map file for the next session.

| Control | What it does |
| --- | --- |
| Edit zone | the player can place, move, delete, paint and sculpt only inside. A prefab counts as inside when its pivot is. Terrain brushes stop at the edge, a drag that leaves the zone is cancelled and anything else outside is undone with a note at the top of the screen. The host checks every change too |
| Confine zone | the player's camera, or their character in play mode, stops at the edge. A player who still ends up outside is moved back in by the host |
| Several zones | a player with more than one zone of a type may use all of them |

> **Tip:** Edit zones limit editors; viewers still can't edit anywhere. The host and admins are never limited.

> **Tip:** Paths, NPC spawners and other entities count as inside only when all their points are inside; map-wide data (loot profiles, the ocean path, custom topology layers) can't be changed by a player with an edit zone.

<a name="coop-dm"></a>

## Private messages

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Private Messages…</b>

Send a message to one player only.

1. Select a player in the session panel and press <b>Message</b>, or open <b>File ▸ Co-op ▸ Private Messages…</b> and pick a player under <b>New conversation with</b>.
2. Each conversation has its own tab. Type and press Enter.
3. A new message shows a notice, a count on its tab and on the session panel's <b>Message</b> button until you read it.

> **Tip:** Only you and the other player see the conversation. Like everything in a session, the messages pass through the host's computer.

> **Tip:** The same limit as the chat applies: a few messages per 10 seconds. Conversations last until the session ends.

<a name="coop-play"></a>

## Play mode together (PvP)

<b>Tools</b> ▸ <b>Play Mode (walk the map)</b>

Walk the map together in play mode: players bump into each other, fight and kill each other like on a PvP server, and can hunt the animals of the Server Spawns layer.

1. Everyone who wants to take part enters <b>Tools ▸ Play Mode</b>. Players who are walking block each other like walls; players flying in the editor pass through.
2. Everybody sees what the others hold and every attack: the player swings or fires with the game's animation and sound, and a hit shows blood, the damage over the player who was hit and a short flinch. When you hit someone a small ✕ flashes on your crosshair; when you are hit the screen flashes red.
3. Aim at another walking player and press the left mouse button. The weapons do what they do in the game, with the game's reach and speed: rock 10 damage, hatchet 25, pickaxe 30, torch 5, flashlight 15, the hand 5; the <b>Revolver</b> (slot 8) 35 up close, a little less far away, 8 shots, <kbd>R</kbd> reloads.
4. Your health (100) shows at the bottom left, with the PvP setting and your kills and deaths. Hurt players show their health on their name tag.
5. At 0 health you die: everyone sees you fall, the kill appears top right for everyone (<i>Ann killed Bob (Hatchet, 1.6 m)</i>) and you see who killed you. 5 seconds later you stand up again with full health on the ground a few metres from where you fell, away from the player who killed you.
6. With <b>View ▸ Overlays ▸ Server Spawns</b> on, animals block your way and can be hunted (a few hits, then meat and fat go to your inventory). An animal one player kills disappears for everyone; trees, ores, barrels and crates are shared the same way (see <a href="menu-coop.md#coop-world">Simulations and Server Spawns together</a>).
7. The host decides with <b>PvP in play mode</b> in the session panel: <i>off</i>, <i>on, not viewers</i> (viewers can't attack or hunt) or <i>on, everyone</i> (the default). Fighting never changes the map.

> **Tip:** The host keeps everyone's health and checks every hit (PvP on, both players walking, close enough, not faster than the weapon allows, nobody dead), so everybody sees the same health, deaths and kills. A hit that doesn't count shows a short note why.

> **Tip:** Players who join while others are fighting see the current health, who is dead and what everyone holds straight away.

<a name="coop-voice"></a>

## Voice chat and where players look

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>Co-op</b>

Talk to the other players like in the game: you hear the players near you, louder the closer they are, from where their player stands. And every player's head and eyes turn to where they are looking.

1. Open <b>Edit ▸ Preferences… ▸ Co-op</b> and tick <b>Voice chat</b> (it is off until you turn it on; while it is off your microphone is never used and you hear no one). On Android, allow the microphone when asked.
2. Pick your <b>Microphone</b> and press <b>Test microphone</b>: you hear yourself and the <b>Your level</b> bar moves. Set <b>Microphone volume</b> so normal speech fills about half the bar.
3. <b>Talk</b>: <i>Push to talk</i> (hold <kbd>V</kbd> like in the game; change the key in Preferences ▸ Keybindings, group <i>Co-op</i>) or <i>Open microphone</i> (you are heard whenever you are louder than <b>Open microphone level</b>).
4. While you talk, <i>● Talking</i> shows at the bottom of the screen (with <i>nobody in range hears you</i> when no one with voice chat is near). A speaker sign over a player's head and <i>· talking</i> in the session panel show who is talking.
5. To stop hearing someone, select them in the session panel and press <b>Mute voice</b> (only you stop hearing them; press again to unmute). <i>· muted</i> shows next to their name.
6. As host, tick <b>When I host: everyone hears everyone</b> to let every player hear every other at full volume wherever they are.

| Control | What it does |
| --- | --- |
| Range | 60 m with the game's own fall-off: full volume up to 3 m, half at about 15 m, a fifth at 23 m, silent past 60 m. Nothing is sent while nobody who can hear you is in range |
| Voice volume | how loud the others are (0–200 %) |
| Low bandwidth | half the data (about 4 KB/s instead of 8 KB/s while you talk), slightly less clear |
| Heads and eyes | the head, neck and upper body turn towards where the player looks, up and down too; the eyes follow first. Standing still, the body turns once the head can't turn any further; walking, the body faces the way they look. The same for your own player in third-person play mode and for players in demo playback |

> **Tip:** While voice chat is on in a session, <kbd>V</kbd> is only for talking: <i>Show Paths</i> and the third-person switch need another key then (or use Open microphone).

> **Tip:** Voice goes through the host like everything else in a session; the host drops voice from a player who sends far too much.

> **Tip:** Players with an older Rust Build don't hear or send voice; the session panel says so when the host's version has no voice chat.

<img src="../help/img/coop_voice.webp" alt="A player talking (speaker sign) and looking down at something">

<sub>A player talking (speaker sign) and looking down at something</sub>

<img src="../help/img/coop_voice_prefs.webp" alt="Preferences ▸ Co-op ▸ Voice chat">

<sub>Preferences ▸ Co-op ▸ Voice chat</sub>

<a name="coop-world"></a>

## Simulations and Server Spawns together

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Session Panel…</b>

In a session everyone watches the same simulations and walks among the same Server Spawns: a cargo ship, CH47 or Bradley runs once, on the host, and every player sees it in the same place; trees, ore nodes, barrels, crates, collectables and animals stand in the same spots for everyone, and what one player chops, mines, breaks or loots is gone for all.

1. <b>Simulations:</b> start one from <b>Tools ▸ Simulations</b> as usual. It runs on the host and appears for everyone, with the same position, docking, landing, heavy scientists and status line. <b>Speed</b> and <b>Stop</b> in any player's window change it for everybody.
2. The host decides who may start, stop and speed up simulations: the <b>Co-op</b> row in each simulation window offers <i>Only I start simulations</i> or <i>I and editors start simulations</i> (viewers never can; they always see the host's runs).
3. Clearance results are shared: the CH47 flight path, hit markers and blocker list, and the Bradley's driven path and blockers appear in every player's window while the run goes and when it ends. <b>Check clearance only</b> / <b>Check only</b> stays on your own PC, except when the host runs it: then everyone gets the result.
4. <b>Server Spawns:</b> the host's spawns are the session's. When the host clicks <b>Generate</b>, every player gets exactly the same spawns. If the host allows it (the <b>Co-op</b> row in the Server Spawns window: <i>I and editors generate</i>), an editor's <b>Generate</b> asks the host to make new ones for everyone with that editor's seed, density and categories.
5. In play mode, chopping, mining, breaking barrels, opening crates, taking loot and picking things up is shared: a tree falls for everyone (away from the player who felled it), a broken barrel drops the same loot bag for all, a crate shows everyone the same items and is empty for all once someone takes them.
6. Gone spawns come back for everyone after the <b>Respawn</b> time the host sets in the same row (0 = never). Leaving play mode doesn't bring them back while the session runs.

> **Tip:** Players who join later see a simulation that is already running, its results so far, the host's spawns and everything already gathered or looted.

> **Tip:** Only small updates travel during a session: a few hundred bytes a second for a running simulation and a few bytes per hit or pickup. The spawn list is sent once when a player joins or the host generates new spawns.

<a name="coop-many"></a>

## Sessions with many players

<b>File</b> ▸ <b>Co-op</b> ▸ <b>Session Panel…</b>

A session can hold dozens of players, most of them watching. Rust Build keeps the host and every player fast as the session grows.

1. Players near you move as smoothly as ever; players far away, or behind many others, update a few times per second, and players standing still send almost nothing.
2. The nearest 12 players are shown as full animated players; the others as a view cone with their name. Names fade with distance and only the nearest ones are shown, so a crowd doesn't cover the screen.
3. When many people join at the same moment, the host prepares the map once and sends it to all of them; the host keeps working while they download.
4. A big change (pasting thousands of prefabs, a long terrain stroke) is sent once to each player; the player who made it only gets a short confirmation back.

> **Tip:** On a home connection, every viewer needs only a small, steady amount of the host's upload; the map download at the start is the largest part.

> **Tip:** Viewers' selections are not shown to others, so a crowd of viewers doesn't fill the map with boxes.

---

← [Tools ▸ Utilities](tools-util-sub.md) · [How-to contents](README.md) · [Tools ▸ Simulations](tools-sim.md) →
