<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Tools ▸ Map](tools-map-sub.md) · [How-to contents](README.md) · [Tools ▸ Utilities](tools-util-sub.md) →

# Tools ▸ Generation

Rust's own world generator runs inside Rust Build: no server needed. It reads the prefab data from your Rust client and RustNative.dll from the client folder. One window does both jobs: <b>New Procedural Map</b> makes a whole new map, <b>Rerun Generation Steps</b> runs chosen steps on the map that is open. The two buttons at the top of the window switch between them; the settings tabs and presets are the same for both.

- [New Procedural Map](#gen-procedural)
- [Step by Step](#gen-stepbystep)
- [Multi Island and Don't double up monuments](#gen-multi)
- [Custom Prefabs (procedural)](#gen-custom)
- [Final Check](#gen-final)
- [Double Check Work](#gen-double)
- [Fix moved monument origins](#gen-moved)
- [Rerun Generation Steps](#gen-manager)
- [Dungeon Generator](#gen-dungeon)
- [Cave Generator](#gen-cave)
- [Road Tunnel Generator](#gen-roadtunnel)
- [Rebuild Underground Rail Network](#gen-undergroundrail)
- [Island Link](#gen-islandlink)
- [Underwater Lab Generator](#gen-uwlab)
- [Iceberg Build Rooms](#gen-icerooms)
- [Procedural Terrain (noise)](#gen-noise)

<a name="gen-procedural"></a>

## New Procedural Map

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>New Procedural Map…</b>

Make a complete Rust procedural map (terrain, biomes, monuments, roads, rails, rivers, power lines, caves, decor) from a size and seed, with every generator setting exposed.

<b>Rust Build generators as steps.</b> At the end of the <b>Included Steps</b> list (and of <b>Steps to Run</b> in Rerun Generation Steps) three more steps can be ticked, each with its main settings on the row and a <b>Settings…</b> button that opens that generator's own window (its other settings are used):

- <b>Road tunnels (early)</b>: joins the largest islands with road tunnels (<b>join islands</b>, <b>tunnels per pair</b>). They are built early, right after step 16 (<b>after step</b>): the terrain and rivers are finished but no monument is placed yet, so the tunnels get the best spots. Their pieces, portals, cuttings, cover rocks and approach roads then become areas the rest of the generator keeps out of: monuments, rocks and decor are not placed there and roads, rails and power lines go around them. At the end each portal gets its road to the nearest road. Needs at least two islands (for example a height map with islands, or Multi Island). Portals are never placed at or below sea level.
- <b>Caves</b>: <b>how many</b> caves of what <b>size</b>, built after the generator and the custom prefabs in free spots: away from monuments, road tunnels, other caves and dungeons, roads, rails, rivers, lakes, swamps and the sea, flattest ground first. Every entrance is checked as well, and every part keeps 20 m from tunnels, sewers and other caves; when a spot doesn't work out the next free spot is tried (see <a href="tools-gen-sub.md#gen-cave">Cave Generator</a>).
- <b>Dungeons / sewers</b>: <b>how many</b>, which pieces (Halloween, Christmas or sewers) and the <b>size</b>, placed the same way after the caves; their manholes only go on clear ground (see <a href="tools-gen-sub.md#gen-dungeon">Dungeon Generator</a>).
- <b>Island link</b>: joins the two closest islands with a rail through a covered trench under the strait and / or zip lines (<b>width</b>, <b>depth</b>; see <a href="tools-gen-sub.md#gen-islandlink">Island Link</a>). It runs after the generator, when the rails exist; if the rail can't be placed, the zip lines are still added.
- <b>Build rooms under icebergs</b>: an underwater build room under every iceberg the generator placed (or <b>at most</b> this many, the largest first), with the size and parts set in the <a href="tools-gen-sub.md#gen-icerooms">Iceberg Build Rooms</a> window.
- <b>Bridges</b>: wherever a river crosses a road or a rail line, the crossing becomes a bridge. Other roads and rails beside it are left as they are. The deck is made of the game's own concrete girder sections (from the launch site) laid side by side, a little wider than the road, on piers from the ferry terminal's road bridge and with crash barriers along both edges; <b>Viaduct</b> uses the launch site's long spans with their own pillars instead. The bridge spans the river's whole width plus its banks (measured from the river bed up- and downstream), so the river is not narrowed. The deck is high enough above the water for boats to pass underneath (<b>clearance</b>, 8 m by default); the piers stand on dry ground outside the water (on very wide rivers, outside the middle where boats pass), and the road or rail line climbs to it on embankments (roads at most about 7 %; near a monument or where the road ends close to the river a shorter ramp that eases on and off, never steeper than the road slope limit set for the road generator). A rail line climbs on a short ramp that eases smoothly off the deck and onto the ground again, no steeper than the rail slope limit set for the rail generator; only the rail near the bridge is changed, and it always lies on its embankment. Under the bridge the river channel is cut back to its full width and depth, with its water, river-bed ground and River topology, where the road had filled it in, and the embankments never spill into the river. The road's own embankment under the deck is taken away too, so the ground under the bridge matches the ground beside it, and the road's gravel and Road topology under the deck are replaced by the ground beside it (the river's own ground in the channel). The embankments blend into the ground around them on gentle side slopes, and under each deck end the ground slopes down to the water instead of ending in a wall. Where a curving rail line keeps a short deck close to the water, short approach spans of the same girders follow the rail's own curve until the ground can slope down gently underneath; crash barriers are left out where a curving rail would swing the train over them. Along removed sidings the rebuilt ground blends into the ground on both sides without steps. Monuments are never touched: no ground, texture or topology inside a monument's area (plus a few metres) changes; a ramp that would reach one is made steeper, and if that is still not enough the crossing is left as it was and the result line names the monument. Ramps never bury another rail line either. Rail sidings and side loops that cross a river, or that run close to a rail bridge or its ramps, are removed whole, even when they are made of several pieces, up to where they join the main line (the main line carries on without them), so only the main line gets a bridge; along their old route the rail texture, Rail topology and embankment are cleared away, the ground is rebuilt on gentle slopes that never bury the main line, and the river channel comes back where they crossed it. A road or rail that bends a little over the river is laid straight across the bridge; where a road leaves the bridge line, the old stretch of road beside the deck loses its gravel, Road topology and embankment too. A road that bends far off the line, or whose deck would overlap another bridge, is left as it was and named in the result line. Road bridge decks always reach far enough onto the banks for the ground under each end to slope down to the water at a gentle angle. Road signs and power poles that stood on the bridge, under it or down on the low ground beside it are moved to just outside the deck's edge at the nearer end, where the ground is up at the road (never in the water), and the power lines stay connected; electrical boxes and bus stops under a deck are removed; other prefabs are never lifted with the ramps: small things such as trees and bushes follow the ground, and rocks or cliffs that the ramps or the channel leave hanging in the air (measured by their real shape, so a rock with one corner in the bank still counts) are set down onto the ground or removed, buried ones are removed (also along removed sidings). This clean-up round the bridges runs again after the other generators at the end of New Procedural Map, and <b>Rerun Generation Steps</b> keeps new rocks, cliffs and decor away from the bridges on the map. Running the Bridges step again keeps the bridges already on the map: a crossing that already has a deck is left as it is. Roads are split at the deck ends; a rail line stays one line, laid across the whole deck at deck height, easing smoothly onto the embankment grade beyond each end, so trains keep running without touching the deck ends (<a href="tools-sim.md#sim-train">Train Test</a> ▸ <b>Instant check</b> finds nothing there). <b>roads</b> and <b>rails</b> choose what gets bridged; the result line lists any crossing that could not be bridged and why (for example a river too wide, or a road that bends over the river).
- <b>Ground floating rocks</b> (on by default, the very last step): rocks, cliffs and other generated prefabs left hanging in the air by a step that changed the ground after they were placed are lowered onto it, and road signs, boxes and other props left buried are put back on top. Rocks and cliffs are judged by their real shape (also rocks open underneath) over all ground that changed since they were placed: lowered up to 2 m, else removed. The result line says how many.
- <b>Keep roads and rails clear</b> (on by default): the generator already refuses to put decor, rocks, trees and props on a road or rail surface. As the very last step everything still left standing on one (for example placed by an older step or by Rerun Generation Steps) is dealt with: props such as the water treatment pipe access points, substations and road signs are moved to the side of the road, trees, rocks and other natural decor on it are removed. Monuments are never moved: a road that runs into one (for example fishing village piers or a well at the end of a road, where the road Bradley would get stuck) is shortened to stop before it, and a road with a monument standing on it is split around it. The result line says how many were moved, removed and shortened, and which.

Bridges and Keep roads and rails clear also work on a map you already have open: in <b>Rerun Generation Steps</b> tick them without any other step and press <b>Run the Extras Only</b>. Everything they change is one undo step.

The result line says what each step built, or that it found no free spot (small or crowded maps). Step by Step runs the road tunnels when it reaches the first step after the chosen one, and the caves and dungeons with the extras at the end.

<b>Fast (on by default).</b> While a new map is made, the loading screen shows a picture of the map and the progress of each step (with <b>Cancel</b> in the progress window); the 3-D view is built once at the end, like opening a saved map. This is much quicker and needs much less memory than building every prefab live. In <b>Rerun Generation Steps</b> the same happens when three or more steps are ticked; the map is then opened again with the result, so the undo history starts fresh from there and the map is marked as changed (save it to keep it). Untick <b>Fast</b> (next to <b>Double check</b>) to watch the map change live; <a href="tools-gen-sub.md#gen-stepbystep">Step by Step</a> always shows each step live.

<b>Every monument.</b> On the <b>Monuments</b> tab, <b>Every monument: at least one of each type</b> makes sure every monument the generator knows is on the map at least once, the big ones too (launch site, airfield, military bases, ferry terminal, harbors…), on any map size. A monument that does not fit is first tried with relaxed spacing; if there is still no room, the gentlest spot away from water, rivers, roads and other monuments is chosen, preferring land that is already flat, and flattened: a plateau just the size of the monument at the ground's middle height (low by the shore for harbors, fishing villages, lighthouses and the ferry terminal) that blends into the land with a smooth curved slope no steeper than <b>Every monument: steepest blended edge</b> (18° by default). Rock texture on the new gentle ground becomes the biome's ground; the blend never changes the ground of another monument and never comes near a road tunnel. Roads and rails are made after the monuments, so they go around the new ones. The result line and a message list which monuments needed flattening. Caves, swamps, ice lakes, jungle ruins, roadside and offshore monuments are not forced. It is off by default: flattening reshapes land and can spoil terrain features nearby, such as canyons, rivers and coastlines, so the editor warns you when you tick it, and it never flattens next to a canyon. By default only gentle flattening is done: the ground may move by at most 15 m, the blended edge may be at most 90 m wide and at most a fifth of the island may change. A monument that would need more is left out and listed with the reason; tick <b>Every monument: allow heavy flattening</b> to place it anyway (on a small map the land then changes a lot).

<b>More settings.</b> The <b>Terrain</b> tab can reshape the generated land: <b>Land height scale</b>, <b>Raise / lower the whole terrain</b>, <b>Extra detail noise</b> (height, feature size, octaves, roughness), <b>Smooth the height map</b>, and the <b>Erosion iterations</b>, <b>rain</b> and <b>evaporation</b>. The <b>Decor</b> tab has <b>Rock and decor density</b> and <b>Hill cliff density</b> multipliers. Every default is the game's own value.

<b>Nothing in the train's way.</b> After the ground is shaped along the rails, the space the train needs (the widest car, a little to spare, and more on bends where the long cars swing out) is kept clear: the steps that come later (rocks and cliffs, roads, monuments, and the editor's own generators) cannot raise the ground into it, and the last step of New Procedural Map, Rerun Generation Steps and Set Up the Terrain clears it once more where something changed the ground or moved the rail since (bridges, Island Link). Dips sharper than a 120 m curve and humps sharper than an 80 m curve are eased so the locomotive does not scrape the track bed; bridge ramps are laid on gentle curves too.

<b>Rail bends trains can take.</b> A train with wagons jams on a bend tighter than about 16 m: a wagon looks for its place by following the track back from the car in front, and on a tight U-turn it ends up facing the wrong way. The generator therefore keeps every rail bend at least <b>Rail smallest bend radius</b> wide (Rails tab, 25 m by default, 0 = keep the rails as they come). Where the ring rail ran out onto a point of land and back over the same ground it is cut off across the neck, tight corners are laid on a wider curve before the ground is shaped along the rails, and a rail runs straight across a river so its bridge deck lines up with it (the Bridges step also eases a curving rail into the deck's line and reshapes the ramp under it). Use the <a href="tools-sim.md#sim-train">Train Test</a> to check a finished map.

<b>Small maps and ocean.</b> Rust keeps a wide band of ocean around every procedural map, so on small sizes many seeds give little or no land: at 1000 m about one seed in five is open ocean, and the typical land share is about 5 % (1500 m: about 19 %, 2000 m: 30 %, 3000 m: 46 %). The real game makes exactly the same map for the same size and seed, so this is not a fault. Use <b>Find seed with land</b> to get a seed with land.

1. Open the window (also on the start screen). <b>New Procedural Map</b> is selected at the top; the line under it says what will happen: the new map replaces the open one. The <i>Prefab data: client bundles…</i> line must show your client folder; otherwise click <b>Client Folder…</b>.
2. On the <b>Map</b> tab set the size (1000–6000) and the seed, or click <b>Random seed</b>. For small maps click <b>Find seed with land</b>: it tries random seeds (fast, height map only) until one has at least the <b>minimum land %</b> set on the same tab (default 10 %).
3. Change any tab you like, or load a <b>Preset</b>. Hover any setting for what it does and its default. The <b>Included Steps</b> tab lists the steps a new map runs: untick one to leave it out (for example no rocks).
4. Click <b>Generate New Map</b>. The progress bar shows the step being run.
5. The map is saved to <code>RustBuildData&#92;newmaps&#92;proceduralmap.&lt;size&gt;.&lt;seed&gt;.map</code> and opens. Generating the same size and seed again makes a second file with (2) behind the name. Use Save Map As to keep it elsewhere.
6. If the new map has less than 2 % land, the result line warns you and suggests <b>Find seed with land</b>.

| Control | What it does |
| --- | --- |
| Map | size, seed, random seed, Find seed with land and its minimum land % |
| World | tier zone percentages (Tier 0 = easiest monuments … Tier 2 = hardest) and biome percentages; roads, side roads, trails, rivers, power lines, rails above ground; prefab black- and whitelist |
| Multi Island | see <a href="tools-gen-sub.md#gen-multi">Multi Island</a> |
| Terrain, Roads, Rails, Rivers, Monuments, Power Lines | every generator constant (path costs, widths, spacing, attempts, angles); any value is allowed. On the Rails tab <b>Limit the rail grade</b> (off: rails follow the land as the game lays them; on: hills are cut and valleys filled so no rail climbs steeper than <b>Rail steepest grade</b>); on the Roads tab <b>Road smallest bend radius</b> (the ring road never folds back on itself) |
| Underground | train tunnels under the map: on / off, the tunnel depth step, <b>Tunnel density</b> (0 = the game's layout; more adds loops and more tunnel exits up to the surface rails) and <b>Tunnel entrances on every island, tunnels under the sea</b> with the deepest sea floor and longest crossing allowed (see <a href="tools-gen-sub.md#gen-undergroundrail">Rebuild Underground Rail Network</a>) |
| Underwater Labs | underwater labs on / off, extra labs and where they may go (edge distance, water depth, distance from land), and the lab layout settings |
| Heightmap | <b>Use a PNG heightmap</b>: your own height map image instead of the generated one, with <b>Browse…</b>, the same options as File ▸ Import ▸ Heightmap (PNG / JPG) and a preview; the Height Map step uses it and every later step builds on it |
| Cargo | the generated cargo ship path: fast corner-to-corner route, distance from the shore, minimum water depth |
| Text | map name (start of the file name) and advert text at the Outpost, on its two gates and at Bandit Camp |
| Double Check | see <a href="tools-gen-sub.md#gen-double">Double Check Work</a> |
| Step Parameters | every serialized parameter of every generator step; changed values are orange |
| Fixed Areas | the ground kept clear for custom prefabs with a <a href="tools-gen-sub.md#gen-custom">fixed position</a>: on / off, the clear margin around them, a small map with their outlines and, after a run, what each one kept out |
| Included Steps | which steps a new map runs, plus the extras after it (cargo path, double check), the Rust Build generator steps (road tunnels, caves, dungeons) and the <a href="tools-gen-sub.md#gen-custom">Custom Prefabs</a> step at the end of the list |
| Decor | rock and decor density, hill cliff density |
| Preset / Load / Delete / Save As | named settings sets, shared with Rerun Generation Steps |
| Reset all settings to defaults | the game's own values |

> **Tip:** To watch the map being made and redo single steps, use <a href="tools-gen-sub.md#gen-stepbystep">Step by Step</a> instead of Generate New Map.

> **Tip:** Settings saved before the Cargo, Text, Underground and Underwater Labs tabs existed keep their values: only the tab they are shown on changed.

> **Tip:** The generator uses every core of your processor; a 2000 m map takes well under a minute on a modern PC. The first run builds a cache (a few minutes).

> **Tip:** When a run will take 20 seconds or more, a window shows the estimated time first: <b>Start</b> or Cancel. While it runs, <b>Cancel</b> in the progress window (or <kbd>Esc</kbd>) stops it and the open map stays as it was.

> **Tip:** Defaults reproduce the game's generator; steep custom height maps may need a higher <i>road max slope</i>.

> **Tip:** <b>Map edges.</b> Every generated map fades smoothly into the sea bed near its edges (Terrain tab: <b>Fade the map edge into the sea bed</b>, 200 m by default; 0 turns it off). All four edges end at the same depth, also with your own height map image, so there are no cliffs or ledges at the edge of the map. <b>Map edge fade width in height-map texels</b> replaces the metres when you want it in texels; <b>Map edge sea bed height</b> sets the depth (a deeper generated ocean floor is kept).

<img src="anim/gen_every_orbit.webp" alt="Every monument: a 2000 m map with one of each monument type">

<sub>Every monument: a 2000 m map with one of each monument type</sub>

<img src="../help/img/procgen.webp" alt="New Procedural Map: the Map tab with Find seed with land">

<sub>New Procedural Map: the Map tab with Find seed with land</sub>

<img src="../help/img/procgen_fast.webp" alt="Included Steps: Fast (on) next to Cargo path and Double check">

<sub>Included Steps: <b>Fast</b> (on) next to Cargo path and Double check</sub>

<img src="../help/img/gen_tabs_labs.webp" alt="The Underwater Labs tab">

<sub>The Underwater Labs tab</sub>

<img src="../help/img/procgen_result.webp" alt="A generated 2000 m map">

<sub>A generated 2000 m map</sub>

<img src="../help/img/gen_steps26.webp" alt="The Rust Build generator steps at the end of Included Steps">

<sub>The Rust Build generator steps at the end of Included Steps</sub>

<img src="../help/img/gen_every26.webp" alt="Every monument on three small islands: the ones without room stand on flattened, blended ground">

<sub>Every monument on three small islands: the ones without room stand on flattened, blended ground</sub>

<img src="../help/img/gen_bridge_road.webp" alt="Bridges: a road bridge with ramps up to the deck on both banks">

<sub>Bridges: a road bridge with ramps up to the deck on both banks</sub>

<img src="../help/img/gen_bridge_under.webp" alt="Under the bridge: room for boats, the piers on the banks, the river channel put back">

<sub>Under the bridge: room for boats, the piers on the banks, the river channel put back</sub>

<img src="../help/img/gen_bridge_rail.webp" alt="A rail line crossing a river on a bridge; it stays one line, so trains keep running">

<sub>A rail line crossing a river on a bridge; it stays one line, so trains keep running</sub>

<img src="../help/img/gen_bridge_wide.webp" alt="The bridge spans the whole river and its banks: the river runs on underneath at full width">

<sub>The bridge spans the whole river and its banks: the river runs on underneath at full width</sub>

<a name="gen-stepbystep"></a>

## Step by Step: watch the map being made, redo a step

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>New Procedural Map…</b> ▸ <b>Step by Step…</b>

Run the generator one step at a time. After each step it pauses so you can fly around and look at the result so far; then go on, run that step again with other settings or another seed, or stop.

1. Open the generator window and set it up as usual: <b>New Procedural Map</b> (size, seed and the <b>Included Steps</b>) or <b>Rerun Generation Steps (open map)</b> (tick the steps on <b>Steps to Run</b>).
2. Click <b>Step by Step…</b> next to the big button. For a new map it starts from an empty map of the chosen size (it replaces the open map, like Generate New Map); for Rerun Generation Steps it works on the open map.
3. The generator window closes and the small <b>Step by Step</b> window shows which step just ran, what it changed and which step comes next. The camera is free: fly around, look at the new terrain, monuments, roads or rocks.
4. <b>Continue</b> runs the next step. After the last step the button says <b>Finish</b>: the ticked extras (custom prefabs, cargo path, double check) run and you are done.
5. <b>Regen…</b> opens a window with the settings that change this step (for example the monument tiers and spacing for a monument step, the road settings for a road step) and the step's <b>seed</b>. Change them, or click <b>Random</b> for a new seed, then <b>Run This Step Again</b>: the step's result is taken away and the step runs again with the new values. Repeat until you like it. The <b>Step Parameters</b> tab of that window holds every value of the step itself.
6. <b>Your own height map.</b> For the <b>Height Map</b> step, Regen has a <b>PNG Heightmap</b> tab: tick <b>Use a PNG heightmap instead of the generated height map</b>, pick the image with <b>Browse…</b> and set it up exactly like <b>File ▸ Import ▸ Heightmap (PNG / JPG)</b> (Island or Raw, min and max height, normalize, invert, flip, water level, ocean cuts, offshore depth, sea bed, coastline, edge fade, smoothing) with a preview. <b>Run This Step Again</b> makes the terrain from your image and every following step builds on it. The same settings are on the generator's <b>Heightmap</b> tab, so you can choose the image before you start.
7. <b>Cancel</b> (or the window's ✕) stops running steps and asks: <b>Keep What I Have</b> keeps every step so far, <b>Undo the Last Step</b> takes away the last step that changed the map and keeps the ones before it, <b>Back</b> carries on.
8. When it ends, the whole run is one undo step: Edit ▸ Undo takes it all back. A new map is not saved yet: use File ▸ Save Map.

> **Tip:** Each step shows its seed. A normal generation gives step number <i>i</i> the map seed + <i>i</i>; a seed you pick in Regen is used for that step only (<b>Map seed + i</b> puts it back).

> **Tip:** Settings you change in the Regen window are the same settings as on the generator tabs and are saved with them, so later steps and later maps use them too.

> **Tip:** Many steps change nothing on small maps (no room for a big monument, no rivers on a 1000 m map): the window then says <i>no change to the map</i>.

> **Tip:** While a step runs, the progress window shows it with <b>Cancel</b>; cancelling there asks the same keep / undo question.

> **Tip:** A map made step by step is very close to the one Generate New Map makes with the same size and seed, but not always identical: monuments can end up a few metres apart.

<img src="anim/gen_stepbystep.webp" alt="A 1500 m map made step by step: each step pauses, Continue runs the next (sped up)">

<sub>A 1500 m map made step by step: each step pauses, Continue runs the next (sped up)</sub>

<img src="../help/img/gen_step_pause.webp" alt="Paused after the Main Monuments step: look around, then Continue, Regen or Cancel">

<sub>Paused after the Main Monuments step: look around, then Continue, Regen or Cancel</sub>

<img src="../help/img/gen_step_regen.webp" alt="Regen: the step's seed and the settings that change it">

<sub>Regen: the step's seed and the settings that change it</sub>

<img src="../help/img/gen_step_cancel.webp" alt="Cancel asks whether to keep the steps so far or undo the last one">

<sub>Cancel asks whether to keep the steps so far or undo the last one</sub>

<img src="../help/img/gen_step_regen_png.webp" alt="Regen of the Height Map step: the PNG Heightmap tab with your image and the import options">

<sub>Regen of the Height Map step: the PNG Heightmap tab with your image and the import options</sub>

<img src="../help/img/gen_heightmap_png.webp" alt="The generator's Heightmap tab: Use a PNG heightmap, with a preview of the terrain it makes">

<sub>The generator's Heightmap tab: Use a PNG heightmap, with a preview of the terrain it makes</sub>

<a name="gen-multi"></a>

## Multi Island and Don't double up monuments

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>New Procedural Map…</b> ▸ <b>Multi Island</b>

Treat every island as its own map centre (ring roads, rails, rivers and monuments per island), choose how many of the biggest islands get rails and a ring road, and place each monument only once.

1. Tick <b>Multi Island</b> and set <b>Max islands</b>, <b>Min island land area</b> and the <b>Island sea level</b>.
2. <b>Rails on the N largest islands</b> and <b>Ring road on the N largest islands</b> (1, 2, 3 or 4; 2 by default) keep rails and ring roads off small islands: only that many of the biggest islands (by land area) get a ring rail or ring road. Smaller islands get no rails at all, so monuments there have no rail lines leading nowhere; roads to their monuments are still made where they fit. Train tunnels under the sea are not changed by these settings.
3. Ring settings shape the per-island ring road and rail; <b>Monument tiers per island</b> gives each island its own tiers.
4. <b>Never place these monuments twice</b> lists monuments that appear at most once on the whole map, even though every island gets its own monuments. By default: <code>compound, bandit&#95;town, harbor, ferry&#95;terminal, apartments&#95;complex</code> (Compound, Bandit Town, Harbors, Ferry Terminal, Apartment Complex). A name also covers its numbered versions, so <code>harbor</code> means both harbors. Add or remove names (comma separated); empty lets every island have its own.
5. Tick <b>Don't double up monuments</b> so every monument appears once (existing ones count). Lettered layouts can count as one.
6. Works with a custom height map (Heightmap tab) and with <b>Rerun Generation Steps</b> on existing maps.

> **Tip:** The biggest island that has room gets a listed monument first. Settings saved before this list existed get the default list.

> **Tip:** <b>More fishing villages</b> and <b>More stables</b> (Monuments tab) top up each of the N largest islands to the number you pick (0–4 per island): 2 on the 3 largest islands gives 6 in all. The ones the game placed count; an island with no room keeps fewer and the result line says so. They use these islands even with Multi Island off, so <b>Max islands</b> and <b>Min island land area</b> decide which land counts as an island.

<img src="../help/img/multi_island.webp" alt="A height map with three islands: the islands get their own ring road and rail, every monument appears once (exported with Render Map)">

<sub>A height map with three islands: the islands get their own ring road and rail, every monument appears once (exported with Render Map)</sub>

<a name="gen-custom"></a>

## Custom prefabs in generated maps

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Custom Prefabs (procedural placement)…</b>

Let Rust Build place your own custom prefabs (bases, arenas, landmarks) in free spots of the map: as a step of a new map, of Rerun Generation Steps, or right now on the open map. You choose which ones, how many, and where they may go, and you can see every spot before anything is placed.

1. Open <b>Tools ▸ Generation ▸ Custom Prefabs (procedural placement)…</b>. The window opens on the right so the map stays visible.
2. On the left is your custom prefab library. Type in <b>Search…</b> to find one, then tick every custom prefab you want. Ticked ones appear in the <b>Chosen</b> list on the right; untick one to take it out again (<b>Browse…</b> adds a .prefab file from anywhere).
3. Each chosen custom prefab is one short row: its colour, its name, how many copies, <b>use</b> (untick to keep it in the list but skip it), <b>Fly</b> and <b>✕</b>. Click the <b>name</b> to open all its settings; click it again to close them. <b>Collapse all</b> closes every row.
4. Set <b>How many</b> (Count, or Count on every island with <b>Per island</b>; Spacing between copies; Clearance to other prefabs and roads), <b>Where</b> (lowest and highest ground, steepest slope, in water or not, biomes, topology that must or must not be under it) and <b>Turn and height</b> (random, fixed or 90° steps, and a height offset like the one in the Place Custom Prefab window).
5. <b>Fixed position</b> (at the top of an open row) is for custom prefabs that must always be in the same place, like a city or bridges: one copy goes exactly at <b>X</b> / <b>Z</b> every time, whatever the seed. <b>On terrain</b> stands it on the ground (plus the height offset); untick it to give an absolute <b>Y</b>. Set its <b>Yaw</b>, or click <b>Pick on map</b> and then the terrain (or the small map) to set the spot; <b>Camera spot</b> uses the ground in the middle of the view. Fixed copies are placed first, with the row's terrain options below, and the random copies keep clear of them.
6. The generator keeps the ground of every fixed custom prefab clear: no monument, cliff, rock or decor lands on it, roads, rails and power lines go around it and rivers stop before it, so nothing flattens or paints over its spot. Its size is measured from the custom prefab itself (plus the ground it flattens or brings along); <b>clear ground around them</b> adds a margin. The red outlines on the small map (and on the generator's <b>Fixed Areas</b> tab) show the kept-clear ground; untick <b>Keep fixed custom prefabs clear</b> to let the generator build over them.
7. Under <b>Terrain maps</b> choose what happens to the ground: leave it, flatten it, or stamp the custom prefab's own captured maps. With its own maps, tick which of them to apply (<b>Height</b>, <b>Splat</b>, <b>Biome</b>, <b>Alpha</b>, <b>Topology</b>) and how (height <b>Replace</b> / <b>Raise only</b> / <b>Lower only</b>, topology <b>Replace</b> / <b>Add</b>, edge falloff), exactly like placing it by hand. Maps it did not capture show <i>(none)</i>. <b>Blend edge</b> (under the list, 0–50 m) fades the flattened or copied ground out into the map around it, so the edge becomes a smooth slope instead of a step.
8. <b>Prefabs' own terrain</b> runs the terrain stamps that monuments inside the custom prefab carry themselves: tick <b>Height</b>, <b>Splat</b>, <b>Biome</b>, <b>Alpha</b>, <b>Topology</b> and/or <b>Water</b>.
9. Click <b>Preview spots</b>. Nothing is placed: every spot is drawn on the map as a ring in the custom prefab's colour with a beam and its name, and as a dot on the small <b>Where they go</b> map. The open row's spots are the bright ones, and the small map shows the ground that fits it in green (orange: it fits, but prefabs or roads are in the way).
10. Click a spot number in an open row, <b>Fly</b> on a row (each click goes to the next spot), or a dot on the small map to fly there. Click anywhere else on the small map to fly to that place.
11. Happy? Tick <b>Place them as a generation step</b> so a new map (or Rerun Generation Steps) places them after its steps, or click <b>Place on the open map now</b>. Either way all of them together are one undo step.

| Control | What it does |
| --- | --- |
| Custom Prefabs step | the same switch appears at the end of the step list of New Procedural Map (Included Steps) and Rerun Generation Steps (Steps to Run), with <b>Choose…</b> to open this window; Step by Step runs it at Finish |
| Placement seed | 0 = the map seed; the same seed and settings give the same spots |
| Ignore existing prefabs smaller than | smaller prefabs do not block a spot |
| Attempts per copy | how many places are tried for each copy before it is skipped |
| Clear small decor under them | rocks, clutter, ores and collectables up to the size below are removed where a copy lands instead of blocking it |
| Keep fixed custom prefabs clear | the generator keeps monuments, rocks, roads, rails, power lines and rivers off the fixed custom prefabs (on by default); <b>clear ground around them</b> sets the margin in metres |
| Blend edge | how far (0–50 m) the ground a custom prefab flattens or brings along fades out into the map around it, with a smooth slope; height, textures and biome fade, holes and topology keep a sharp edge. 0 = hard edge. A dashed outer ring shows the distance; remembered with the generator settings |
| Clear spots | removes the rings and dots (placed prefabs stay) |
| Show the spots on the map | turn the rings, beams and names on or off |

> **Tip:** The line at the bottom tells how many copies found a spot and, when some did not, why (height, slope, topology, prefabs or roads in the way…): loosen that setting and preview again.

> **Tip:** Copies keep clear of monuments, other prefabs, roads, rails, rivers, power lines, water and each other. With Multi Island they are dealt out over the islands by size.

> **Tip:** Each placed copy is one group: click it to select the whole copy, double-click for a single piece.

> **Tip:** Rerun Generation Steps with the Custom Prefabs step leaves a fixed custom prefab that is already at its spot as it is instead of adding a second copy.

> **Tip:** Train tunnels may still pass deep under a fixed custom prefab: they never reach the surface.

> **Tip:** After Undo the spots show as preview rings again, and marking a fixed spot (Pick on map, Camera spot or X / Z) always moves its ring, also after Undo / Redo, closing the window or opening another map.

> **Tip:** Your choices are saved with the generator settings and in presets; settings from earlier versions load as they were.

<img src="../help/img/procgen_custom.webp" alt="Custom Prefabs: the chosen list with one row open, the spots on the map and on the small map">

<sub>Custom Prefabs: the chosen list with one row open, the spots on the map and on the small map</sub>

<img src="../help/img/gen_custom_fixed.webp" alt="Fixed position: this custom prefab always goes exactly at X / Z (orange ring), the random copies keep clear of it">

<sub>Fixed position: this custom prefab always goes exactly at X / Z (orange ring), the random copies keep clear of it</sub>

<img src="../help/img/gen_custom_keepout.webp" alt="A fixed custom prefab on a 2500 m map: without keeping it clear a monument, rocks, a road and a power line run through it (left); with it the road and power line go around and the monument goes elsewhere (right)">

<sub>A fixed custom prefab on a 2500 m map: without keeping it clear a monument, rocks, a road and a power line run through it (left); with it the road and power line go around and the monument goes elsewhere (right)</sub>

<img src="../help/img/gen_fixed_areas.webp" alt="The generator's Fixed Areas tab: the kept-clear ground of three fixed custom prefabs">

<sub>The generator's Fixed Areas tab: the kept-clear ground of three fixed custom prefabs</sub>

<img src="../help/img/gen_custom_blend.webp" alt="The same custom prefab ground (5 m higher) with Blend edge 0 (left, a hard step) and 20 m (right, a smooth slope)">

<sub>The same custom prefab ground (5 m higher) with Blend edge 0 (left, a hard step) and 20 m (right, a smooth slope)</sub>

<img src="../help/img/gen_custom_blendring.webp" alt="Blend edge 20 m: the dashed outer ring shows how far the ground fades out">

<sub>Blend edge 20 m: the dashed outer ring shows how far the ground fades out</sub>

<img src="../help/img/procgen_custom_maps.webp" alt="Terrain maps: which captured maps to stamp, and the monuments' own terrain">

<sub>Terrain maps: which captured maps to stamp, and the monuments' own terrain</sub>

<img src="../help/img/procgen_custom_step.webp" alt="The Custom Prefabs step at the end of the generator's step list">

<sub>The Custom Prefabs step at the end of the generator's step list</sub>

<a name="gen-final"></a>

## Final Check

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Final Check (rivers, flying rails / roads)</b>

The check that ends every procedural run, on the open map: use it on a map made with an older version or after your own terrain edits.

1. Open the map and choose <b>Tools ▸ Generation ▸ Final Check (rivers, flying rails / roads)</b>.
2. It fixes river water and banks (no river edge over lower ground, no water standing over the open sea), rail lines beside each other, ground filled back under rails and roads over air (also across a river with no bridge), ground in the train's way, ground piled onto a road, rocks in the air and bridge legs in a road or rail line.
3. The message says what it did and lists anything it could not fix with where it is. It is one step: <b>Edit ▸ Undo</b> takes it all back.

<a name="gen-double"></a>

## Double Check Work

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Double Check Work (flying prefabs, alpha)…</b>

Find and fix floating or buried prefabs and broken terrain holes (alpha) on any map, generated or hand-made.

1. Open the window: a check runs straight away.
2. The list shows each problem: floating / buried prefabs (monuments by their terrain anchors, rocks and other prefabs by their mesh), monuments saved before Rust moved their origin (<i>moved origin</i>, see <a href="tools-gen-sub.md#gen-moved">Fix moved monument origins</a>), <i>raised sea</i> where the water map holds water above the sea (<b>Check + fix all</b> takes it down, see <a href="tools-modes.md#tools-watermap">Water Map</a>), alpha problems (wrong resolution, missing or misplaced monument holes) and <i>spawn</i> when the map has too little beach for new players (see <a href="menu-view.md#view-beachspawn">Beach Spawn Areas</a>; <b>Check + fix all</b> paints spawn beach), <i>open rock</i> where the hollow inside of a rock or cliff shows from the ground (they are open at the back and the bottom, so ground lowered beside a rail line uncovers it, and on a slope the lower side of a rock hangs open), <i>z-fighting</i> where faces of two cubes lie in one plane, or less than 1 cm apart, and flicker as the camera moves, or a prefab stands twice in one spot (move one of them 0.01 m or more), <i>flying river</i> where the water hangs in the air over the ground, <i>dry river</i> where a river has no water map and nobody can swim in it or drink from it, <i>cargo</i> where the cargo ship path passes through or right next to an iceberg, oil rig, rock or land (generate the path again in <a href="tools-paths-sub.md#tpath-tools">Path Tools</a>), <i>road end</i> where a road stops beside the road it meets instead of on it (<b>Check + fix all</b> moves the end onto that road at its height and flattens and paints the joined stretch), and <i>river</i> where a power pole, road sign or box stands in a river or hangs over it (fixed by moving it to dry ground beside the road) or a road or rail runs under river water. Rail lines and roads are checked too: <i>flying path</i> where one is in the air with no bridge under it, <i>under bridge</i> where one runs along below the deck of its own bridge (after <b>Snap to Terrain</b>), <i>steep rail</i>, and <i>bridge step</i> where the ground at the end of a road bridge is lower or higher than the deck. These four are listed, not fixed: move the path or the ground yourself.
3. Click a row to fly there.
4. <b>Check + fix all</b>, or select rows and <b>Fix selected</b>. Fixes are one undo step.
5. <b>Settings…</b> opens the generator's <i>Double Check</i> tab (tolerances, what to check, fix monuments by fitting the terrain, run automatically after Generate).

> **Tip:** A floating or buried monument is fixed by moving the ground only where its terrain anchors are out of place, just far enough to bring them back; the rest of the monument's ground is left as it is. Rocks, cliffs and decor on the ground that moved are set down or removed, and a rail line next to it is kept clear. A big monument with only a few anchors off (where its own shape cuts into or raises the ground, like a launch site) is not listed.

#### Rock check

1. In the Double Check window, the <b>Rocks:</b> row has <b>Select all rocks</b> (selects the procedural cliffs, coastal rocks and rock formations) and <b>Rock check (delete + re-run)…</b>. The same check is <b>Tools ▸ Generation ▸ Double Check Rocks (delete + re-run rocks)…</b>.
2. A window says how many rock and cliff prefabs will be deleted, which generator steps place them again and the estimated time. Click <b>Start</b>.
3. The rocks are deleted and placed again by the generator on the current terrain, as one undo step. Cancel puts the old rocks back.

<img src="../help/img/double_check.webp" alt="Double Check Work results">

<sub>Double Check Work results</sub>

<img src="../help/img/dc_rocks.webp" alt="Double Check Rocks asks first">

<sub>Double Check Rocks asks first</sub>

<a name="gen-moved"></a>

## Fix moved monument origins

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Fix Moved Monument Origins…</b>

Old maps: put the nuclear missile silo, the military tunnel and the large sewer cave back on the ground after Rust moved their origin.

1. Rust moved the origin of these monuments down inside the prefab (silo 46 m, military tunnel 50 m, large sewer cave 30 m). A map saved before that update still has the old position, so the monument floats above the ground, in the game as well. Newly generated maps are fine.
2. When you open such a map, a window lists the monuments and how far each one is too high. Click <b>Fix</b> to move them down by exactly that amount, or <b>Not now</b> to leave the map as it is.
3. Later: <b>Tools ▸ Generation ▸ Fix Moved Monument Origins…</b> checks again and offers the same fix. Double Check lists them too.
4. The fix is one undo step. Save the map to keep it.

> **Tip:** Nothing is moved without asking: the server places map prefabs exactly where the file says, so the map only changes when you click Fix.

> **Tip:** Only the monument itself moves; its terrain is left alone (it already matches).

<a name="gen-manager"></a>

## Rerun Generation Steps

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Rerun Generation Steps (open map)…</b>

Run chosen generator steps on the open map, for example add rivers, roads, monuments or rocks to a hand-made map, or redo the biomes.

1. Open a map, then <b>Tools ▸ Generation ▸ Rerun Generation Steps…</b> (or click <b>Rerun Generation Steps (open map)</b> at the top of the New Procedural Map window). The line under the buttons says that the open map will be changed.
2. The <b>Steps to Run</b> tab opens first. It shows the size of the open map (the steps always run at that size) and the seed from the <b>Map</b> tab; step number <i>i</i> uses seed + <i>i</i>, as in a new map.
3. Tick the steps to run. <b>All steps</b> / <b>No steps</b> tick or untick everything; each group (Terrain, Rivers, Monuments, Roads…) has its own <b>all</b> / <b>none</b>. Hover a step to see what it does and which steps it needs.
4. Optionally tick the extras: <b>Cargo path</b> or <b>Double check</b>, and the <b>Custom Prefabs</b> step at the end of the list (<b>Choose…</b> opens <a href="tools-gen-sub.md#gen-custom">Custom Prefabs</a>). With no steps ticked, the button runs only the extras.
5. Change any other tab (Multi Island, Monuments, Roads…) if you like: they are the same settings as for a new map.
6. Click <b>Run N Checked Steps</b>. Terrain, prefabs and paths come back as one undo step: Edit ▸ Undo takes it all back.

> **Tip:** Steps whose result is already on the map (from Set Up the Terrain, New Procedural Map or an earlier rerun) say so in the list, and the confirmation lists what will happen to them: rivers, roads, rails and power lines already on the map are kept and their steps skipped (a second set would cross the first), and the river topology, terrain and texture steps don't carve or paint the rivers again over the roads and rails built since (unless Topology Map, Height Map or Splat Map runs too); rocks, cliffs and decor are removed and placed again, so the map never gets two sets. Set Up the Terrain follows the same rules.

> **Tip:** <a href="tools-gen-sub.md#gen-stepbystep">Step by Step…</a> runs the ticked steps one at a time and pauses after each, so you can look at the result and run a step again with other settings.

> **Tip:** Steps build on earlier ones and always run in the game's order. Run <b>Splat Map</b> after <b>Biome Map</b> (the ground textures follow the biomes) and <b>Cliff Topology</b> after <b>Topology Map</b>. Road, rail, river and power line steps need their <b>Layout</b> step in the same run, or those paths already on the map.

> **Tip:** Monuments, roads and rails already on the map are taken into account: new monuments keep clear of them and new roads connect to them.

> **Tip:** When a run will take 20 seconds or more, a window shows the estimate first. Cancel in the progress window leaves the map unchanged.

<img src="../help/img/proc_manager.webp" alt="Rerun Generation Steps: the Steps to Run tab">

<sub>Rerun Generation Steps: the Steps to Run tab</sub>

<a name="gen-dungeon"></a>

## Dungeon Generator

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Dungeon Generator…</b>

Build big tunnel mazes from the game's event dungeon pieces (Halloween mine tunnels, Christmas tunnels) or a sewer system from the game's sewer tunnels, anywhere on the map.

<b>As a generator step.</b> New Procedural Map and Rerun Generation Steps can build dungeons or sewers in free spots as a step (<b>Dungeons / sewers</b>, see <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a>), with this window's settings.

The pieces join the way the game joins them in the event dungeons: a grid of 12 m cells, and each cell gets the piece whose open sides match its neighbours, so every tunnel lines up with the next one. The game only makes small 6 × 6 dungeons; here the size and the shape of the maze are up to you. The pieces are saved with the map as normal prefabs, so the game loads them like any other prefab. There is no Easter dungeon in the game files, so there is no Easter set.

<b>Sewer tunnels</b> build on a 6 m grid from the sewer tunnel, bend, T-junction, crossing and end pieces, turned so their ends meet exactly. Tube ends that lead nowhere are closed with concrete cubes.

<b>Ladder entrances</b> (sewer) put the game's high sewer ladder into straight tunnels. Its shaft comes up through a manhole with a patch of ground around it; the terrain is raised or lowered to that patch so the manhole sits flush, and opened only under the manhole's opening. A ring of terrain blend cubes lies just under the patch, from the manhole's concrete collar outwards, so the faded outer edge of the patch never shows the hole in the terrain; on big maps, where the terrain hole cannot be made that small, the ring reaches past the patch. The ground around each manhole is painted with Building topology, as monuments do. With <b>Depth</b> ticked the sewer floor is set so the ladders come out exactly at ground level. The window warns when an entrance would come out under water or when the ground has to be raised or lowered a lot. Rocks, cliffs, trees and decor next to a manhole that the levelled ground leaves floating or buried are removed (small things move with the ground), and Undo brings them back.

<b>Manholes only on clear ground.</b> A manhole levels the ground for about 12 m around it, so it is only put where that whole area, plus a margin, is free: no road, rail line, river or power line (with room for their verges and embankments), no water, beach, swamp or sea shore, no monument (and 20 m from its edge), no other prefab (rocks, cliffs, signs, poles, bridges, tunnel portals, another manhole, a cave entrance…), no tree or bush on the manhole itself, no tunnel, cave or other sewer just below, and no slope steeper than about 18°. When a spot is not clear the entrance moves along its route (a slope more or less) or to another tunnel or edge of the sewer; if no clear spot is left the entrance is left out, and the line under the settings says how many spots were passed over and why. In New Procedural Map a sewer that would get no entrance at all is built in the next free spot instead.

<b>Manholes kept clear.</b> Rocks, cliffs, trees and other decor over a manhole, its ground patch or the head room above it are removed after the sewer is built, and again by New Procedural Map and Rerun Generation Steps after the last step that places rocks, so nothing ever covers a way in.

<b>Depth below ground</b> (sewer) puts the sewer deeper than one ladder reaches. Each level adds one of the game's sloping sewer tunnels (15 m long, climbing 6 m), so the floor lies 6 m deeper: 8.9 m below the manholes at 0 levels, 14.9 m at 1, 20.9 m at 2. With 1 level or more the ladder entrances branch off at the edge of the sewer and climb up the slopes to their ladders, each with the number of slopes that brings its manhole closest to its own ground. Large big rooms are buried completely from 1 level on.

<b>Big rooms</b> are the game's big sewer rooms: Small (15 × 40 m, one floor) or Large (24 × 42 m, 12 m high with an upper walkway). Tunnels join their side openings the way the Sewer Branch does; unused openings are closed and a concrete roof is added on top.

<b>Buildable rooms</b> are made of cubes (floor, walls and ceiling, in the cube you pick) with a doorway into a sewer tunnel. An invisible collider lies on the floor so players can put foundations down and build a base. The sewer keeps one empty cell around each buildable room, with only a straight tunnel leading to the doorway, so the sewer's dark lighting and fog cannot come through the walls.

<b>Always under the ground.</b> Before anything is placed, every piece (tunnels, rooms, the sloping entrance tunnels and the ladders) is checked over its whole footprint: there must be at least 3 m of ground above it (measured on the ground as it will be once the manholes are levelled), and it may not touch another prefab, such as a monument, a road or train tunnel, a cave, an underwater lab, another dungeon, or a rock or cliff that reaches below the ground. Road and train tunnels, caves, other sewers and dungeons, underwater labs and monuments must also stay at least 20 m away in every direction. If the ground is too low anywhere, the whole sewer goes deeper. Pieces under a valley that would need it more than 24 m deeper, and pieces that touch another prefab, are left out, and the rest stays one connected network. An entrance tunnel that would come out of a slope, end under water or run into a prefab is moved to another edge. Only the manholes reach the surface. The plan that is placed is always the one that passed the check; when no part of the sewer fits at a spot (for example inside a monument), nothing is placed and the window says why. The line under the settings says what was changed.

<b>Moved or turned afterwards.</b> Select any piece of a sewer and the Inspector says whether all its pieces are still under the ground. If you move or turn the sewer so that some pieces come out of the ground, it lists how many, how far they stick out and where; <b>Show the highest one</b> takes the camera there.

<b>Trigger volumes</b>: the whole sewer and its rooms are covered with <i>terrain&#95;trigger&#95;noenv</i> and <i>water&#95;trigger&#95;noenv</i> boxes. On a server players inside are not kicked for being inside the terrain, and the tunnels never fill with water, even under the sea. They do not change the lighting.

1. Open <b>Tools ▸ Generation ▸ Dungeon Generator…</b>. The dungeon is centred under the camera; <b>Camera</b> moves it there again, or type the <b>Centre</b> X / Z.
2. Pick the <b>Pieces</b>: Halloween mine tunnels, Christmas tunnels or Sewer tunnels.
3. Set the <b>Size</b> in cells (the window shows the size in metres) and the maze shape: <b>Fill</b>, <b>Branching</b>, <b>Loops</b>, <b>Dead ends kept</b>, and the number of <b>Entrances</b> (event sets) or how sewer <b>Dead ends</b> are closed (end piece or concrete cube).
4. Sewer tunnels only: set the number of <b>Ladder entrances</b>, the <b>Depth below ground</b> in levels, <b>Big rooms</b> and their size, <b>Buildable rooms</b> with their <b>Room size</b> (cells and height) and <b>Room walls</b> cube, and whether to add the server trigger volumes.
5. Set the <b>Height</b>: metres above the ground at the centre (negative = below it), or tick <b>Absolute</b> for a world height.
6. The outline in the world shows the layout as you change settings: corridors orange, entrances green, dead ends red, ladders yellow, sloping entrance tunnels light blue, big rooms blue, buildable rooms green. The line under the settings counts cells, prefabs, junctions, loops and dead ends. Change the <b>Seed</b> or click <b>Random</b> for another layout.
7. Click <b>Build Dungeon</b>. A progress window shows the pieces being placed (Cancel places nothing). The whole dungeon is one undo step, and in a co-op session everyone gets it.

| Control | What it does |
| --- | --- |
| Fill | how much of the area the tunnels cover; 100 % fills every cell |
| Branching | low: long winding corridors; high: many short side branches |
| Loops | chance that corridors next to each other are joined, so there is more than one way round |
| Dead ends kept | the other dead ends join a neighbouring corridor or are cut back to the last junction |
| Group the pieces | a click selects the whole dungeon so you can move or delete it in one go; double-click one piece to edit it alone |
| Seed | the same seed and settings always give the same dungeon |
| Depth | sewer: place the floor so the lowest ladder comes out at ground level (Height is then set for you) |
| Depth below ground | sewer: sloping tunnel levels between the sewer and its ladders; each level puts the sewer 6 m deeper |
| Room size | buildable room floor in 6 m cells and its height from floor to ceiling |

> **Tip:** If the line under the settings says the floor went deeper or cells were left out, move the sewer to flatter ground or away from monuments and cliffs to keep it whole. Large big rooms need about 13 m of ground above the sewer floor: set <b>Depth below ground</b> to 1 level or more.

> **Tip:** Big dungeons have many pieces: 30 × 30 cells is about 750 prefabs. Keep an eye on the prefab count line before you build.

> **Tip:** The event pieces are open at the top like in the game. Build them on flat ground, raise them above the terrain, or put them below the ground and leave the entrances at the surface.

> **Tip:** Settings are remembered for next time.

<img src="../help/img/dungeon_gen.webp" alt="Dungeon Generator: a 30 × 30 Halloween mine tunnel maze">

<sub>Dungeon Generator: a 30 × 30 Halloween mine tunnel maze</sub>

<img src="../help/img/dungeon_sewer.webp" alt="Sewer tunnels: every tube end meets the next one; open ends closed with concrete cubes">

<sub>Sewer tunnels: every tube end meets the next one; open ends closed with concrete cubes</sub>

<img src="../help/img/sewer_ladder_top.webp" alt="A ladder entrance from the surface: the ground is levelled to the manhole">

<sub>A ladder entrance from the surface: the ground is levelled to the manhole</sub>

<img src="../help/img/sewer_manhole_pads.webp" alt="A manhole from the side: no gap in the terrain around its ground patch">

<sub>A manhole from the side: no gap in the terrain around its ground patch</sub>

<img src="../help/img/sewer_ladder_inside.webp" alt="The ladder shaft seen from the sewer tunnel">

<sub>The ladder shaft seen from the sewer tunnel</sub>

<img src="../help/img/sewer_ramp.webp" alt="Depth below ground: a sloping tunnel climbing from the deep sewer towards a ladder entrance">

<sub>Depth below ground: a sloping tunnel climbing from the deep sewer towards a ladder entrance</sub>

<img src="../help/img/sewer_ramp_down.webp" alt="Looking down a sloping tunnel to the sewer 6 m below">

<sub>Looking down a sloping tunnel to the sewer 6 m below</sub>

<img src="../help/img/sewer_deep_top.webp" alt="A deep sewer's ladder entrance on hilly ground: the manhole sits in the levelled ground">

<sub>A deep sewer's ladder entrance on hilly ground: the manhole sits in the levelled ground</sub>

<img src="../help/img/sewer_bigroom.webp" alt="A small big room joined into the tunnels, with its roof">

<sub>A small big room joined into the tunnels, with its roof</sub>

<img src="../help/img/sewer_buildroom.webp" alt="A buildable room made of cubes, with its doorway into the sewer">

<sub>A buildable room made of cubes, with its doorway into the sewer</sub>

<img src="../help/img/sewer_triggers.webp" alt="The terrain and water trigger volumes covering the sewer (terrain hidden)">

<sub>The terrain and water trigger volumes covering the sewer (terrain hidden)</sub>

<a name="gen-cave"></a>

## Cave Generator

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Cave Generator…</b>

Build big underground cave networks from the game's own cave pieces, with building pockets where players can build and sinkhole entrances that open the ground.

<b>As a generator step.</b> New Procedural Map and Rerun Generation Steps can build caves in free spots as a step (<b>Caves</b>, see <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a>), with this window's settings.

The caves are made from the same rock tunnels, junctions, slopes, building pockets and sinkhole entrances as the game's small, medium and large caves, but they can be much bigger and more tangled: loops, several floor heights and as many pockets as you like. Every tunnel end meets the next one exactly, so there are no gaps to fall through, and the caves are saved with the map as normal prefabs.

<b>Building pockets</b> are the open rooms of the game's caves (small, medium and large, with the wooden guide logs on the floor). Players can build in them just like in the game; the tunnels themselves block building, as they do in the game.

<b>Entrances</b> leave the edge of the cave, climb to the surface and end in a sinkhole. The ground around each sinkhole is shaped to its rim and a hole is cut in the terrain, so players can walk in from the surface. By default each sinkhole sits about 10 m below the surrounding ground (<b>Entrance depth offset</b>, -10 m): the ground slopes gently down to the opening and the rocks follow it, so the entrance lies hidden in a hollow instead of standing out on a mound. Set it to 0 to centre the rim on the ground as before. A sinkhole is only put on dry, open ground: never in or next to the sea, a beach, a river, a lake, a swamp or any water, never on or next to a road or a rail line, never near a monument and never on steep slopes. Bridges, signs, poles, tunnel portals and other structures must stay clear of the sinkhole, and no power line may run over it. If the cave's layout leads an entrance to such a spot, the next seed is tried (the result line says which seed was used); if no layout fits, nothing is built and the line says why, so you can move the cave or use fewer entrances. The hole is cut a little inside the sinkhole's rock edge and the ground meets the edge exactly, so no gap shows between the rock and the terrain.

<b>Rocks around the entrances</b>: the game's own cave monuments hide the edge of each sinkhole with rock formations and ledges. The generator puts the same rocks round every entrance, copied from one of the game's caves (a different one for each entrance, picked by the seed), set onto the ground and kept out of the tunnels. They take on the look of the biome they stand in, like any rock.

<b>Nothing left floating.</b> Rocks, cliffs, trees, bushes and other decor that stood where the ground was reshaped are checked afterwards: trees, bushes and small things move up or down with the ground, and rocks or cliffs the new ground leaves hanging in the air or swallows are removed. The result line says how many. Undo puts them back with the terrain.

<b>Room around the cave.</b> Every part of the cave (tunnels, slopes, building pockets, entrance tunnels and sinkholes) stays at least 20 m away, in every direction, from road tunnels, train tunnels, sewers and dungeons, underwater labs, monuments and other caves. An entrance tunnel that would come closer takes another route; if the cave itself would come closer, other layouts are tried and, if none fits, nothing is built and the line says what is in the way, so you can move the cave or make it smaller. It doesn't matter which is built first: the sewer and road tunnel generators keep the same distance from caves already on the map.

<b>Entrances kept clear.</b> No cliff, rock, tree, bush or other decor may cover or block an entrance: anything whose shape reaches into the opening (with room above it to climb out), the sinkhole hollow or the way down to it is removed after the cave is built. The cave's own rocks round the rim stay. New Procedural Map and Rerun Generation Steps check every entrance again after the last step that places rocks.

<b>Check Exposure</b> looks for places where players could see or fall into the cave from above: a cave ceiling that pokes out of the ground, less ground over a tunnel than the <b>Min. ground above</b> you set, or a hole in the terrain over the cave away from the entrances. It runs by itself after every build. Each spot is listed with a <b>Go to</b> button and a numbered marker in the view (red: a hole or the cave out of the ground; orange: too little ground). <b>Raise Terrain</b> lifts the ground over one spot (or <b>Raise Terrain at All</b>) and closes holes there; <b>Rebuild Deeper</b> builds the cave you just made again, lower by what the worst spot needs. Both are one undo step.

1. Open <b>Tools ▸ Generation ▸ Cave Generator…</b>. The cave is centred under the camera; <b>Camera</b> moves it there again, or type the <b>Centre</b> X / Z.
2. Set the <b>Size</b> in 15 m cells (the window shows the size in metres) and the shape: <b>Fill</b>, <b>Branching</b> and <b>Loops</b>.
3. Choose how many <b>Building pockets</b> you want and their size (Small, Medium, Large or Mixed). Each pocket needs a free block of the area; the line under the settings says how many fit.
4. Set <b>Slopes</b> and <b>Height range</b> for tunnels that climb and drop between floor levels, the number of <b>Entrances</b> and their sinkhole style, and the <b>Depth</b> of the cave floor below the ground.
5. Leave <b>Rocks around the entrances</b> ticked to hide the sinkhole edges with rocks like the game's caves.
6. The outline in the world shows the cave as you change settings, drawn through the ground: tunnels orange, slopes yellow, pockets green, entrances and sinkhole rims blue. Change the <b>Seed</b> or click <b>Random</b> for another cave.
7. Click <b>Build Cave</b>. A progress window shows the pieces being placed (Cancel places nothing). The pieces, the rocks, the shaped ground and the terrain holes are one undo step, and in a co-op session everyone gets them.
8. Read the exposure line under the build button. If it lists spots, click <b>Go to</b> to look at one, then <b>Raise Terrain</b> or <b>Rebuild Deeper</b>. <b>Check Exposure</b> runs the test again at any time, also after you sculpt the ground over a cave, and <b>Clear Markers</b> removes the markers.

| Control | What it does |
| --- | --- |
| Fill | how much of the area the tunnels cover |
| Branching | low: long winding tunnels; high: many short side branches |
| Loops | chance that tunnels next to each other are joined; dead ends are always joined up, because no cave piece closes a tunnel |
| Building pockets | number and size of the buildable rooms |
| Slopes / Height range | how many tunnels climb or drop 3 m, and how many 3 m steps the floor may move from the centre |
| Depth | floor depth below the ground at the centre; deeper caves get longer entrance tunnels |
| Entrance depth offset | how far below the surrounding ground each sinkhole sits (-10 m by default; 0 = the rim centred on the ground); the ground slopes down to it over a wider area the lower it is |
| Open the terrain at the entrances | shape the ground to each sinkhole and cut the hole in the terrain |
| Rocks around the entrances | ring each sinkhole with the rocks the game's cave monuments use there, so the edge of the terrain hole can't show gaps |
| Min. ground above | less ground than this over a cave piece is reported by Check Exposure (1 m by default) |
| Group the pieces | a click selects the whole cave so you can move or delete it in one go; double-click one piece to edit it alone |
| Seed | the same seed and settings always give the same cave |

> **Tip:** If the line under the settings says that pieces reach above the ground, add some depth or move the cave away from valleys. After building, Check Exposure shows exactly where.

> **Tip:** The rocks are normal prefabs in the cave's group: select one with a double-click to move or delete it.

> **Tip:** Caves are dark inside: use the flashlight (View ▸ Flashlight, or F in play mode) to look around, and walk through them in play mode.

> **Tip:** Settings are remembered for next time.

<img src="../help/img/cave_gen.webp" alt="Cave Generator: the outline of an 8 × 8 cell cave with three building pockets and two entrances">

<sub>Cave Generator: the outline of an 8 × 8 cell cave with three building pockets and two entrances</sub>

<img src="../help/img/cave_entrance.webp" alt="A sinkhole entrance: the ground follows its rim and the terrain is open">

<sub>A sinkhole entrance: the ground follows its rim and the terrain is open</sub>

<img src="../help/img/cave_rocks.webp" alt="Rocks around an entrance, placed like in the game's caves">

<sub>Rocks around an entrance, placed like in the game's caves</sub>

<img src="../help/img/cave_exposure.webp" alt="Check Exposure: a cave built too shallow, with its spots listed and marked in the view">

<sub>Check Exposure: a cave built too shallow, with its spots listed and marked in the view</sub>

<img src="../help/img/cave_tunnel.webp" alt="Walking through the tunnels in play mode">

<sub>Walking through the tunnels in play mode</sub>

<img src="../help/img/cave_pocket.webp" alt="A large building pocket, with the guide logs where the game expects you to build">

<sub>A large building pocket, with the guide logs where the game expects you to build</sub>

<a name="gen-roadtunnel"></a>

## Road Tunnel Generator

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Road Tunnel Generator…</b>

Build an underground road from the game's road tunnel pieces, with a portal at each end: join the biggest islands under the sea, or join two points you pick.

The tunnel is made from the game's two-lane road tunnel pieces: 36 m straights, 72 m slopes (6 m and 9 m drop), 90° bends and the portal with its headwall and wing walls. The pieces have fixed lengths, so the tunnel is planned in whole pieces and every end meets the next one exactly.

<b>No holes to fall into.</b> The tunnel roofs can only be seen from inside, so a piece close to the surface would be a see-through hole in the ground. The generator uses slope pieces to take the tunnel deep enough that there is always at least the <b>Minimum cover</b> of ground or seabed over every roof, also under the sea. Only next to the portals may the ground be raised a little over the tunnel to cover it.

<b>Portals.</b> Each portal is buried only at the back: its front half stands in the open, with the side walls set in the ground, so players are already inside the portal before any ground could reach them. The ground along the outside of both side walls always reaches the foot of the wall, also on steep slopes, so no wall floats. In front of the headwall the ground is shaped into a road at floor height that ramps to the ground (a cutting or an embankment). A slab of terrain blend cubes (drawn with the ground's own textures on every face) covers the portal's hump from just behind the headwall to its back; on a side where the hill is higher the slab is made thicker so it meets the hill. Rocks and cliffs from the game, stretched and turned to fit, then hide the cubes and blend the portal into the hill: big rocks over the headwall that hang a little over its top, flat rocks over the rest of the slab, big rocks over its ends and back, rocks along the sides of the cutting (leaning with the slope) and small ones at the foot of the wing walls. Every rock rests on the ground or the cubes under it by its own shape, not just its outline, so none floats or hangs in the air. Most of the game's rocks are open underneath, so each one is leaned with the ground and set in until its whole bottom edge is in the ground or on the cubes: there is no gap to see under a rock or into it from the road or the hill (big rocks over the headwall may lean out over its top, but their open bottom stays on the cover behind it), and none reaches into the road opening, over the road or the ramp, onto another road or into another prefab. <b>Rock density</b> sets how many there are and <b>Rock style</b> which rocks are used; the <b>Seed</b> picks a different arrangement. A big cliff rock still lies on each side of the hump. A concrete ramp leads the road smoothly up onto the portal floor. A concrete block lies under each end of the wing walls, its top just under the portal floor and sunk into the ground, so next to a cliff or a steep slope there is no gap under the walls to look through; it never reaches over the road or the ramp. Terrain holes cover the whole road opening, but only where the portal, the cubes or the ramp hide them: where the hill stands above the cover no hole is made, so you never see an open hole from the road, the side or above. An extra terrain trigger covers the whole road opening. Road / Roadside topology is painted at each portal, like the game's roads.

<b>Terrain and water triggers.</b> The whole tunnel, every straight, slope, bend and portal, is covered by <code>terrain&#95;trigger&#95;noenv</code> and <code>water&#95;trigger&#95;noenv</code> volumes, a little bigger than the tunnel itself: about 1 m past the walls, under the floor and past the piece ends, and 0.5 m over the roof. The pieces have triggers of their own, but they leave gaps where players on a server got kicked for being inside the terrain; with the extra volumes they never are, and a tunnel under the sea stays dry. Over a thin cover each volume's top stays 0.5 m under the ground, so nobody walking above the tunnel sinks through the ground. For tunnels made with an older version, or placed by hand, click <b>Add Triggers to Tunnels on the Map</b>: it adds the volumes to every road tunnel piece on the map (pieces that have them already are skipped), as one undo step.

<b>Roads.</b> With <b>Connect to the nearest road</b> a road is added from each portal to the nearest road on the map. It goes around steep ground, water and monuments, crosses rail lines only when there is no better way, and joins the other road at one of its nodes. The ground along it is shaped like any road.

<b>Above the sea.</b> A portal is never placed at or below sea level: its floor stays a few metres above the water and the ground under its ramp and approach road must be dry land, for found tunnels, picked points and the generator step alike.

<b>As a generator step.</b> New Procedural Map and Rerun Generation Steps can run this generator as a step (<b>Road tunnels (early)</b>, see <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a>): the tunnels are built before the monuments and everything else keeps clear of them.

<b>Nothing in the way.</b> A tunnel whose portals would touch a monument, a building, another tunnel or a rail line is not offered, nor one that would come within 20 m of a cave, a sewer or dungeon or an underwater lab already on the map. Trees, bushes and rocks in a portal's cutting or on a new road are removed. Rocks and cliffs already on the map that the new ground around a portal or along a new road would leave floating, hanging or buried are removed too, and trees, bushes and small things move up or down with the ground. When the tunnels are a generator step, the portal rocks are checked again after the roads to the nearest road are made.

1. Open <b>Tools ▸ Generation ▸ Road Tunnel Generator…</b>.
2. <b>Join islands</b>: set <b>Join the largest islands</b> (2 joins the two biggest) and <b>Tunnels per joined island</b>, then click <b>Find Tunnels</b>. The tunnels found are drawn on the map (straights orange, slopes yellow, bends blue, portals green).
3. <b>Join two points</b>: click <b>Pick Entrance and Exit…</b> and click the entrance on the ground. The portal faces down the slope; press R / Shift+R to turn it.
4. Move the mouse along the way the tunnel should go. Green arrows mark every exit that whole pieces can reach at a safe depth, and the tunnel snaps to the nearest one; press R to switch between an exit facing straight on and one facing sideways (after a bend). Click to choose the exit, or Esc to go back.
5. Click <b>Generate</b>. The pieces, the shaped ground, the terrain openings, the topology, the cubes and rocks and the roads are one undo step, and in a co-op session everyone gets them.

| Control | What it does |
| --- | --- |
| Join the largest islands | how many of the biggest islands to join; they are linked along the shortest stretches of water |
| Tunnels per joined island | tunnels between each pair of joined islands, spread apart |
| Minimum cover | ground or seabed needed over every tunnel roof (4 m by default) |
| Max ground raise at portals | how much the ground may be raised over the tunnel next to a portal |
| Fit the ground at the portals | back half of each portal buried, front half in the open, road and concrete ramp in front of it |
| Seed | picks the rocks at the portals; the same seed gives the same rocks |
| Rock density | how many rocks dress each portal (0 to 2, 1 by default; 0 = only the cubes and the two side cliffs) |
| Rock style | Rock formations (grey stone), Grassy cliffs (hill cliffs with grass on top) or Mixed |
| Cubes and rocks over the portals | a slab of cubes over each portal's hump, meeting the hill beside it, covered by rocks and cliffs |
| Connect to the nearest road | a road from each portal to the nearest road on the map (on by default) |
| Group the pieces | a click selects the whole tunnel |
| Add Triggers to Tunnels on the Map | adds terrain and water trigger volumes to every road tunnel piece already on the map that does not have them yet (new tunnels always get them) |

> **Tip:** If no exit is offered, try a longer tunnel or another direction: the tunnel needs room to get deep enough before it passes under low ground or the sea. The message under the tool says what stops the routes there.

> **Tip:** Portals stay above sea level, so the road out of a tunnel never floods.

> **Tip:** Settings are remembered for next time.

<img src="anim/road_tunnel_drive.webp" alt="Driving through a generated road tunnel, portal to portal">

<sub>Driving through a generated road tunnel, portal to portal</sub>

<img src="../help/img/road_tunnel_portal.webp" alt="A road tunnel portal dressed with rocks: an overhang over the headwall, rocks over the cover and along the cutting, a concrete ramp up into the portal">

<sub>A road tunnel portal dressed with rocks: an overhang over the headwall, rocks over the cover and along the cutting, a concrete ramp up into the portal</sub>

<img src="../help/img/road_tunnel_tool.webp" alt="Join two points: the green arrows are the exits whole pieces can reach">

<sub>Join two points: the green arrows are the exits whole pieces can reach</sub>

<a name="gen-undergroundrail"></a>

## Rebuild Underground Rail Network

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Rebuild Underground Rail Network…</b>

Build a new train tunnel network under the map you have open: tunnels, a station under every tunnel entrance and the stairs up to the entrances, like the game's generator, with more loops if you like and joined across islands under the sea. It replaces the tunnels already there.

1. Click a monument with a train tunnel entrance (an entrance bunker or the trainyard) and click <b>Rebuild underground rail network…</b> in the Inspector, or open <b>Tools ▸ Generation ▸ Rebuild Underground Rail Network…</b>.
2. Set the <b>Seed</b> (<b>Random</b> picks one) and the <b>Density</b>: 0 is the game's layout, the shortest tunnels that join every entrance; higher values add loops between tunnels that are close on the map but far apart underground, so trains have more ways round.
3. Leave <b>Use the whole map: join islands under the sea</b> ticked to let tunnels cross under the sea to entrances on other islands where the sea is no deeper than the <b>Deepest sea floor</b> and no wider than the <b>Longest crossing</b>. Islands past deeper or wider sea get their own tunnel network.
4. Tick <b>Add tunnel entrances where there is room (every island)</b> to first place more entrance bunkers, at least 500 m apart, so stations spread over the whole map.
5. Click <b>Rebuild</b>. The old tunnels go, the new network is built, and the line under the settings tells you how many pieces, entrances and loops it made. Everything is one undo step: <kbd>Ctrl</kbd>+<kbd>Z</kbd> brings the old tunnels back.

> **Tip:** All train tunnels on a map share one depth, so a tunnel under deep water pulls every tunnel down and makes the stairs to the entrances long; that is what the sea limits are for. Extra loops never make the tunnels deeper.

> **Tip:** Tunnel exits that climb up to the rails on the surface are not rebuilt (the rails that led down to them stop at the surface); a new procedural map makes them with the rail lines.

> **Tip:** The same settings are in the generator's <b>Underground</b> tab for new maps and Rerun Generation Steps (see <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a>). Defaults keep the game's layout.

> **Tip:** Use <a href="tools-paths-sub.md#tpath-tunnels">Train Tunnels</a> to change single cells afterwards, and the <a href="tools-sim.md#sim-train">Train Test</a> to drive the new tunnels.

<img src="../help/img/underground_rail.webp" alt="Rebuild Underground Rail Network on a two-island map: stations on both islands and the new tunnels (yellow grid) joined under the strait">

<sub>Rebuild Underground Rail Network on a two-island map: stations on both islands and the new tunnels (yellow grid) joined under the strait</sub>

<a name="gen-islandlink"></a>

## Island Link

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Island Link…</b>

Join two islands across the water between them: a rail through a covered trench under the strait, joined to both islands' rail lines, and zip lines between two power line platforms. The cargo ship and boats still pass over it.

Islands on a map are often kept apart so the cargo ship can sail between them, but then trains can't get from one island to the other. Island Link builds the crossing the way a hand-made "mega tunnel" does it: a straight trench in the seabed with walls and a roof, kept dry inside, with the rail running through it.

<b>Under the strait.</b> The rail floor lies at the <b>Tunnel depth</b> under the ship lane and climbs on ramps (no steeper than the <b>Ramp slope</b>) to the first land on each side. It is one straight join between two beaches: each ramp comes out on a beach or low coast facing the other island (no more than 200 m inland and 15 m above the sea), never high up in the hills, so a crossing on a steep coast is skipped for a beach further along. The roof always leaves at least 8 m of water over it, or as much water as there was before where the sea was shallower, so the cargo ship, boats and subs pass over it. Inside the walls the ground is the tunnel floor; terrain blend cubes form the walls and the roof (on land the roof is flush with the ground, so roads and rails can cross over it), and water triggers keep the trench dry below the sea. Where the rail comes up near the shore the trench is an open cut with retaining walls.

<b>Room for the big train.</b> The tunnel fits the above-ground locomotive with any of the game's wagons, not just the workcart: the default 16 m wide, 10 m high inside is about twice the width and more than the height of the game's own train tunnels, and the floor is level from wall to wall. Every change of slope (at the foot of the ramps, at the portals and along the land routes) is a long, smooth curve, so the long cars never scrape the floor or a crest, and the roof follows the floor without dipping. Check it with <a href="tools-sim.md#sim-train">Train Test</a> ▸ <b>Instant check</b>.

<b>Joined to the rails.</b> On each island the new rail runs over the land from the portal to the nearest suitable rail line near the shore, in smooth curves on one even slope (it never climbs over a hill and drops down again), with the ground shaped under it. A rail line a little further along the coast is reached the same way as long as the low coastal land allows it; otherwise the window says why the islands can't be linked. Both ends sit exactly on a node of the existing rail and run along it, so the game turns them into junctions and trains can switch onto the link.

<b>Zip lines.</b> A power line platform goes on each shore beside the crossing, turned so that each platform's zip line reaches the other one (the game picks the cables by itself when the server starts; <a href="menu-view.md#view-zip">View ▸ Overlays ▸ Zip Lines (check pylons)</a> shows them). A zip line reaches about 330 m, so a wider strait gets only the rail.

<b>Nothing in the way.</b> A crossing that would cut through a monument, a building or a river, or leave a road or rail at the edge of the open cut, is not offered. Trees, bushes and rocks on the way are removed.

<b>Finding the islands.</b> Land is everything above the sea, read on a fine grid so even narrow straits keep islands apart. Islands joined only by a beach, a sand bar or a neck of land narrower than <b>Split at necks</b> (150 m by default) count as two islands. The window lists every island with its size, whether it has a rail, whether it touches the map edge and which islands it is joined to by land, and numbers float over the islands while the window is open. Click <b>Pick first</b> or <b>Pick second</b> and then an island in the view to choose it.

<b>As a generator step.</b> New Procedural Map and Rerun Generation Steps can run it as a step (<b>Island link</b>, see <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a>): after the generator, so the rails exist, it joins the two closest islands. If the rail can't be placed there, it still adds the zip lines.

1. Open <b>Tools ▸ Generation ▸ Island Link…</b>.
2. Choose the two islands from the lists or with <b>Pick first</b> / <b>Pick second</b> and a click on the island, or leave both on <b>Auto</b> to join the two closest islands (with a rail on both when you build a rail).
3. Choose what to build under <b>Link</b>: <b>Rail tunnel</b>, <b>Zip lines</b> or both, and set the <b>Tunnel width</b>, <b>Tunnel depth</b> and <b>Ramp slope</b>.
4. Click <b>Find</b> to see the best crossing on the map: covered trench green, open cut yellow, the new rail over land blue and the zip line platforms pink. The line under the buttons tells you its length and how much water stays over the roof, or why no crossing works. With <b>Rail tunnel + zip lines</b>, if the rail can't be built (for example an island has no rail), the zip lines alone are offered and the line says why the rail was left out.
5. Click <b>Build</b>. The ground, the rail, the cubes, triggers and platforms are one undo step, and in a co-op session everyone gets them.

| Control | What it does |
| --- | --- |
| First / Second island | the islands to join; Auto picks the closest pair |
| Pick first / Pick second | then click an island in the view to choose it (Esc cancels) |
| Split at necks | land joined only by a beach, a sand bar or a neck narrower than this counts as two islands; 0 = only water separates islands |
| Link | rail tunnel, zip lines, or both |
| Tunnel width | inside width of the trench between its walls (16 m by default) |
| Tunnel depth | rail floor below the sea level under the ship lane (30 m by default) |
| Ramp slope | steepest climb of the rail on the ramps and the land routes (25 % by default) |
| Group the prefabs | a click selects the whole link |

> **Tip:** A deeper tunnel needs longer ramps; if the ramps can't reach land, try a smaller depth or a steeper slope.

> **Tip:** If no crossing is found, the message names what stopped it most often: a monument or river in the way, a road at the open cut, or no rail close enough to the shore.

> **Tip:** Walk or drive through it in play mode to look inside; it is dark, so use the flashlight.

> **Tip:** Settings are remembered for next time.

<img src="../help/img/island_link_train.webp" alt="The locomotive in the tunnel under the strait">

<sub>The locomotive in the tunnel under the strait</sub>

<img src="../help/img/island_link_find.webp" alt="Find: the crossing between two islands, covered trench green, land rails blue, zip line platforms pink">

<sub>Find: the crossing between two islands, covered trench green, land rails blue, zip line platforms pink</sub>

<img src="../help/img/island_link_pick.webp" alt="Two islands joined by a sand strip are still two islands: the list shows every island, numbers mark them on the map, Pick first / Pick second choose them with a click">

<sub>Two islands joined by a sand strip are still two islands: the list shows every island, numbers mark them on the map, Pick first / Pick second choose them with a click</sub>

<img src="../help/img/island_link_tunnel.webp" alt="Inside the tunnel under the strait">

<sub>Inside the tunnel under the strait</sub>

<img src="../help/img/island_link_zip.webp" alt="Zip lines between the two power line platforms">

<sub>Zip lines between the two power line platforms</sub>

<a name="gen-uwlab"></a>

## Underwater Lab Generator

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Underwater Lab Generator…</b>

Build underwater labs where you want them, with your own settings for every part: size, floors, which modules and how many, branching, entrances, legs, hatches, crates and NPCs.

The labs are put together exactly the way the game builds the underwater labs of a procedural map: a main moonpool sits on the sea floor and rooms, corridors and tubes grow from it, joined socket to socket. Every open end is closed with the game's end caps, legs reach down to the sea floor and hatch doorways go where a room meets a corridor. Modules are only placed where the sea floor stays below them, like in the game, so the lab never cuts into the ground.

Instead of the game's fixed rules you choose the shape: how many modules, how far the branches reach, how many floors, which room and corridor types are used and how often, how many extra moonpool and ladder entrances there are, and whether the lab has legs and hatches. The pieces are saved with the map as normal prefabs.

The modules bring the game's crates and underwater dwellers with them. Untick <b>Loot crates</b> or <b>Dwellers (NPCs)</b> to have the <a href="tools-entities-sub.md#te-plugin">RustBuildHelper server plugin</a> switch them off for that lab on your server.

1. Open <b>Tools ▸ Generation ▸ Underwater Lab Generator…</b>. The lab is placed under the camera; click <b>Pick</b> and then the sea floor to put it somewhere else, or type the <b>Centre</b> X / Z.
2. Choose the <b>Main moonpool</b> (one of the game's four, or Random) and its turn.
3. Set the size: <b>Max modules</b>, <b>Min modules</b>, <b>Reach</b> (how far branches grow), <b>Floors</b> and <b>Branching</b>.
4. Under <b>Module types</b>, tick the rooms and corridors you want, how often each is picked (weight) and how many of each a lab may have.
5. Set the <b>Entrances</b> (the game rule, or your own number of moonpool and ladder entrances), <b>Legs</b>, <b>Hatches</b>, and the water depth to check.
6. The preview shows the lab as you change settings, drawn through the water and the sea floor: rooms blue, corridors orange, moonpools green, end caps grey, hatches yellow and pieces with a problem red. Warnings are listed under the settings.
7. Click <b>Generate</b>. The whole lab is one undo step, and in a co-op session everyone gets it. <b>Regenerate (new seed)</b> picks a new seed and replaces the lab you just made.

| Control | What it does |
| --- | --- |
| Place | one lab at the centre point, or several labs at random deep-water spots away from land, other labs and oil rigs |
| Max / Min modules | the most rooms and corridors a lab may have, and the fewest it should have (0 = no limit) |
| Reach | how far branches grow from the main moonpool (the game uses 3) |
| Floors | how many floors ladder modules may stack (the game uses 2) |
| Branching | 100 % like the game; lower gives longer, thinner labs with fewer side branches |
| Module types | on / off, weight and the most per lab for every room, corridor and tube type |
| Extra entrances | the game rule (one or two moonpools at the far ends of a big lab) or your own number of moonpool and ladder entrances |
| Legs / Hatches | pillar legs down to the sea floor, and hatch doorways between rooms and corridors |
| Min / Max water depth | warn when the water at the lab is too shallow or too deep; automatic placement only uses spots in this range |
| Allow modules into the sea floor | off: modules stay clear of the ground like in the game; on: they may cut into it (warned) |
| Loot crates / Dwellers | untick to switch the lab's crates or NPCs off on your server |
| Group the pieces | a click selects the whole lab so you can move or delete it in one go |
| Seed | the same seed and settings always give the same lab |

> **Tip:** Warnings tell you when the water is too shallow, when pieces cut into the sea floor or reach above the water, and when the lab overlaps other prefabs.

> **Tip:** A lab needs room: the game puts them at least 20 m deep and far from land.

> **Tip:** Settings are remembered for next time.

<img src="../help/img/uwlab_gen.webp" alt="Underwater Lab Generator: the preview of a lab with two floors and extra moonpool entrances">

<sub>Underwater Lab Generator: the preview of a lab with two floors and extra moonpool entrances</sub>

<img src="../help/img/uwlab_under.webp" alt="A generated lab seen under water">

<sub>A generated lab seen under water</sub>

<a name="gen-icerooms"></a>

## Iceberg Build Rooms

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Iceberg Build Rooms…</b>

Turn the flat underside of icebergs into underwater rooms where players can build: ice walls and ceiling, a dry inside and a floor that takes foundations.

Every iceberg has a flat underside under the water. This tool fits a room under it: walls and a ceiling of tiled ice, an ice floor, and the two invisible parts the game needs before players can build there: a water volume that keeps the inside dry (no water, players breathe and stand), and a ground collider on the floor so foundations can be placed. A hole in the floor near one wall lets players swim up into the room.

It works on the icebergs already on the map (the generator's arctic icebergs and the game's <i>iceberg&#95;a</i> … <i>iceberg&#95;f</i> placed from the Prefab Library) or only on the selected ones. Each room is as big as you ask but never larger than its iceberg's flat underside: under a small iceberg the room is made smaller to fit, and when the sea floor is close the room gets lower. Tilted icebergs, icebergs resting on the sea floor and icebergs that already have a room are skipped, with the reason in the list.

The rooms are normal prefabs saved with the map, built as one undo step; in a co-op session everyone gets them.

1. Open <b>Tools ▸ Generation ▸ Iceberg Build Rooms…</b>.
2. Set the <b>Room size</b> (inside width × length), <b>Room height</b> and <b>Wall thickness</b>.
3. Choose the parts: <b>Ice ceiling under the iceberg</b>, <b>Ice floor</b> and the <b>Entrance hole in the floor</b> with its size.
4. The list shows every iceberg found with the room it gets and the largest room that would fit, or why it is skipped; <b>Fly</b> takes the camera there. Green boxes show the rooms through the water, red crosses the icebergs that get none.
5. Click <b>Build Rooms</b>. All rooms are one undo step.

| Control | What it does |
| --- | --- |
| Room size | inside width × length; made smaller to fit the iceberg's flat underside |
| Room height | inside height; lowered when the sea floor is close |
| Wall thickness | of the ice walls, floor and ceiling |
| Ice ceiling under the iceberg | an ice slab that closes the room at the top; off: the iceberg is the ceiling |
| Ice floor | an ice floor slab (the ground collider players build on is always there) |
| Entrance hole in the floor | a square hole to swim up through; off: a closed room |
| Group each room | a click selects the whole room |
| Only the selected icebergs | off: every iceberg on the map |
| Find Icebergs | look again after placing or deleting icebergs |

> **Tip:** Also a step of <a href="tools-gen-sub.md#gen-procedural">New Procedural Map</a> and Rerun Generation Steps: <b>Build rooms under icebergs</b>, with these settings.

> **Tip:** Icebergs only appear in arctic water, so the generator places them on maps with snowy coasts.

> **Tip:** Settings are remembered for next time.

<img src="../help/img/ice_rooms_gen.webp" alt="Iceberg Build Rooms: the rooms planned under the icebergs of a map">

<sub>Iceberg Build Rooms: the rooms planned under the icebergs of a map</sub>

<img src="../help/img/ice_room_under.webp" alt="A room under an iceberg, seen from under the water">

<sub>A room under an iceberg, seen from under the water</sub>

<a name="gen-noise"></a>

## Procedural Terrain (noise)

<b>Tools</b> ▸ <b>Generation</b> ▸ <b>Procedural Terrain (noise)…</b>

Replace the height map with layered noise (shape, base, lakes, dunes, plains, hills, mountains), fading to ocean at the edges.

1. Pick a <b>Preset</b> (Default, Archipelago, Mountains, Plains) and click <b>Apply</b>, or edit the octaves / frequency / amplitude / offset per layer.
2. Set the <b>Seed</b> or click <b>Randomize</b>.
3. Click <b>Generate</b> (undoable). Save your own presets by name.

---

← [Tools ▸ Map](tools-map-sub.md) · [How-to contents](README.md) · [Tools ▸ Utilities](tools-util-sub.md) →
