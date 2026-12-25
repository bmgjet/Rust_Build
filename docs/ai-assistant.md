<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Preferences](preferences.md) · [How-to contents](README.md) · [Use the editor from your phone, tablet or another PC](remote-control.md) →

# Build maps with an AI assistant

Rust Build can be driven by an AI assistant (any client that speaks the <b>Model Context Protocol</b>, MCP). You describe the map you want; the assistant shapes the terrain, paints it, places monuments, lays roads, rivers and rails, checks the result, looks at pictures of it and saves it — using the same tools you use, with every step in <b>Edit ▸ Undo</b>. It is off until you switch it on.

- [What it is](#ai-what)
- [Switch it on](#ai-enable)
- [Connect an assistant](#ai-other)
- [Assistant on another computer](#ai-remote)
- [Safety](#ai-safety)
- [Example requests](#ai-prompts)
- [Troubleshooting](#ai-troubleshooting)

<a name="ai-what"></a>

## What it is

Rust Build opens a small local connection that an AI assistant on your computer can use. The assistant gets a list of map commands and a built-in guide to building Rust maps (sizes, coordinates, heights and sea level, what splat, biome and topology do, monument and road rules), so it can learn the editor by itself before it starts.

| Control | What it does |
| --- | --- |
| Terrain | new maps of any size from 1000 to 6000 m, height grids for islands and mountains, raise / lower / flatten / smooth / noise in circles and rectangles, heightmap pictures |
| Layers | ground textures, biomes, topology and holes, by area or by rules such as <i>only above 120 m</i> or <i>only on slopes under 20°</i>; auto-texture; ocean and beach topology so players can spawn |
| Monuments and prefabs | search the whole prefab library, place monuments with their terrain, place, move, rotate, scale and delete prefabs in batches, custom prefabs |
| Paths | roads, trails, rivers (carved downhill like the generator does), rails with exact snapping, power lines |
| Procedural maps | Rust's own generator with every setting, including multiple islands and custom prefabs; single generator steps on the open map (monuments, rails, train tunnels, roads, cliffs, rocks), bridges over rivers |
| Entities | NPC spawners, vehicles, loot and vending profiles, IO wiring |
| Checks and pictures | Double Check, CH47 landing, cargo ship route, APC route, save and reload check; the top-down map image and 3D screenshots so the assistant can see what it built |
| Files | open and save maps, undo and redo, the editor log |

<img src="../help/img/ai_map.webp" alt="A 2000 m island built only through assistant commands: terrain, beaches, biomes, monuments, a road, a river and rails">

<sub>A 2000 m island built only through assistant commands: terrain, beaches, biomes, monuments, a road, a river and rails</sub>

<img src="../help/img/ai_screenshot.webp" alt="A screenshot the assistant took to check the gas station it placed">

<sub>A screenshot the assistant took to check the gas station it placed</sub>

<a name="ai-enable"></a>

## Switch it on

<b>Tools</b> ▸ <b>Utilities</b> ▸ <b>AI Assistant Settings…</b>

One setting page holds everything: on/off, port, token, safety options and ready-to-copy setups for the common assistants.

1. Open <b>Edit ▸ Preferences…</b> and pick <b>AI Assistant</b> on the left (or <b>Tools ▸ Utilities ▸ AI Assistant Settings…</b>).
2. Tick <b>Allow AI assistants to connect</b>. The status line turns green: <i>Listening on http://127.0.0.1:28160/mcp</i>.
3. Under <b>Connect an assistant</b> pick your client and press <b>Copy</b>: the setup text already contains the address and your token.
4. Keep Rust Build open while the assistant works: it edits the map that is open in the editor.

> **Tip:** Change the <b>Port</b> only if another program uses 28160.

> **Tip:** <b>New token</b> makes a new password; set the assistant up again with the new text afterwards.

<a name="ai-other"></a>

## Connect an assistant

Any MCP client works: Rust Build speaks the Streamable HTTP transport with a bearer token.

| Control | What it does |
| --- | --- |
| Address | <code>http://127.0.0.1:28160/mcp</code> (your port if you changed it) |
| Header | <code>Authorization: Bearer &lt;token&gt;</code> |
| Clients with a JSON config (HTTP) | <code>{"mcpServers": {"rust-build": {"type": "http", "url": "http://127.0.0.1:28160/mcp", "headers": {"Authorization": "Bearer &lt;token&gt;"}}}}</code> — pick <b>HTTP client (JSON config)</b> to copy it |
| Clients that only start local programs (stdio) | use <code>npx -y mcp-remote http://127.0.0.1:28160/mcp --header "Authorization:Bearer &lt;token&gt;"</code> as the server command — pick <b>stdio client (command line)</b> |

<a name="ai-remote"></a>

## Assistant on another computer

Running a local AI model and Rust Build on the same PC can be too much for one machine. Rust Build can let the assistant run on a second computer on your home network.

1. On the PC with Rust Build open <b>Edit ▸ Preferences… ▸ AI Assistant</b> and tick <b>Allow other computers to connect</b>. The status line shows the network address, for example <i>http://192.168.1.20:28160/mcp</i>.
2. Optional: fill in <b>Allowed addresses</b> with the address of the other computer (<code>192.168.1.30</code>) or your whole network (<code>192.168.1.0/24</code>). Separate several with commas. Empty means any computer that has the token.
3. Press <b>Copy</b> under <b>Connect an assistant</b>: the setup text already uses the network address. Use it on the other computer.
4. If Windows asks whether Rust Build may use the network, allow it on <b>private</b> networks.

> **Tip:** The connection is plain HTTP: the token is not encrypted on the way. Only use it on a network you trust, or through a VPN or an SSH tunnel. Never forward the port on your router to the internet.

> **Tip:** Setups that use <code>mcp-remote</code> get <code>--allow-http</code> added, because that helper refuses plain HTTP to another computer otherwise.

> **Tip:** After 10 wrong tokens in a few minutes a computer is blocked for 10 minutes. This computer itself is never blocked.

<a name="ai-safety"></a>

## Safety

The connection is made to be safe to leave on while you work.

| Control | What it does |
| --- | --- |
| Off by default | nothing listens until you tick <b>Allow AI assistants to connect</b> |
| This computer only | Rust Build listens on 127.0.0.1 unless you tick <b>Allow other computers to connect</b>, so other computers on your network or the internet can't reach it; web pages can't use it either |
| Token | every request must carry your token; anything without it is refused. Treat it like a password and make a new one if you shared it by mistake |
| Read-only | <b>Read-only (look, don't change)</b> lets the assistant read the map, take pictures and run checks, but refuses every change |
| Ask before big changes | creating, opening or generating a map (which closes the open one) and deleting more than 100 prefabs wait until you click <b>Allow</b> in the editor; <b>Deny</b> or no answer within 2 minutes cancels it |
| Always allow | <b>Always allow (never ask)</b> runs every command without asking, including new, open and generate map and deleting many prefabs. Only switch it on when you trust what the assistant is doing and your work is saved: unsaved changes can be lost when it replaces the map. It is off by default; the activity log and undo keep working |
| Undo | every assistant command is one step in <b>Edit ▸ Undo</b> (named <i>AI: …</i>); you can also undo while the assistant works |
| Activity log | <b>Tools ▸ Utilities ▸ AI Assistant Activity Log</b> lists every request with its arguments, result and time; click a line for the details |
| Co-op | an editor that joined a session as a viewer can't edit through an assistant either; only the host can replace the shared map |

<img src="../help/img/ai_activity.webp" alt="Tools ▸ Utilities ▸ AI Assistant Activity Log">

<sub>Tools ▸ Utilities ▸ AI Assistant Activity Log</sub>

<a name="ai-prompts"></a>

## Example requests

Tell the assistant what you want in plain words; it plans the steps, looks at the map as it goes and fixes what the checks report.

1. <i>Make a 2000 m test map: one island, beaches all round, a snowy mountain in the north, a harbor, a lighthouse, a gas station and a supermarket connected by a road. Save it to C:&#92;Maps&#92;test.map.</i>
2. <i>Generate a 3500 m procedural map with three islands, then add a rail line between the train stations and show me the map image.</i>
3. <i>Check the open map and fix the problems you find, then save it as a new file.</i>
4. <i>Paint Arid biome on the southern third of the map and Forest topology on the flat green areas.</i>
5. <i>Move every oil barrel within 200 m of the Outpost 5 m further from the road.</i>

> **Tip:** The assistant also offers ready-made tasks (prompts): <i>build&#95;full&#95;map</i>, <i>review&#95;map</i> and <i>procedural&#95;then&#95;customise</i>.

> **Tip:** Long jobs (procedural generation, opening big maps, checks) take a while; the assistant waits for them by itself.

<a name="ai-troubleshooting"></a>

## Troubleshooting

| Control | What it does |
| --- | --- |
| The assistant says it can't connect | is Rust Build running with <b>Allow AI assistants to connect</b> ticked and a green status line? Is the port in the setup the same as in Preferences? |
| <i>Could not listen on port 28160</i> | another program uses the port: pick another one in Preferences ▸ AI Assistant and copy the setup again |
| 401 / wrong or missing token | the token changed (New token) or was not pasted completely: copy the setup again |
| The assistant shows no tools | install Node.js, check the JSON (commas and brackets), restart the assistant; its log names the problem |
| Every change is refused | <b>Read-only</b> is ticked, or this editor is a co-op viewer |
| <i>Busy</i> | a previous command (for example procedural generation) is still running; the assistant waits and tries again |
| The assistant waits for a long time | it may be waiting for you to click <b>Allow</b> in the editor |
| Something went wrong | <b>Edit ▸ Undo</b> reverts assistant commands one by one; the activity log shows what was done |

---

← [Preferences](preferences.md) · [How-to contents](README.md) · [Use the editor from your phone, tablet or another PC](remote-control.md) →
