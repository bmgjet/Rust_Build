# RustBuildHelper — server plugin for RustBuild maps

RustBuild can store things in a map that the game does not load on its own:

- **Images and animated GIFs on signs** — wooden signs, picture frames, banners, neon signs, spinning wheels, pumpkins…
- **Skin IDs** — the workshop skin of doors, boxes, furnaces, rugs and other entities.
- **Scale** — entities (signs, boxes, deployables…) that were scaled in the editor. The game always draws entities at
  their normal size; the plugin makes them bigger or smaller.
- **Player boats** — boats built with the Boat Building Planner. The plugin launches them as real, floating player boats
  on the first start of a save.
- **CH47 route** — the route a CH47 (Chinook) flies and its crate drop points, laid out in Path Tools. The plugin
  spawns the CH47 on your schedule, flies it along the route and drops the locked crates at your drop points.
- **Building skins and wallpaper** — the building skins (Adobe, Brick, Shipping Container, Space Station…) and the wallpaper,
  flooring and ceiling of building blocks, chosen in the Building Planner. The plugin puts them on the map's buildings.
- **Crate events** — a hackable locked crate placed on the map with an event (set in the crate's Inspector): when a player
  starts hacking it, a CH47 flies in along your flight path, lands at your landing point and heavy scientists run to the
  crate and guard it, like at the oil rig. The crate comes back, locked, after its respawn time.
- **Key locks and code locks** — locks placed on doors in the editor. The plugin fits each one to its door and locks it:
  code locks need the code set in the editor, key locks stay locked so only door controllers open their doors.
  Since 1.19.0 storage boxes with a lock slot (large and small wooden boxes and other lockable containers) take them too.
- **Cargo ship stops, no-leave areas and sinking** — the advanced cargo settings from Path Tools ▸ Cargo: the cargo ship
  waits at your stop points, never leaves inside your no-leave areas, and can sink at the end of its run instead of
  sailing away (and appear right on its path instead of at the map edge).
- **Dig loot areas** — areas painted in the editor's Dig Loot Areas window, each with its own loot table: what a player
  digs up with a metal detector there comes from that table (optionally with extra dig spots in the area).
- **Teleport doors** — doors and buttons linked in the editor: opening one (or pressing the button) takes the player to
  the linked door.
- **Boombox stations** — the radio station or mp3 / stream link, volume and power mode (needs IO power or always
  powered) set on boomboxes in the editor.
- **Player spawns** — when the game finds no beach to spawn a new player on, the plugin gives a safe spot instead of the
  map centre inside the ground; the Outpost and Bandit Camp can be respawn points for every player (Inspector ▸ *Players can
  spawn here*).
- **Player spawn loadout** — what a player gets when they spawn (clothes, tools, resources, with skins), set in the editor's
  *Tools ▸ Entities ▸ Player Spawn Loadout…*: on the first spawn and / or every respawn, instead of or on top of the game's
  rock and torch.
- **Spawn populations and full-grown trees** — set in *Tools ▸ Map ▸ Spawn Populations and Trees…*: saplings, dead and
  small trees come up full-grown, spawn folders swapped, more or fewer trees, ores, collectables and logs.
- **Map size override** — the game only accepts map sizes from 1000 to 6000 m and squeezes any other map into that range
  (a 7000 m map becomes 6000 m wide and its edges are lost). The plugin lets the server use the size stored in the map.

This data is saved inside the `.map` file. RustBuildHelper reads it when the server starts and applies it to the
entities of the map.

## Installing

1. Your server needs [Oxide (uMod)](https://umod.org/games/rust) (Carbon also loads Oxide plugins).
2. Copy `RustBuildHelper.cs` into the server's `oxide/plugins` folder (Carbon: `carbon/plugins`).
3. Start the server with your map as usual (`+server.levelurl` or `+server.level` with a custom map). Nothing else is
   needed — the data travels inside the map file.

In RustBuild, **Tools ▸ Utilities ▸ Server Plugin…** saves a `RustBuildHelper.cs` with only the features your map needs (see *Plugin builder* below).

### Ferrite servers

Since 1.29.0 the same `RustBuildHelper.cs` also builds on servers running Rust's new Ferrite engine. The Ferrite plugin
compiler defines `FERRITE`; the file then takes the engine types (`Random`, `Object`, image conversion) from Ferrite instead
of UnityEngine. Everything else is the same game code on both engines, and every Harmony patch target and reflected member the
plugin uses exists on both. Install it the same way, in the plugins folder of the Oxide / Carbon build for your Ferrite server.

Building colours: the game renamed the container colour of building blocks in December 2026 (`colorId` / `SetColorId` on
main and Ferrite, `customColour` / `SetCustomColour` before). The plugin finds whichever the server has, so it works on both.

The server console shows what was applied, for example:

```
[RustBuildHelper] 12 record(s), 340 KB (found by name): 12 entities found, 0 not found; 5 signs painted (2 animated), 6 skins, 3 scaled
```

## Commands

| Command | Where | What it does |
|---|---|---|
| `rustbuild.reapply` | server console / RCON | Apply the map data again (for example after an admin repainted a sign). |
| `rustbuild.status` | server console / RCON | Show what was applied. |
| `rustbuild.boats` | server console / RCON | Show the boats' status. `rustbuild.boats launch` launches the map's boats that were not launched for this save yet; `rustbuild.boats relaunch` launches all of them again. |
| `rustbuild.locks` | server console / RCON | How many key and code locks were fitted to their doors. `rustbuild.locks attach` fits the map's locks that are not on a door yet. |
| `rustbuild.bskins` | server console / RCON | How many building blocks got their skin and wallpaper. `rustbuild.bskins apply` puts them on again. |
| `rustbuild.cargo` | server console / RCON | The cargo settings and every cargo ship: where it is, sailing / waiting at a stop / leaving / sinking. `rustbuild.cargo spawn` starts a cargo ship event now, `egress` ends the run now (it leaves or sinks as set; no-leave areas still apply), `sink` sinks the ships now, `go` lets waiting ships sail on, `reload` reads the settings from the map again. |
| `rustbuild.ch47` | server console / RCON | The CH47 route's status: where the CH47 is, what it is doing, crates dropped, when the next one comes. `rustbuild.ch47 now` starts a flight at once, `drop` ends the patrol and sends it to the drop points, `leave` sends it away, `reload` reads the route from the map again. |
| `rustbuild.tpdoors` | server console / RCON | Lists the teleport doors and buttons found on the map and where each one takes players. `rustbuild.tpdoors reload` reads them from the map again (and reloads their settings). |
| `rustbuild.boombox` | server console / RCON | Lists the map's boomboxes with their station, volume, power mode and whether they play. `rustbuild.boombox play` / `stop` starts / stops all of them (play only those with power), `reload` reads the settings from the map again. |
| `rustbuild.dig` | server console / RCON | Lists the dig loot areas with their loot tables and extra dig spots. `rustbuild.dig test <x> <z>` says which area owns that spot and shows 1000 test digs there (in game, `test` without x z uses your position), `spawn` tops the extra dig spots up now, `reload` reads the areas from the map again (and reloads their settings). |
| `rustbuild.spawn` | server console / RCON | The player spawn status: the game's beach spawn area, safe spots found, how often the plugin had to give one, monument respawn points. `rustbuild.spawn test 500` asks the server for 500 spawn points (the same search a joining player gets) and counts how many would land at the map centre, inside the terrain or under water; `reload` reads the monument respawn points again. |
| `rustbuild.loadout` | server console / RCON | The spawn loadout and how often it was given. `rustbuild.loadout give <player>` gives it to that player now, `reload` reads the config and the map again. |
| `rustbuild.populations` | server console / RCON | The spawn population settings and how many trees / resources were made from the swapped prefabs. `rustbuild.populations count` also counts the live entities of the full-grown prefabs and of the swapped-out ones, `list` shows each swap's count. |
| `/rustbuild ch47` | chat (admins, or permission `rustbuildhelper.admin`) | Same as `rustbuild.ch47` (`/rustbuild ch47 now` …). |
| `rustbuild.crate` | server console / RCON | The crate events: every event with its number, where it is, the crate (locked, being hacked, hacked, gone and when the new one comes), the CH47 and how many scientists are alive. `rustbuild.crate now <n>` sends event n's CH47 at once (for testing), `reset [n]` removes its CH47 and scientists and puts a fresh locked crate there (all events without n), `reload` reads the events from the map again. |
| `/rustbuild crate` | chat (admins, or permission `rustbuildhelper.admin`) | Same as `rustbuild.crate` (`/rustbuild crate now 1` …). |
| `/rustbuild boats` | chat (admins, or permission `rustbuildhelper.admin`) | The boats' status; `/rustbuild boats launch` / `relaunch` like the console command. |
| `/rustbuild reapply` | chat (admins, or permission `rustbuildhelper.admin`) | Same as `rustbuild.reapply`. |
| `/rustbuild` | chat | Show the status. |

Grant the chat permission with `oxide.grant user <name> rustbuildhelper.admin`.

## Settings (`oxide/config/RustBuildHelper.json`)

The plugin writes this file on its first start. **Every feature can be switched off here**: a feature that is off does not
run and its Oxide hooks are unsubscribed (the console says which: *Switched off in the config: n hook(s) unsubscribed*).
Since 1.25.0 the settings of teleport doors, boombox stations and dig loot areas are sections of this file too (they were in
`oxide/data/RustBuildHelper_TeleportDoors.json`, `_Boombox.json`, `_DigAreas.json`): an older config is upgraded on the first
start (*Configuration updated from … to 1.25.0*) and the values in those old files are moved in; the old files are no longer
read. After changing the file: `oxide.reload RustBuildHelper` (or the feature's `reload` command).

The switches, one per feature: *Apply sign images*, *Apply skin IDs*, *Apply entity scale*, *Boats: launch …*, *CH47 route: fly
…*, *Crate events: run …*, *Key and code locks: fit …*, *Cargo ship ▸ Use the map's advanced cargo settings*, *Teleport doors ▸
Enabled*, *Building skins: apply …*, *Dig loot areas ▸ Enabled*, *Underwater labs: …*, *Boombox stations ▸ Enabled*, *Safe
zones: …*, *Quarries: …*, *Puzzle resets: …*, *Spawns: …* (safety net and monument respawn points), *Tropical map: …*, *Player
spawn loadout ▸ Enabled*, *Spawn populations and full-grown trees ▸ Enabled*, and *Map extension features* (*Mode* -1 = never,
plus one switch per part).

| Setting | Default | Meaning |
|---|---|---|
| Apply sign images | true | Paint the stored images on signs and picture frames. |
| Animate GIFs | true | Play animated GIFs by switching the sign's picture on the server. |
| Lock painted signs | true | Players cannot repaint the signs (admins can). |
| Give neon signs power | true | Neon signs only light up with power; this powers them without wiring. |
| Apply skin IDs | true | Set the stored workshop skins. |
| Apply entity scale | true | Make scaled entities bigger / smaller. |
| Match distance (m) | 0.5 | How far an entity may be from its map position and still be found. |
| Seconds to wait after the server started | 5 | Give the server a moment before applying. |
| Log every entity | false | Write one console line per entity (for troubleshooting). |
| Map size override: allow map files outside 1000-6000 m | true | Use the map's own size when it is smaller than 1000 m or bigger than 6000 m (250 – 8000 m; a bigger map runs at 8000 m, the same limit the server extension uses). |
| Map size override: force this size | 0 | Use this size (m) for the loaded map instead of the size stored in it. 0 = the map's size. |
| Boats: launch the map's player boats on the first start of a save | true | Launch the boats stored in the map. |
| Boats: owner SteamID | 0 | Who owns the launched boats (blocks, parts and the boat). 0 = nobody. |
| CH47 route: fly the map's CH47 route | true | Fly the CH47 route stored in the map. |
| CH47 route: minutes after the server started before the first flight | -1 | When the first CH47 comes after a (re)start. -1 = the map's respawn time. |
| CH47 route: replace the game's CH47 event | -1 | Stop the game's own random CH47 crate event while the route is used: -1 = as set in the map, 0 = no, 1 = yes. |
| Building skins: apply the map's building skins and wallpapers | true | Put the stored building skins, container colours and wallpapers on the map's building blocks. |
| Building skins: keep wallpaper on sides that are outside | true | The game removes wallpaper from a side that is outside; map buildings are often open, so the map's blocks keep theirs (needs Harmony support in Oxide/Carbon). |
| Crate events: run the map's crate events | true | Run the crate events stored in the map. |
| Crate events: spawn a missing crate at server start | true | When a crate with an event is not there at the start (looted before a restart), put a new locked crate there at once. Off: it comes after its respawn time. |
| Crate events: match distance (m) | 2 | How far the crate may be from its map position and still be found. |
| Crate events: heavy scientist health | 0 | Health of the scientists the CH47 brings. 0 = the game's. |
| Crate events: scientists guard this radius around the crate (m) | 50 | Players closer to the crate than this are attacked. |
| Crate events: scientists despawn this many minutes after the crate was looted or destroyed | 5 | |
| Crate events: scientists despawn after (min) | 30 | The longest the scientists stay. 0 = only when the crate is gone. |
| Crate events: minutes the CH47 may try to land before it gives up | 4 | After this the scientists get out where it is (if it is close) and it leaves. |
| Spawns: give new players a safe spot when the game finds no beach spawn point | true | See *Player spawns*. |
| Spawns: Outpost / Bandit Camp respawn points from the map | true | Spawn the respawn points ticked in the map. |
| Spawns: monument respawn points can be used while hostile | false | Like the game's own respawn points, hostile players wait until they are no longer hostile. |
| Spawns: when the game finds no beach spot, new players start at those monument respawn points | true | Off: new players get a safe beach spot even when the map has monument respawn points. |
| Key and code locks: fit the map's locks to their doors and boxes | true | See *Key locks and code locks*. |
| Tropical map: turn on the game's tropical look on tropical maps | true | See *Tropical map*. |
| Teleport doors / Dig loot areas / Boombox stations | | Their sections, see those chapters. |
| Player spawn loadout | | See *Player spawn loadout*. |
| Spawn populations and full-grown trees | | See *Spawn populations and full-grown trees*. |
| Seconds after the start delay before each feature starts | 1 / 2 / 3 / 4 / 0.5 | When locks, spawns and map extension features (1 s), building skins and teleport doors (2 s), boomboxes, dig areas and underwater labs (3 s), safe zones, quarries and puzzles (4 s) start after *Seconds to wait after the server started*; the tropical look 0.5 s after the start. |
| Messages ▸ Chat prefix | `[RustBuild] ` | Put before the plugin's chat replies. |
| Messages ▸ No permission for /rustbuild | You don't have permission to use this command. | |
| Config version (set by the plugin) | 1.30.0 | Used to upgrade an older file; leave it alone. |

## Player boats

Boats built in Rust Build's **Tools ▸ Boat Building Planner** are stored in the map. When the server starts with a save
for the first time, the plugin builds every boat the way the game finishes a boat at a Boat Building Station:

1. the hull, floor, wall, … blocks and the parts (steering wheel, sails, engines, anchor, cannons, doors…) are created
   like the building planner creates them, all blocks belonging to one building, owned by nobody or the configured owner;
2. a player boat is spawned at the middle of the blocks on the sea, facing the way the steering wheel faces;
3. the blocks and parts are attached to it and its buoyancy, mass, health and drag are calculated by the game.

The console shows, for example:

```
[RustBuildHelper] 2 boat(s) in the map: 2 launched, 0 already launched for this save
```

The boats are then normal player boats that the server saves. The plugin remembers which boats it launched for the
current save (`oxide/data/RustBuildHelper_boats.json`, keyed by the save's wipe id and the map), so restarting the server
does not add them again. A new save (a wipe) launches them again. Boat pieces that the server's Rust version does not have
are left out with a warning. With an owner set, the owner is authorised on the steering wheel when they are online when
the boats are launched.

## Building skins and wallpaper

Building blocks made in Rust Build's Building Planner can have a building skin and wallpaper (**Skins & wallpaper** in the
planner, or the Inspector). They are stored in the map next to the normal building block data.

A block on its own is saved as a fixed model (it looks the same on every server, with or without plugins, but it is not a
real building block, so nothing can be put on it). A block with a skin, colour or wallpaper is saved as a **real building
block** instead: the server spawns it (at Twigs), and the plugin gives it its grade, skin and wallpaper. Map buildings are
often open or stand without foundations, so the plugin keeps these blocks from collapsing (stability), from being removed
when their ground is missing and from decaying. These blocks need the plugin: without it they stay Twigs.

A few seconds after the server starts the plugin finds each block (same prefab, same place) and:

1. sets its grade and skin the way the game does when a player upgrades with a skin (`ChangeGradeAndSkin`), with the Shipping
   Container colour when one was chosen. A skin that does not belong to the block's grade is skipped, and the colour is
   only used on blocks whose grade has the Shipping Container skin (metal), never on stone or other grades;
2. puts the wallpaper on each side that has one (`SetWallpaper`): walls on both faces, flooring on top of floors and
   foundations, ceilings under floors and roofs. Sides the game does not allow wallpaper on are skipped.

The game takes wallpaper off a side that is outside when the building's stability or decay is checked. With
*Building skins: keep wallpaper on sides that are outside* (default on) the map's blocks keep it. The server saves the skins
and wallpapers with the blocks; applying again changes nothing that is already right.

Maps saved before Rust Build 0.8 have only the fixed models: open the map in Rust Build 0.8 or newer and save it again, then
use the new map (and a new plugin) on the server.

## Key locks and code locks

Key locks (`lock.key.prefab`) and code locks (`lock.code.prefab`) placed on doors in Rust Build spawn as loose entities
when the server loads the map. A moment after the start the plugin fits each one to its door the way the game does when a
player puts a lock on a door (the lock is attached to the door's lock spot and becomes the door's lock), then locks it:

- **Which door:** the nearest door that can take a lock, has no lock yet and whose lock spot is within **1 m** of the lock.
  When two locks are near one door, the closer one gets it. The editor shows the same choice while you place the lock.
- **Code locks** get the 4-digit code set in the editor. Nobody is authorised and there is no guest code, so every player
  has to enter the code to open the door. A code lock without a code stays unlocked, as in the game.
- **Key locks** get a key code that no key has, so no player can open the door by hand. **Door controllers still open
  it**: the game's door controller opens its door without asking the lock (and links to locked doors).
- Players cannot pick the map's locks up or change their codes (admins can change codes).

The console shows, for example:

```
[RustBuildHelper] Locks: 3 lock(s) attached (1 code locks with a code, 0 without a code, 2 key locks), 0 with no door, 0 already on their door
```

A lock with no door in range is left where it is with a warning naming its position. Reloading the plugin does not fit
locks twice: locks already on a door are left alone. The server saves the locks with their doors, codes and locked state,
so later restarts keep them; a code changed in the map applies after a wipe.

## Teleport doors

Doors and buttons linked in Rust Build (Inspector ▸ Teleport) teleport the player who opens / presses them:

- A moment after the door opens the player is moved to the arrival point of the linked door (in front of it, facing away
  from it) the same way the game's own event portals (Halloween / Easter dungeons) move players: a short loading screen
  while the new area loads, then the player stands at the arrival point. The link's name (or the default text) shows as a
  message when they arrive. The door closes again behind them.
- Two-way links work from both doors; one-way links only from the first one. Buttons work the same way.
- Optional per link (set in the editor): a sound effect played where the player leaves, and a server command run when
  they arrive (`$player` = the player's name, `$steamid` = their Steam ID).
- Only the map's own doors and buttons teleport (not ones players build). Locked doors (key / code locks) teleport only
  once they are opened.
- Maps made for TeleportDoors (prefab category `TELEPORT=x,y,z=Name=SFX=CMD`) work too.

Settings are the *Teleport doors* section of `oxide/config/RustBuildHelper.json` (before 1.25.0: `oxide/data/RustBuildHelper_TeleportDoors.json`, moved in on the upgrade):

| Setting | Default | |
|---|---|---|
| Enabled | true | Turn teleport doors off. |
| Require the rustbuildhelper.teleport permission | false | Only players with `rustbuildhelper.teleport` teleport (others: the door closes again). |
| Also read TELEPORT= prefab categories (TeleportDoors maps) | true | |
| Seconds between opening and teleporting | 0.5 | |
| Close the door after teleporting | true | |
| Default loading screen text | Going To New Zone | The arrival message when the link has no name (the game no longer shows custom loading screen text). |
| Match distance (m) between the map position and the door | 0.5 | |

Run `rustbuild.tpdoors reload` after changing them. The console shows, for example:

```
[RustBuildHelper] Teleport doors: 3 teleport door(s) / button(s)
```

## Boombox stations

Boomboxes given a station in Rust Build (click a boombox, or Inspector ▸ Boombox) get it on the server, like bmgjet's
Stations plugin:

- The station is set on the map's boombox when the server starts: one of the game's built-in stations, or your own
  internet radio stream / mp3 link. Players hear it when the boombox plays. The volume is set too.
- **Always powered** boomboxes play without electricity (like the game's static boomboxes) and start playing at once.
  If a wire takes their power away they are powered again and keep playing.
- **Needs IO power** boomboxes play while their power input gets 10 power: they start by themselves when the power
  comes on and stop when it goes, so you can switch them with any switch, timer or sensor. Speakers wired after a
  boombox play the same station.
- Only the map's own boomboxes are changed (not ones players place). Players can still pick another station or stop
  them, as in the game. Map boomboxes do not wear out while playing.

Settings are the *Boombox stations* section of `oxide/config/RustBuildHelper.json` (before 1.25.0: `oxide/data/RustBuildHelper_Boombox.json`, moved in on the upgrade):

| Setting | Default | |
|---|---|---|
| Enabled | true | Turn boombox stations off. |
| Map boomboxes lose no condition while playing | true | Off: they wear out like placed ones (and break after a while). |
| IO boomboxes start playing when power arrives | true | Off: players have to press play. |
| Always-powered boomboxes start playing on server start | true | |
| Seconds between power checks | 2 | |
| Match distance (m) between the map position and the boombox | 0.5 | |

Run `rustbuild.boombox reload` after changing them. The console shows, for example:

```
[RustBuildHelper] Boomboxes: 3 boombox(es)
```

A custom link must start with `http://` or `https://`. Players' game clients play it directly, so it has to be reachable
from the internet (not only from the server).

## Dig loot areas

Areas painted in Rust Build (**Tools ▸ Entities ▸ Dig Loot Areas…**) change what players dig up with a metal detector,
like bmgjet's CanYouDigIt plugin but per area:

- When a player finishes digging a metal detector flag inside an area, the plugin rolls the area's **chance of nothing**
  first, then picks one item from the area's loot table by **weight** (weight 30 is picked three times as often as
  weight 10; 0 = never), with a random amount between min and max, its skin and custom name. The item pops out of the
  ground like the game's own find (same condition and "detected underground" ownership; the metal detector mission
  still counts it).
- Where areas overlap, the one higher in the editor's list wins. Outside every area (or in a switched-off area) the
  game's own loot is used. An area without items keeps the game's loot; only its chance of nothing applies.
- **Extra dig spots:** an area with "Extra dig spots" set keeps that many of the game's metal detector spots per km²
  inside it (on dry ground), topped up every few minutes, on top of the ones the game spawns itself.
- No other plugin is needed: the plugin patches the game's dig (Harmony, built into Oxide and Carbon).

Settings are the *Dig loot areas* section of `oxide/config/RustBuildHelper.json` (before 1.25.0: `oxide/data/RustBuildHelper_DigAreas.json`, moved in on the upgrade):

| Setting | Default | |
|---|---|---|
| Enabled | true | Turn dig loot areas off (the game's loot everywhere). |
| Require the rustbuildhelper.dig permission (players without it get the game's loot) | false | |
| Extra dig spots: spawn the areas' extra metal detector spots | true | |
| Extra dig spots: minutes between top-ups | 5 | |
| Extra dig spots: most per area | 200 | |
| Extra dig spots: prefab | assets/prefabs/tools/metaldetector/metal_detector_source.entity.prefab | |
| Log every dig | false | Writes each dig (player, area, item) to the console. |

Run `rustbuild.dig reload` after changing them. The console shows, for example:

```
[RustBuildHelper] Dig areas: 2 dig area(s): Gold (0.012 km², 2 item(s)), Beach finds (0.05 km², 4 item(s))
```

## CH47 route

Made in Rust Build's **Tools ▸ Path Tools** with the type **CH47 (Chinook)** (one route per map, with drop points and its
settings). The plugin reads it at the start and logs, for example:

```
[RustBuildHelper] CH47 route 'CH47 route': 9 nodes, loop 1837 m, 2 drop point(s), 1 crate(s); every 60 min, patrol 20 min, leaves 10 min after the drop; replaces the game's CH47 event; first flight in 60 min
```

Each flight:

1. A CH47 (the game's `ch47scientists` CH47 with its scientists) spawns at a random point out at sea, like the game's CH47
   event, every **Respawn** minutes (the next one waits while one is still flying).
2. It flies to the route and follows it as a loop (from the last node back to node 0) for the **Patrol time**. The plugin
   only gives the CH47 its targets: the game's own flight controller flies it, keeps it at least 30 m above the ground and
   climbs over obstacles it sees ahead.
3. It flies to **Crates** drop points (picked at random when the map has more drop points than crates; with fewer, it visits
   every point and drops the rest at them again), hovers 30 m above each and drops the game's locked crate (the hackable
   crate on its parachute, exactly like the game's CH47 drop). With no drop points it drops where it is when the patrol
   ends.
4. It circles the last drop point (or keeps flying the route, as set in the map) for the **Leave after** time, then flies
   off the map and despawns.

If players shoot it down, the flight ends (the game drops its remaining crate as usual) and the next CH47 comes at the
next respawn time.

**Too short:** a route with fewer than 3 nodes, or a loop shorter than **800 m** (about 20 seconds of flight — the CH47
cannot follow it, it would only spin), is not flown. The CH47 then patrols random monuments the way the game's own CH47
picks them, and still drops at the map's drop points.

**Replacing the game's event:** when set (in the map or in the config), the plugin cancels the game's CH47 crate event
(Oxide's `OnEventTrigger` hook), so only the route's CH47 drops crates. The oil rig CH47s and admin-called CH47s are not
affected.

If the plugin is unloaded during a flight, the CH47 is handed back to the game's own AI (it drops what it has left and
flies away by itself).

Tips for a good route (also shown in the editor's CH47 tab): 40–80 m above the ground; go round or above tall monuments
(launch site, excavator, power plant, oil rigs, airfield hangars); 50–200 m between nodes with gentle bends; end near the
start so the closing leg is short; drop points on flat open ground away from roofs, trees, rocks and water; keep the loop
longer than 800 m. **Check Clearance** in the CH47 tab tests the real CH47 against the map.

## Crate events

Made in Rust Build: select a hackable locked crate you placed (the normal one, the oil rig one or another hackable crate),
click **Add Crate Event** in its Inspector, set the respawn time, the number of heavy scientists and (optionally) the hack
time, and move the flight path and the landing point. Every crate can have its own event. The plugin logs at the start, for
example:

```
[RustBuildHelper] Crate events: 2 crate event(s): 2 crate(s) found, 0 spawned
```

Each event:

1. The crate is the one the map placed (found at its map position); a missing crate is put back at the start.
2. When a player starts hacking it, a CH47 (the game's `ch47scientists` CH47) spawns at the first node of the flight path
   with the heavy scientists on board (1 – 11, as set; the oil rig CH47s bring 6 – 11) and flies the path. The plugin only
   gives it its targets: the game's own controller flies it and keeps it at least 30 m above the ground on the way.
3. Near the end of the path the game's own landing takes over (the same code that lands the CH47 on the oil rig helipad):
   it comes down on the landing point, the scientists get out one by one, and the CH47 takes off and flies off the map.
4. The scientists run to the crate and stay with it; players who come within the guard radius are attacked. They despawn
   a few minutes after the crate was looted or destroyed, or after the longest time set in the config.
5. When the crate is looted (emptied, the game then removes it) or destroyed, a new locked crate appears at the same spot
   after the event's **Respawn** time. A hack time set in the map makes the hack take that long instead of the server's
   time (normally 15 minutes).

If the CH47 cannot land (the landing spot is blocked or too steep), it gives up after a few minutes: the scientists get out
where it is when it is close, otherwise it leaves. Rust Build's **Check Clearance** and the warnings in the Inspector help to
pick a good spot: flat, open ground 30 – 100 m from the crate, no trees, rocks or roofs within 15 m, not in water.

Unloading the plugin removes the CH47s and scientists it spawned (crates stay).

### With the server extension

A map that carries data for the server extension (NPC patrols, a protected map, a map from the other editor) also gets
every crate event as one of the extension's CH47 landing zones: the crate becomes an entity the extension spawns and
respawns, and a landing zone at the landing point names it. The extension runs landing zones from its version 2.0.8.

| Server has | Who runs the event |
|---|---|
| no extension, or one older than 2.0.8 | the plugin, as described above |
| the extension 2.0.8 or newer, no plugin | the extension: when the crate is hacked a CH47 flies straight in from the edge of the map and lands with the set number of scientists; the crate respawns after the event's Respawn time |
| both | the extension. The plugin logs `crate event(s) left to the server extension` and does not call a second CH47 |

The extension does not know the flight path, the hack time or the flight height: those are used only when the plugin runs
the event. To have the plugin run the events on a server that also has the extension, set **Crate events: leave them to the
server extension…** to `false` in the config — both will then call a CH47 for the same crate unless the extension's own
is turned off.

| Config | Default | Meaning |
|---|---|---|
| Crate events: leave them to the server extension when it runs the map's CH47 landing zones (its 2.0.8 or newer) | true | See the table above. |
| Crate events: mute the game's own CH47 caller within 20.5 m of an event crate (one CH47 comes, not two) | true | Monument parts with the game's own crate spot (the oil rigs') call a CH47 by themselves when a crate is hacked within 20 m. Such a caller near an event crate is silenced while the plugin is loaded, so only the event's CH47 comes. The extension does this itself from its 2.0.10; with an older one the plugin does it. |

## NPC patrols

NPC Patrol paths made in Rust Build (**Tools ▸ Path Tools**, type **NPC Patrol**) are saved as NPC walk paths with NPC
spawners in the map's prefab and entity data, the format the map server extension reads. That extension spawns the
scientists and walks them along the paths; this plugin no longer does (version 1.16.0 removed its own patrol walker so
the two never run the same patrol twice). Install the map server extension on servers that use NPC patrols.

## Cargo ship: stops, no-leave areas, sinking

Made in Rust Build's **Tools ▸ Path Tools ▸ Cargo** with **Advanced mode** on. The cargo path itself stays exactly the
game's normal cargo path data; the extra settings are stored separately, so a server without the plugin simply sails
the normal path. The console shows, for example:

```
[RustBuildHelper] Cargo: 2 stop(s), 1 no-leave area(s), sinks after 30 min, spawns on the path
```

- **Stops:** when a cargo ship passes a stop point (it comes within 100 m and starts moving away again, or gets within
  25 m) it glides to a halt and waits for the stop's time, then sounds its horn and speeds up again. It waits at each
  stop once per lap. Stops don't happen while it docks at a harbour or leaves.
- **No-leave areas:** when the ship's run is over it normally turns away from the map centre and sails off. While it is
  inside a no-leave circle, or would sail out across one, it keeps sailing its path instead and tries again every
  30 seconds (setting below).
- **Run time:** minutes from spawning until it leaves (or sinks). 0 = the server's `cargoship.event_duration_minutes`.
- **Sink instead of leaving:** at the end of the run the ship stops, a blast goes off at the bow, after the set delay
  explosions run along the deck, the scientists on board die and the ship sinks where it is (at the set speed), with
  its radiation rising. Once it is down and no player is within 100 m it is removed (players and corpses on it are
  left in the water). This is the sinking from bmgjet's CargoSinks plugin, built in — no other plugin is needed.
- **Spawn on the path:** a new cargo ship appears at a random point of the cargo path, facing the way it sails,
  instead of out at the map edge.
- **Stop markers:** the editor can also save each stop as a cargo stop marker prefab, the way some other server
  extensions read cargo stops (they wait the server's `cargoship.dock_time` at every stop). On a server without such an
  extension the game would show those markers as map icons; the plugin removes them. A map that only has stop markers
  (no Rust Build cargo settings) still gets its stops, each for `cargoship.dock_time` seconds. If your server runs another
  extension that stops the cargo ship at these markers too, switch one of them off.

If the plugin is unloaded, waiting ships sail on and a ship that is sinking is removed.

Settings (in the config under "Cargo ship (advanced cargo settings)"):

| Setting | Default | Meaning |
|---|---|---|
| Use the map's advanced cargo settings | true | Off: the cargo ship behaves as in the game. |
| Stop at the stop markers of maps without cargo settings | true | Use the map's cargo stop marker prefabs as stops when it has no Rust Build cargo settings. |
| Remove the stop markers' map icons | true | Remove the marker entities a server spawns from the map's stop marker prefabs. |
| Leave the stops to the server extension when the map has them for it (its 2.0.19 or newer; every stop then lasts cargoship.dock_time) | true | See *Let the extension run everything it can* below. |
| Seconds before trying to leave again when a no-leave area blocks it | 30 | |
| Sink mode: seconds after it sank before it is removed | 80 | |
| Sink mode: no player within this many metres before it is removed | 100 | Waits (checks every minute) while players are this close. |

## NPC spawners, animals, vehicles, loot, vending, IO, APC paths without another extension

Maps from the map editors keep NPC spawners, vehicle spawns, loot / vending profiles, IO wiring, the cargo path,
respawning animals and other respawning prefabs in their own map data. Servers usually need a separate server
extension for that. When none is installed (the plugin looks for the extension's Harmony mod in `HarmonyMods` and for
its Oxide / Carbon extension DLL), the plugin does it itself; when one is installed it leaves these parts to it.

**Let the extension run everything it can (its 2.0.19 or newer).** *Tools ▸ Utilities ▸ Server Plugin… ▸ This map: the
Oxide extension runs everything it can* is saved with the map. From 2.0.19 the extension has parts only this plugin did before,
and with the box ticked Rust Build writes them in its format:

| Part | With the box ticked, extension 2.0.19 or newer | Still done by this plugin |
|---|---|---|
| Signs | pictures that don't move, on wooden signs, banners and neon signs | GIFs, photo frames, pumpkins; power for neon signs that aren't wired |
| Building blocks | grade and building skin | container colour, wallpaper |
| Cargo ship stops | the ship docks at the stop, as at a harbour, for `cargoship.dock_time` | the time of each stop, no-leave areas, run time, sinking, spawning on the path |
| Entity size | always, on every map | (does the same; it does not matter which comes first) |
| Maps over 6000 m | always, up to 8000 m; it also turns the deep sea off | maps under 1000 m, a forced size |

So these work on a server that has only the extension. With both installed the plugin leaves them to the extension and says so:

```
[RustBuildHelper] Cargo: 2 stop(s) left to the server extension: the ship docks there for cargoship.dock_time (480 s)
[RustBuildHelper] … 16 sign(s) painted by the server extension
```

To keep the time of each cargo stop, set *Cargo ship ▸ Leave the stops to the server extension …* to `false`, and leave the
box unticked in the editor so the ship doesn't stop twice.

**The same map on a server without the extension.** The extension's data holds entities that are not in the map's prefab list
(IO, vending machines, profile boxes, and with the box ticked signs and skinned blocks). Since 1.30.0 the plugin puts them back
into the map before the world is made when the server has no extension that reads them, and then runs them as on any other map:

```
[RustBuildHelper] 31 map entities saved for the server extension put back into the map: this server has no extension that spawns them
```

This needs the plugin installed before the server starts. A map whose prefab and entity data has a password can only be read by
the extension; the plugin says so. The extension 2.0.19 is made for Ferrite servers.

**Maps with the other editor's protected data.** A map can carry the protected prefab / entity data of the other map editor
(Rust Build writes it for NPC patrols and for *File ▸ Map Password… ▸ Also protect prefab and entity data*; maps started in
the other editor may already have it). On such a map the server extension reads **only** that protected data. Rust Build
(0.8, ext32) therefore saves all the map's extension data into it as well, in the extension's own format: IO entities with
their wires and settings, vending machines and loot containers with their profiles (as the extension's map entities: they are
spawned by the extension, not by the game), NPC spawners, vehicle spawns, the cargo path (first ocean patrol) and APC paths,
plus the loot and vending profiles. The extension then runs all of it and its log lists what it found, for example:

```
[extension] - Map entities: 6 in the map, 6 spawned
[extension] - Loot profiles: 1 ok / Vending profiles: 1 ok / IO wires: 2 ok / APC Bradleys: 1 ok / NPC spawners: 3 ok
[extension] - Cargo ship patrol: 12 points from the map
```

The plugin sees the block is complete (marker block `rustbuild`) and leaves those parts to the extension; once the
extension has spawned its map entities the plugin applies skins, signs and scale to
them again. Lines the extension's older map-data code prints on every such map (*No custom vending machines found in map*,
*No ocean patrol path data found in map file*) are its own: that code only reads maps without the block; the lines that
count are the ones above.

Maps saved by an older Rust Build have only the NPC patrols in the block. There the plugin runs the map's IO, APC paths,
NPC spawners, vehicles, cargo path and loot / vending profiles itself and says so once:

```
This map was saved by an older Rust Build: the plugin runs its IO, APC paths, NPC spawners, vehicles, cargo path and loot / vending profiles (save the map again in Rust Build to have the server extension run them)
```

Note: the server extension's Harmony mod (HarmonyMods) does not read the protected block; use its Oxide / Carbon extension
for maps with NPC patrols.

What it runs:

- **NPC spawners** (scientist, peacekeeper, heavy, junkpile, bandit, murderer, scarecrow): one NPC each, respawned
  after the spawner's min..max seconds when no player is within 30 m; own loadouts, they fight, wander, go home, take
  revenge on the player who shot them; Bradley and monument turrets ignore them. An NPC sleeps (brain and movement
  paused) once no player has been within 140 m of it and its spawner for 30 s, and wakes when one comes near or it is
  hit: config `NPC: sleep while no player is within (m, 0 = never sleep)`. The server extension does the same from its
  2.0.10 (an AI zone round each spawner, 100 m wake distance).
- **Animals** placed in the map: spawned at start, respawned 5 min after they die once no player is within 100 m.
- **Map doors, signs and deployables stay standing** (since 1.30.0): a door in a frame made of static models has no support the
  game knows, so it fell right after the start and came back later without its lock and skin.
- **Vehicle spawns** and other respawning prefabs (doors, signs, deployables, collectables, junk piles, train wagons…):
  checked every 12 min, spawned again when gone and no player is within 80 m; deployables can't be damaged or picked up.
- **Loot profiles** on containers, **loot box respawns**, **vending profiles**, **keycard desks**.
- **IO**: wires, card readers, timers, counters, RF, CCTV, phones, elevators with floors; map IO can't be damaged,
  looted or rewired (flying god admins can). SAM sites in the IO data are static (always powered, endless ammo, repair
  themselves) unless the map sets **Static** to off; a computer station follows its **Static** setting when the map
  sets one (static: players cannot change its cameras).
- **Cargo path** from the map, **hack alarm**, CH47s landing on map landing zones.
- **APC paths**: a Bradley patrols each APC path (in loops, starting at a random interest node; paths without an interest node
  are skipped) and comes back after the game's Bradley respawn time (`bradley.respawndelayminutes`) when destroyed.

Console: `rustbuild.ext [reload]`. Admin chat: `/showanimalspawns`, `/showlootspawns`, `/showvendingspawns`,
`/showentityspawns`, `/showiowires`, `/showcargopath`. Config section *Map extension features*: `Mode` (0 = only
without another extension, 1 = always, -1 = never) and a switch plus settings for each part.

## Underwater labs: crates and NPCs off

Labs built with Rust Build's Underwater Lab Generator bring the game's own crate spawners and underwater dwellers with their
modules. A lab generated with **Loot crates** or **Dwellers (NPCs)** unticked is stored in the map's RustBuild data
(`<uwlabs><lab … loot="0" npc="1" x0 … z1/></uwlabs>`: the lab monument and the lab's box). When the server starts, the plugin
switches off every spawn group / individual spawner inside that box of the kind you turned off (NPC groups are the ones that
spawn NPCs, everything else counts as crates) and removes what they spawned. Unloading the plugin switches them back on.

- Config: `Underwater labs: switch off the crate / NPC spawners of labs marked so in the map` (default true).
- Command: `rustbuild.uwlabs` shows what was switched off; `rustbuild.uwlabs apply` does it again.

## Safe zones removed, quarry and pump jack settings, puzzle resets

Three settings you make in Rust Build's Inspector (section *Server settings*) and the plugin applies when the server starts.
Each is its own feature in the plugin builder and only goes into the plugin when the map uses it. Unloading the plugin puts the
game's values back.

**Remove safe zone** (outpost / compound, bandit camp, fishing villages, stables, apartment complex …): stored as
`<safezone … prefab><zone x y z r/></safezone>` (the monument and the centre / reach of each of its safe zones). The plugin
switches the nearest `TriggerSafeZone` off (players inside lose the safe flag) and removes the auto turrets / sentries inside
it; their prefab, position and rotation are kept in `oxide/data/RustBuildHelper_safezones.json` for the save. Unloading switches
the zone back on and spawns the turrets again. If the server saved while they were gone, a turret whose zone is no longer
marked is spawned again at the next start.

- Config: `Safe zones: switch off the safe zones of monuments marked so in the map (turrets removed)` (default true).
- Command: `rustbuild.safezones` (status), `rustbuild.safezones apply`, `rustbuild.safezones restore`.

**Quarries and pump jacks** (the static stone / sulfur / HQM quarries and pump jacks of monuments, and the static quarry /
pump jack prefabs): fuel item (diesel by default, low grade fuel, crude oil, or none = runs whenever it is switched on), work
per fuel, work per tick and the output per fuel of each resource it makes. Stored as `<quarry x y z prefab fuel wpf work><out
item amount/></quarry>` (x y z = the quarry entity). The nearest static `MiningQuarry` gets `workPerFuel` / `workToAdd`, its
resources are rebuilt and each one's work needed set to *work per fuel ÷ output per fuel* (0 = not made). The fuel is per
quarry: Harmony prefixes on `MiningQuarry.FuelCheck` and `MiningQuarry.CanAcceptItem` (where the game checks
`diesel_barrel`) handle only the quarries with their own fuel; every other quarry runs the game's code. Needs Oxide / Carbon
with Harmony support for the fuel part.

- Config: `Quarries: apply the map's quarry / pump jack fuel and output settings` (default true).
- Command: `rustbuild.quarries` (status), `rustbuild.quarries apply`.

**Puzzle resets** (oil rigs, labs, missile silo, power plant, military tunnels, satellite dish …): reset time, player
detection radius and *scale with population* (on / off / game default). Stored as `<puzzle x y z prefab reset radius
scale/>` (the monument). The plugin finds the monument and changes every `PuzzleReset` in it (or whose closest monument it
is). With scaling on, the game shortens the time as more players are online, by the server's `spawn.min_rate` /
`spawn.max_rate`. Monuments that check their whole area for players (an AI zone) ignore the radius.

- Config: `Puzzle resets: apply the map's monument puzzle reset settings` (default true).
- Command: `rustbuild.puzzles` (status), `rustbuild.puzzles apply`.

## Player spawns: safe spots, Outpost / Bandit Camp respawn points

A new player (or one who dies without a sleeping bag or bed) is put on a beach by the game: mainland beach next to the ocean,
tier 0 or 1, temperate or tundra biome, not on cliffs, roads, rails, rivers, lakes or swamps, at least 50 m from monuments.
A map that has no such beach makes the server log *Couldn't find an appropriate spawnpoint for the player - so spawning at
camera* and puts the player at the map centre, inside the terrain, where they die. Rust Build checks this (save, Beach Spawn
Areas overlay, Double Check, Tools ▸ Map ▸ Fix Beach Spawn Areas, and the procedural generator paints spawn beaches itself);
the plugin is the safety net for maps that still have too little:

- **Safe spot**: Oxide hook `OnFindSpawnPoint`. When the game's own search finds nothing, the plugin gives a ticked Outpost /
  Bandit Camp respawn point, else a dry beach (or low shore) on the mainland above the sea, away from monuments, roads, rivers
  and cliffs, with nothing standing on it. Maps where the game finds its spots are left alone. The plugin builder ticks this
  feature by itself when the map has little beach spawn area or monument respawn points.
- **Players can spawn here** (Inspector ▸ *Server settings* on the Outpost / compound and the Bandit Camp): the game's own
  respawn point for that monument (`StaticRespawnArea`, the softcore / Outpost ones) is spawned there, open to every player:
  it shows on the death screen like a sleeping bag everyone has. Stored as `<monspawn x y z rx ry rz prefab/>`. Not saved by
  the server; unloading the plugin removes it.

1.21.0 also: the map file is read once (it was read again by every feature, also inside the building block stability check:
*Calling 'OnEntityStabilityCheck' took 225ms [GARBAGE COLLECT]*); the IO feature no longer looks up monument prefabs after the
server unloaded them (*Prefab … requires asset scene … to be loaded first*); APC paths get at least three spread interest
points (*REturning default interest zone*); crate events take over a crate the loot respawns put back at the same spot instead
of reporting it gone; with the server extension loaded, loot boxes with a profile are refilled instead of replaced (they came
twice). The extension's own line *loot containers have custom profiles but the profile doesn't exist* on maps with the other
editor's protected data comes from the extension: on such maps it reads only that data and not the loot profiles; the plugin
fills those boxes with their profile.

## Tropical map (feature `tropical`, tropic34)

Rust Build's *Tools ▸ Map ▸ Tropical Map* marks the map as tropical: the protected data block's `tropical` entry (one byte, as the
other map editor writes it) when the map has that block, otherwise `<tropical on="1"/>` in the RustBuild data. In game the look
comes from the replicated convar `deepsea.terrain_everywhere` ("applies the deep sea terrain config and foliage to the whole map").
The server extension sets it from the block while the map loads. The plugin reads both places (the block only when it has no
password) and turns the convar on when the map is tropical and it is still off, so it is never set twice; it is turned off again
when the plugin unloads (only if the plugin turned it on). `rustbuild.tropical` shows the state. The Server Plugin window ticks
the feature for tropical maps.

1.24.0 (tropic34): tropical map feature.

## Map sprays (feature `sprays`, skin37)

Spray decals placed with Rust Build's *Tools ▸ Entities ▸ Spray Decals* (or sprayed in play mode) are the game's spray can decal
entity (`spray.decal.prefab`) in the map, with their skin in the entity record: a built-in spray (the spray decal item's skins)
or a Steam Workshop spray. The server spawns them as map entities; `ApplyAll` puts the skin on them. The game networks a spray's
size only when a player sprays it (`networkEntityScale`), washes sprays off outdoors in rain and lets them decay
(`spray.duration`). The plugin finds the map's sprays at their map spots, networks their size (map scale 1, s, s; they are not put
on a scaled sphere like other scaled entities) and keeps them from rain and decay (Harmony on `SprayCanSpray.RainCheck` and
`DecayEntity.DecayTick`, only for those sprays); water and damage still remove them. `rustbuild.sprays [apply]` shows / redoes it.
Sprays made from a picture without a Workshop ID show the game's default spray.

1.26.0 (skin37): map sprays feature; scaled sprays are no longer parented to a sphere.

1.23.0 (ext32): maps with the protected data block saved by Rust Build 0.8 carry all their extension data there, so the plugin
leaves it to the server extension (no more *protected data* line; older maps get a neutral info line and only the parts the
extension skips). Crate events take the crate being hacked at the event's spot even when it was replaced after the start (the
CH47 always comes). Skins / signs / scale are applied again after the extension spawned its map entities.

1.22.0: teleport doors no longer kick the player (*disconnecting: Attempted to read past the end of the BufferStream*). The old
teleport sent a raw loading-text network message (the trick older teleport plugins use) that the current game client reads
differently; teleports now use exactly the calls of the game's portal (`StartLoading_Quick`, `ForcePositionTo`,
`ForceViewAnglesTo`, network group update), no sleeping, and the text shows as a message on arrival. A player who left during
the teleport could no longer use teleports until a restart; fixed. Map door controllers (the deployable door controller) now
open their door: the game pairs that controller only with the door it was placed on in game, so the plugin pairs it with the
door within 1–2 m (key-locked doors too). Map press buttons without a timer keep the game's 5 s press (they gave 0.25 s, so a
door opened and shut at once); Rust Build now also saves new buttons with 5 s. Tested live on staging with a probe player.

## Player spawn loadout (feature `loadout`, plug36)

*Tools ▸ Entities ▸ Player Spawn Loadout…* in Rust Build: pick game items from a searchable list with icons (by category), set
the amount, a workshop skin and where each goes (clothing, belt or inventory, and the slot), tick *First spawn* and / or *Every
respawn*, and choose *Instead of the rock and torch* or *On top of the rock and torch*. It is saved in the map
(`<loadout first respawn mode><item short amount skin where slot/>…</loadout>` in the RustBuild data).

On the server the game gives a fresh player a rock and a torch (also after every death). The plugin gives the loadout there
(Oxide hooks `OnDefaultItemsReceive` / `OnDefaultItemsReceived`; a first spawn is a player the server just created,
`OnPlayerSpawn`). Players who wake up in a sleeping bag or bed with their things, or who respawn with the game's own
respawn-loadout option, keep what they have. Amounts above an item's stack size are split into stacks; what does not fit goes
anywhere in the inventory.

| Setting (section *Player spawn loadout*) | Default | |
|---|---|---|
| Enabled | true | Off: the game's rock and torch only. |
| Mode | -1 | -1 = as set in the map, 0 = add to the rock and torch, 1 = replace them. |
| Give it on the first spawn | -1 | -1 = as set in the map, 0 = no, 1 = yes. |
| Give it on a respawn | -1 | -1 = as set in the map, 0 = no, 1 = yes. |
| Chat message to the player when it is given | (empty) | Sent to the player each time; empty = none. |

## Spawn populations and full-grown trees (feature `spawnpop`, plug36)

The game keeps the map filled with trees, bushes, ores, hemp, mushrooms, logs, barrels… (its *spawn populations*, each spawning
the prefabs of one folder under `assets/bundled/prefabs/autospawn/`). *Tools ▸ Map ▸ Spawn Populations and Trees…* in Rust
Build sets, per map:

- **Full-grown trees**: saplings, dead trees and small trees are spawned as the full-grown tree of the same biome (arctic,
  tundra, temperate, arid, jungle, tropical; a table of about 100 swaps, each can be switched off or given another target;
  beach birches and some jungle saplings are off by default). Trees placed in the map from those prefabs change too.
- **Resource folder swaps**: a population spawns from another folder (for example arctic saplings and arctic bushes spawn
  arctic forest trees).
- **Amount**: multipliers for trees and bushes, ores, collectables (hemp, mushrooms, berries…) and other resources (logs,
  driftwood, barrels…).

The plugin applies them with Harmony (built into Oxide and Carbon; the idea is bmgjet's GrowTrees plugin): a prefix on
`SpawnPopulationBase.Initialize` swaps the folder, a prefix on `GameManager.FindPrefab(string)` swaps the prefab path (every tree
the server creates from a swapped prefab is the full-grown one), a postfix on `DensitySpawnPopulation.TargetDensity` multiplies
the amount. Swaps whose prefab or folder the running game does not have are left out with a warning. A save made before the
swaps loads its saplings as full-grown trees (the old prefab id in the save is fixed in `OnEntityLoaded`, no *Prefab IDs don't
match* errors). Loading the plugin while the server runs swaps the folders at once; trees already standing change when they
respawn (or after a restart).

| Setting (section *Spawn populations and full-grown trees*) | Default | |
|---|---|---|
| Enabled | true | Off: the game's own populations; no patches. |
| Full-grown trees (prefab swaps from the map) | true | |
| Resource folder swaps from the map | true | |
| Population density multipliers from the map | true | |

Tested live on staging (1.25.0, 2500 m generated map): without the feature the initial spawn made 3894 saplings / dead / small
trees and 1829 of the full-grown targets; with it 11 and 8578 (trees x1.5: 7961 → 11863 trees). The same save restarted with the
feature on loaded all 3894 as full-grown trees with no prefab id errors. A probe player got the loadout on its first spawn and on
a respawn (rock and torch with the feature off). An old config without a version was upgraded and the teleport door settings of
the old data file moved in.

1.25.0 (plug36): config upgrade with a version, every feature switchable (hooks unsubscribed), start delays and messages in the
config, teleport door / boombox / dig settings moved into the config; player spawn loadout; spawn populations and full-grown
trees.

## Item details and respawn timers (feature `items`, 1.28.0 loot49, 1.28.1 resp49)

Every item in a loot profile, a vending profile, the spawn loadout and dig loot can have **Details…** in Rust Build: workshop
skin, custom name, condition %, note text, liquid (water / salt water and amount), magazine ammo type and rounds, weapon
attachments (each with a skin), items inside (backpacks, armour plates), a cassette recording (.ogg) and a photo picture.
Stored as one JSON object per entry: `<rbItem>{…}</rbItem>` inside `LootableItemData` / `VendingItemData` (readers that don't
know it skip it, so the profiles stay readable by other tools), attribute `x` on loadout and dig items; recordings and pictures
once in the RustBuild data (`<itemmedia id kind="ogg|jpg" name>base64</itemmedia>`).

On the server:
- Loot boxes and vending machines that use a profile get the details on the items put into them, whoever fills them (this
  plugin's loot / vending features, another server extension, the game's refill): Oxide hook `OnItemAddedToContainer`, applied
  on the next tick, once per item; items already in them at start are done too. A stack of items with more than a skin and a
  name (attachments, ammo, text, recording…) is made single items, since taking part of a stack keeps only skin and name. Sold
  items with a skin also show it in the shop (sell order skin).
- Loadout and dig items get the details when the plugin creates them.
- Cassette audio is stored with `FileStorage` on the cassette entity, photos with `PhotoEntity.SetImageData`.

Respawn timers: the Entity Data window ▸ **Respawn** (minutes min–max) on a crate, barrel, loot box or vending machine
(`<entity …><respawn min max/></entity>`). When the entity is gone (destroyed, or a box emptied) the plugin puts it back at its
spot after a random time in that range. Boxes this plugin's loot feature respawns take the times over; loot containers that
refill instead of breaking refill on that time. On maps with the protected data block the time is also written as the entity's
respawn delay for the extension.

With the server extension installed (1.28.1, resp49) the time wins over the extension's own box respawn without changing the
extension: it tracks the map's loot containers and puts a killed one back after the loot profile's respawn rate (or its config
time), keeping the new box as the one it tracks. A box it puts back at a timed spot before the time is up is held: no
networking and colliders off, nothing else touched (Oxide hook `OnEntitySpawned`, before the box is sent to anyone), and shown
when the time is up, so the extension keeps its box and fills / refreshes it as always. When the extension is later than the
time, the plugin puts its own box there, filled from the loot profile like the extension does; the extension's box, when it
comes, waits hidden until the plugin's box is gone and the time is up again. Loot containers of the protected data block are
respawned by the extension with the time Rust Build wrote there; the plugin never spawns its own for them and only holds the
ones the extension brings back earlier (after a first respawn it puts them back within about a minute, with the game's loot).
Untimed boxes, vending machines the extension keeps, IO, profiles and NPCs are not touched. The gone time is taken from
`OnEntityKill` (checked on the next tick: another plugin may cancel the kill) and the box comes back on the second.
Unload / `rustbuild.items reload` / the setting off: held boxes are shown again (the plugin's own box at that spot goes).

| Setting (section *Item details and respawn timers*) | Default | |
|---|---|---|
| Item details | true | Off: the items come plain (the container hook is unsubscribed). |
| Respawn timers on boxes and vending machines | true | Off: the game's / profile's respawn only. |
| Respawn timers win over the server extension's own box respawn | true | Off: as 1.28.0 (a box the extension puts back earlier stays). |

Console: `rustbuild.items [reload]` — profiles with details, items done, respawn timers in place / waiting / respawned, and with
the server extension how many of its boxes were held and shown on time.

## Sign pictures from an image URL (1.27.0, sign47)

A sign picture can be a web link (Entity Data window ▸ **Image URL**). The editor downloads the picture and stores it fitted to
the sign, together with the link (`<texture url="…">`): the plugin uses the stored picture as before. When only the link is
stored (the editor could not download it), the plugin downloads it when the server starts (20 s timeout), turns it by the
texture's `rot`, fits it to the sign's texture size by its `fit` (crop / fit / stretch) and paints it like any other sign
picture. PNG and JPG only on the server (an animated GIF link shows when the editor stored its frames). A link that fails is
logged (`Sign image "…" could not be downloaded: …`) and the sign stays as it is.

## Map size override

Maps outside 1000 – 6000 m need the plugin to be installed **before the server starts**: the size is decided while the
map loads, so loading or reloading the plugin on a running server has no effect until the next restart. The server
console then shows, for example:

```
[RustBuildHelper] map size 7000 m (outside the game's 1000-6000 m)
```

If the plugin was loaded too late, it warns: `The map is 7000 m but the server set the world up as 6000 m … Restart the
server with the plugin installed.` `rustbuild.status` shows the world size in use.

Limits:

- Only maps loaded from a file (`+server.levelurl` or a custom `+server.level` map) are affected. Generated maps
  (`server.worldsize`) keep the game's 1000 – 6000 m.
- The override needs an Oxide or Carbon version with Harmony support (current builds have it). Without it the console
  says "Map size override unavailable" and the game's limit applies.
- Rust does not officially support these sizes. Players receive the size from the server, but test the map with a game
  client before you go live: very big maps load slowly and use a lot of memory on the server and on every client. Sizes below 1000 m give a very small playable area.
- Set "force this size" only when the size stored in the map is wrong; a different size stretches the terrain.

## Plugin builder (only the features you need)

**Tools ▸ Utilities ▸ Server Plugin…** scans the open map and lists every feature with "used on this map (n)" or "not used";
used ones are ticked. Tick the server extension your map uses (its Harmony mod or its Oxide / Carbon extension; the window
names the files) and the features that extension already runs are left out (Harmony mod: NPC spawners, animals, vehicles +
managed deployables, loot, vending, keycards, IO, cargo path, APC paths, hack alarm / CH47 landing; Oxide extension: the same
without animals and the extras). Maps with the other editor's protected data (for example NPC patrols)
are treated the same: Rust Build saves their extension data where the extension reads it. "Include everything" keeps all. The size with everything and with your choice is shown. Map data,
sign images, skins, scale and the map size override are always included.

**Game branch**: *Main (the normal game)*, *Staging (test branch)* or *Older game (before the November 2026 update)*. The
plugin is built so it compiles on that branch's game code (lines marked `//#only main staging` / `//#only legacy` in the
source). Main and Staging are the same today: the game keeps one file per sign slot, so an animated GIF's frames are swapped
in the server's file cache. That way of storing sign images came to the normal game with its November 2026 update; a server
still on an older game needs *Older game*, which stores every frame as its own file.

**Save…** asks only for a folder: pick the server's `oxide/plugins` (or `carbon/plugins`) folder, or the server folder itself
(the plugins folder inside it is used). The file is always written as `RustBuildHelper.cs` (Oxide names the plugin after the
file); when one is already there you are asked before it is replaced. The folder is remembered: **Save to <folder>** writes
there again in one click.

Cargo stops: when the Harmony mod is installed and the map has cargo stop markers, the plugin leaves the stops to it (config
*Cargo ship ▸ Leave the stops to the Harmony mod of the server extension …*, default on), so the ship no longer stops twice.

For plugin developers: features are marked in the source — `//#feature <ids> … //#endfeature` blocks (kept when any id is
chosen, nestable) and `code   //#only <ids>` lines (config fields, hook lines in Init / OnServerInitialized / Unload, status
and chat lines). The generator (`scripts/PluginGen23.cs`) removes unchosen blocks and all markers. New features: wrap your
region, tag your hook / config / command lines, add the id to `PluginGen23.Features` and to the window's scan
(`scripts/PluginBuild23.cs` PbScan). Compile any variant: `dotnet build test/compile -p:HelperFile=<file.cs>`. Both game branches:
`test/compile_branches.ps1 <folder>` compiles every `<folder>/main/*.cs` against the main server and `<folder>/staging/*.cs`
against the staging server (the editor's `DebugPlugin26("plugin", <folder>)` writes those variants). Branch lines sit in
`#if RB_LEGACY` / `#else` / `#endif   //#only source` guards that the generator drops, so the plain source compiles for the
current game (main and staging), or for a game from before November 2026 with `-p:DefineConstants=RB_LEGACY`. Tested live on a staging server (1.18.0): safe zone + turrets off and back on
unload, quarry / pump jack fuel and output, puzzle reset values, animated signs, and the server extension walking NPC patrols.
Tested live on staging (1.20.0, with the Oxide server extension): real building blocks with grade, adobe / container skins,
container colour and wallpaper on every side (also outside faces, kept through stability checks and a restart), unsupported
blocks kept, entity skins, still / animated / rotated signs, a code lock on a box, IO (generator → switch → light toggles,
battery → light), APC path Bradley, and the same on a map with NPC patrols where the plugin runs IO and the APC path.

## Good to know

- **Animated GIFs** play while the plugin is loaded. Each frame change is a small network update, so keep the number of
  animated signs reasonable. Neon signs can also show a GIF as their own animation (the editor's "spread frames" option),
  which the game animates by itself.
- **Scale** works by attaching the entity to an invisible scaled sphere entity — the technique scale plugins use. The game
  can only scale entities evenly, so an entity scaled differently on each axis gets one average size. Entities that are
  already attached to something else are not scaled. Unloading the plugin returns the entities to their normal size.
- **Skins** need a workshop skin that exists for that item. Some entities only show a new skin after players walk away and
  come back (when the entity is sent to them again).
- Images are stored in the server's file storage like player-painted signs. Re-applying replaces them, so they do not
  pile up.
- The map file gets bigger with every image (players download the map too). Prefer small images and short GIFs.
- The plugin only reads the map. It never changes the map file.
- Other map editors can open these maps, but saving the map again in another editor removes the RustBuild data (they
  only write the data they know). Keep editing images and skins in RustBuild; the scale of entities survives either way.
