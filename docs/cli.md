<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Use the editor from your phone, tablet or another PC](remote-control.md) · [How-to contents](README.md) · [Linux, ARM and Android](platforms.md) →

# Command line jobs (scripts and bots)

Rust Build can run jobs without anyone at the keyboard: make a procedural map with every generator setting, render a map picture, wipe or reset a server save, rebuild it for an edited map, or turn a Rust demo (.dem) into an MP4 video. A <b>job file</b> (JSON) says what to do; the program reports its progress line by line, so a Discord bot, a server panel or a script always knows how far it is. Files can be given as a path or embedded in the job as base64, and results can come back as files or as base64.

- [Run a job](#cli-run)
- [Job types](#cli-types)
- [Job file](#cli-format)
- [Progress and results](#cli-progress)
- [Job Editor](#cli-editor)

<a name="cli-run"></a>

## Run a job

Start the program with <code>--</code> followed by the job options. Everything before <code>--</code> is for the engine (for example <code>--headless</code>, no window); everything after it is for Rust Build.

| Control | What it does |
| --- | --- |
| Windows | <code>RustBuildEditor.exe --headless -- --job C:&#92;jobs&#92;island.json</code> |
| Linux | <code>./RustBuild.x86&#95;64 --headless -- --job &#126;/jobs/island.json</code> |
| Job from a script | <code>--job -</code> reads the job from standard input; <code>--job-base64 &lt;text&gt;</code> takes it as base64 text |
| Check a job | <code>--validate job.json</code> checks the file without running it |
| Learn the format | <code>--schema</code> prints the JSON Schema of every job type (<code>--schema procgen</code> for one type), <code>--sample procgen</code> prints a ready job, <code>--help</code> lists everything |
| Rust client folder | <code>--client &lt;folder&gt;</code>; without it the folder set in Preferences (or the Rust folder the program sits in) is used |
| Output folder | <code>--out-dir &lt;folder&gt;</code> for relative and default output names (default: next to the job file) |
| Stop a job | Ctrl-C or Ctrl-Break (a bot can send SIGTERM / CTRL&#95;BREAK&#95;EVENT), or <code>--cancel-file &lt;file&gt;</code>: the job stops as soon as that file exists |

> **Tip:** Give full paths on the command line: relative ones count from the program's folder. Paths inside a job file count from the job file's folder.

> **Tip:** Generating a map with <code>"finish": false</code> runs without loading the editor and is the quickest, but skips the last steps (bridges, road ends, floating rocks, final check). Other jobs load the editor in the background (still without a window with <code>--headless</code>).

> **Tip:** <b>demo-mp4</b> records video and needs a window: started with <code>--headless</code> it opens a small window by itself. On a Linux server without a screen run it under a virtual display: <code>xvfb-run -a ./RustBuild.x86&#95;64 -- --job demo.json</code>.

> **Tip:** When you try it by hand in a Windows Command Prompt, use <code>start /wait RustBuildEditor.exe --headless -- --job job.json</code> so the prompt waits for the job to finish.

<a name="cli-types"></a>

## Job types

One job file can hold several steps; a later step can use the file an earlier step made with <code>{"step": "&lt;id&gt;"}</code>.

| Control | What it does |
| --- | --- |
| procgen | a procedural map (.map) with every setting of <b>New Procedural Map</b>: size, seed, <i>find a seed with land</i>, a saved preset, all generator tabs (biomes, monuments, roads, rails, rivers, Multi Island, edge fade …), step parameters and skipped steps, custom prefabs to place, a heightmap picture, cargo path, advert text and Double Check. The map gets the same last steps as in the window (bridges, road ends, floating rocks, final check); <code>"finish": false</code> leaves them out: quicker, and no editor needed |
| map-render | the top-down map picture (PNG or JPEG) of a .map with every option of <b>Render Map</b> |
| sav-wipe | wipe or reset a server save with every option of <b>File ▸ Server Save ▸ Wipe / Reset…</b>: start from a preset (gun wipe, explosives wipe, loot wipe, soft wipe, full wipe) or a saved settings file, change any option by its name, protect monuments with the map, limit it to zones, or only preview it (<code>"dry&#95;run": true</code> gives the report) |
| sav-regen | rebuild the world of a server save for an edited map — monument parts, trees, ores, loot and world vehicles from a first start of the new map — while every player base, sleeper, team and owned vehicle stays. Your Rust dedicated server makes the first start (the folder from <b>Preferences ▸ Folders</b> or <code>"server"</code>), or give a first-start save made elsewhere; options as in <b>File ▸ Server Save ▸ Regenerate World (Keep Players)…</b> |
| demo-mp4 | a Rust demo played in the Demo Player and saved as MP4: the demo's map (from the Rust maps folder, a .map, generated from the demo's seed, or none), camera (free, follow, first person, barrel, bullet), the player to watch, start and end time, speed, slow motion, overlays, video size, frame rate, H.264 / H.265, Windows encoder or ffmpeg, quality and a cinematic look |

<a name="cli-format"></a>

## Job file

A job is a JSON object with one step, or a name and a list of steps. Only the settings you change need to be in the file; everything else keeps its default.

1. One step:
<code>{
  "type": "procgen",
  "output": "island.map",
  "size": 2000,
  "seed": 0,
  "find&#95;land&#95;seed": true,
  "settings": { "wc.rivers": true, "island.multi": true, "island.max": 3 }
}</code>
2. Several steps:
<code>{
  "name": "weekly map",
  "steps": &#91;
    { "type": "procgen", "id": "map", "output": "weekly.map", "size": 3500 },
    { "type": "map-render", "map": { "step": "map" }, "output": "weekly.png" }
  &#93;
}</code>
3. A demo video:
<code>{
  "type": "demo-mp4",
  "demo": "raid.dem",
  "map": "auto",
  "start": "2:10", "end": "2:40",
  "camera": "follow", "player": "Bob",
  "width": 1920, "height": 1080, "fps": 60,
  "output": "raid.mp4"
}</code>

| Control | What it does |
| --- | --- |
| Files | a path (relative = next to the job file), <code>{"path": …}</code>, <code>{"base64": …, "name": "height.png"}</code>, a <code>data:…;base64,…</code> text, or <code>{"step": "id"}</code> for the output of an earlier step |
| output | a file path, or <code>"base64"</code>: the file comes back base64 in the final line instead of being written |
| overwrite | <code>false</code> refuses to replace an existing output file (default <code>true</code>) |
| Numbers and switches | may also be written as text (<code>"0.3"</code>, <code>"true"</code>); keys starting with <code>&#95;</code> are comments |

<a name="cli-progress"></a>

## Progress and results

Standard output carries only JSON, one object per line; everything else the program says goes to standard error and <i>rustbuild.log</i>.

1. <code>{"event":"start","job":"weekly map","steps":2,"needs":"editor"}
{"event":"step","state":"start","step":1,"type":"procgen"}
{"event":"progress","step":1,"pct":23.5,"step&#95;pct":47.0,"msg":"Placing monuments"}
{"event":"log","level":"info","msg":"generated in 41 s: 18811 prefabs, 21 paths"}
{"event":"step","state":"done","step":1,"output":"C:&#92;&#92;jobs&#92;&#92;weekly.map","seed":901223}
…
{"event":"done","ok":true,"outputs":&#91;{"step":1,"path":"C:&#92;&#92;jobs&#92;&#92;weekly.map","bytes":31544812,"seed":901223}, …&#93;,"seconds":95.2}</code>

| Control | What it does |
| --- | --- |
| pct | the whole job in percent; <b>step&#95;pct</b> is the current step |
| error | <code>{"event":"error","code":3,"msg":"map: file not found: …"}</code> — a bad job lists every problem in <b>errors</b> |
| Exit code | 0 done, 2 bad job file, 3 input problem (missing file, Rust client folder, unreadable map or demo), 4 failed, 5 cancelled |

<a name="cli-editor"></a>

## Job Editor

<b>Tools</b> ▸ <b>Utilities</b> ▸ <b>Job Editor (command-line jobs)…</b>

Builds job files without writing JSON by hand. Every setting of every job type is in the form, with its range and an explanation when you hover it; settings you change turn orange and only those are written to the file.

1. <b>New</b> picks the job type (or <b>Samples</b> loads a ready job). <b>Add step</b> adds more steps; ▲ ▼ change the order.
2. Fill in the form. <b>Find a setting…</b> searches all settings (the generator alone has more than 160). Files can be a <b>File path</b>, <b>Embedded (base64)</b> — the file goes into the job so it works on any computer — or the <b>Output of a step</b>.
3. <b>Validate</b> checks the job, <b>Save</b> writes the .json file, the <b>JSON</b> tab shows the text (you can edit it and press <b>Apply JSON</b>).
4. <b>Copy command line</b> puts the command that runs the saved job on the clipboard; <b>Run now</b> runs it right here with a progress bar and <b>Cancel</b>.

> **Tip:** Run now opens maps in the editor for jobs that need it, so save your work first.

> **Tip:** Results of <b>"output": "base64"</b> are saved next to the job when you use Run now.

---

← [Use the editor from your phone, tablet or another PC](remote-control.md) · [How-to contents](README.md) · [Linux, ARM and Android](platforms.md) →
