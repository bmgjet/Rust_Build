# The prompt for the New Zealand map

The map on [Build maps with an AI assistant](../ai-assistant.md#ai-example) as one prompt: New Zealand, Australia and the Chatham Islands on 8000 m, with 62 towns
and places. Copy it, change what you like, or use it as a pattern for a map of your own country.

## Set up

1. Get the editor and build it (or download it from [Releases](https://github.com/bmgjet/Rust_Build/releases); keep the clone, the assistant learns from it):

   ```bat
   git clone https://github.com/bmgjet/Rust_Build.git
   cd Rust_Build
   build.bat
   ```

2. Open the cloned folder as a project in your AI coding assistant. It finds this guide, the tool list and the source of every command there.
3. Start Rust Build, choose your Rust client folder, then tick **Allow AI assistants to connect** in **Edit > Preferences > AI Assistant**.
4. Copy the setup text for your assistant from the same page and add it as an MCP server ([how](../ai-assistant.md#ai-enable)). The token in it is a password.
5. Ask: *Call `editor_status` and tell me what you see.* If that answers, paste the prompt.

**With a height map picture:** a square black and white PNG, north at the top, 16-bit if you can. Black is the sea floor (-30 m), 13 % grey is the coast (0 m), white the
highest mountain (200 m). Put it next to the project and write its path into the prompt. **Without one:** leave that line out; the prompt describes the land.

**What to expect:** this is many sessions of work, not one. Answer its questions, look at the pictures after every stage, and walk through the map in the game. An 8000 m map
needs a server plugin (such as the server helper plugin of Rust Build) that lifts Rust's size limit. For a normal server write 6000 m and tell it to multiply all positions by 0.75 and to leave out the smaller places.

## The prompt

```text
Build a Rust map with the Rust Build MCP tools: New Zealand in the east, Australia in the west, the Chatham Islands in the south-east,
recognisable but shrunk to 8000 x 8000 m, old and overrun like the rest of Rust. It must be playable.

FIRST
- Read docs/ai-guide/README.md and docs/ai-guide/generator.md in this project. Call editor_status, then get_guide for overview, coordinates,
  terrain, layers, towns, monuments, generator, paths and checks.
- Positions below are (x, z) in metres: x east, z north, 0,0 in the map centre, sea level 0. They are town centres: move one up to 100 m
  if the ground is better there, but keep the towns' order and directions.
- Work in the stages below. After each: render_map and screenshots, fix what is wrong, map_save under a NEW name, a short report, then go on.
  Write my rules, your decisions and the state of the work into a file in this folder, so a later session can continue.
- For thousands of prefabs write scripts that call the MCP server. Read its token from an environment variable, never write it into a file.

STAGE 1, LAND
- Height map: <PATH TO YOUR PNG>. map_new size 8000, base_height -30. heightmap_import_png with min_height -30, max_height 200, mode island.
  Then compare terrain_sample with the picture at ten places. The import digs lakes that lie below sea level too deep: raise their bed to -6.
  [Delete these lines about the picture if you have no picture. Then make the land yourself with heightmap_set and terrain_modify from this description:]
- North Island: x -2100 to 3900, z -500 to 3900. A long narrow arm to the north-west, 600-1000 m wide, from Auckland past Whangarei to (-2100, 3900), a narrow waist with harbours on both sides at
  Auckland, a wide body with a big lake (Taupo) and a volcanic plateau in the middle, East Cape in the east, a round cape with one
  cone-shaped mountain in the west (New Plymouth), two harbours at the southern tip (Wellington).
- South Island: a long body from the north-east (1100, 600) to the south-west (-3900, -3700), a strait of at least 250 m to the North Island.
  High snowy mountains along its whole length nearer the west coast, a wide plain in the east (Christchurch), a hilly peninsula beside it,
  lakes in the south, deep narrow fiords in the south-west. Stewart Island at (-3030, -3770).
- Australia: x -3800 to -600, z -100 to 2950, mostly flat and dry, red in the middle, green along the east coast, a pointed cape in the north-east,
  a gulf in the north, hills behind the east coast. Tasmania as its own island around (-1180, -120).
- Chathams: x 700 to 3250, z -3100 to -1050, low and windswept, with a lagoon. Pitt Island at (3550, -3340).
- Natural coasts with bays, beaches of 30-80 m for spawning, cliffs only in some places. The outer 200 m of the map is ocean floor at one depth.
- Rivers, 8-12 m wide, each with a bed about 2 m deep, banks up to its surface and a level in the water map: Waikato (Taupo to the west coast),
  Whanganui, Manawatu, Waimakariri, Waitaki, Clutha, Grey, Murray, Brisbane, Burdekin, Murchison and one more where it fits.

STAGE 2, GROUND
- Temperate for New Zealand, Arctic on the Southern Alps and the highest volcanoes, Arid for inland Australia, Tropical or jungle for north-east Australia and
  the Chathams, Tundra in between. Natural patchy textures, no plain circles.
- Much native forest in New Zealand, eucalyptus country and palms in Australia, snow with few rocks. Every bit of land gets a loot tier.

STAGE 3, TOWNS AND LANDMARKS (one region at a time; each town gets its landmarks, some houses, streets, a sign and a place name)
North Island:
- Auckland (640, 2800): CBD towers with the Sky Tower, Vero Centre, Ferry Building, ports with cranes and a container ship, cruise ship,
  Harbour Bridge, War Memorial Museum on its hill, Spark Arena, Eden Park, One Tree Hill, airport, Rangitoto island, villa suburbs
- Whangarei (-380, 3450): Te Matau a Pohe bridge, town basin, Hundertwasser centre, Mount Manaia, waterfalls, Marsden Point refinery
- Hamilton (1110, 1870): river with two bridges, stadium, gardens, university, dairy factory
- Tauranga (1680, 2850): Mount Maunganui, port, harbour bridge, giant kiwifruit, orchards
- Rotorua (2230, 2120): bath house, Te Puia geysers and mud pools, redwood treewalk, gondola, lake with an island, meeting house
- Taupo (1970, 1850): lake, Huka Falls (water falls clear of the cliff), bungy platform, rock carving, geothermal station
- Mount Ruapehu (1755, 1440): a volcano with a crater, smoke and a lava stream down to Lake Taupo
- Gisborne (3690, 2530), Napier and Hastings (3090, 1660, art deco town centre, aquarium, port, Cape Kidnappers)
- New Plymouth (370, 1070): Wind Wand, Te Rewa Rewa bridge, power station chimney, Paritutu rock, Mount Taranaki behind it
- Whanganui (1080, 740): tower, velodrome, paddle steamer. Palmerston North (1850, 690): square, arena, wind farm
- Wellington (1910, -240): Beehive and Parliament, Te Papa, round stadium, railway station, cable car, ferry terminal and ferry, Mount
  Victoria houses, airport, Lower Hutt
South Island:
- Picton (880, 250), Nelson (360, 100, cathedral on steps, port, orchards), Kaikoura (890, -400, whale, giant crayfish, seals)
- Christchurch (-20, -1450): cathedral square, cardboard cathedral, container mall, Hagley Park, stadium, pier, gondola, port of Lyttelton with a road tunnel
- Greymouth (-1170, -910): pancake rocks, brewery, gold town. Timaru (-1010, -2030). Lake Tekapo (-1660, -2040, stone church, observatory, lupins)
- Queenstown (-2030, -2600): lake steamer, gondola, ski lodge with chairlift. Dunedin (-1370, -2960): railway station, castle, steep street, covered stadium, albatross
  head. Milford Sound (-3620, -2620): fiord, two waterfalls, tunnel, cruise boats. Invercargill and Bluff (-2620, -3470): water tower, smelter, signpost
Australia:
- Sydney (-870, 670): opera house with shell roofs, harbour bridge, Sydney Tower, Luna Park, cricket ground, ferries, terraces
- Melbourne (-1320, 240): Flinders Street Station, Eureka Tower, cricket ground, trams, bathing boxes. Great Ocean Road with the Twelve Apostles (-1590, 160)
- Canberra (-1080, 480), Brisbane (-750, 1430, Story Bridge, city hall, wheel), Gold Coast (-660, 1100), Coffs Harbour (-770, 940, big banana),
  Sunshine Coast (-800, 1520, big pineapple), Cairns (-1360, 2520, lagoon, skyrail) with the Great Barrier Reef (-1150, 2560), Blue Mountains (-1050, 670)
- Adelaide (-2050, 490), Barossa Valley (-1980, 650), Broken Hill (-1530, 790), Longreach (-1700, 2060, jet museum)
- Uluru (-2430, 1470, the rock itself, resort, viewing area) and Kata Tjuta, Alice Springs (-2250, 1920), Devils Marbles (-2190, 2130), Coober Pedy (-2300, 1260, underground hotel)
- Darwin (-2280, 2880), Kakadu (-2270, 2800, crocodile hotel), Kimberley (-2670, 2390, striped domes), Broome (-3140, 2250, camels on the beach)
- Perth (-3600, 830), Fremantle (-3720, 770), Rottnest Island (-3810, 820), Pinnacles (-3720, 1290), Kalgoorlie (-3200, 870, open mine), Nullarbor (-2580, 960, roadhouse)
- Hobart (-1180, -150, museum, bridge, convict ruins) and Devonport (-1180, 10, ferry)
Chathams: Waitangi (2010, -2190), Te One (2110, -1750), Owenga (2650, -2450), Port Hutt (1260, -1630, wreck, basalt columns), Kaingaroa (3040, -1230),
  Maunganui (1700, -1030), Tuuta Airport (1850, -1230), Pitt Island (3570, -3350, jungle, first sunrise marker). An ice field with icebergs in the sea at (600, -3300).

STAGE 4, RUST CONTENT with procgen_run_steps on the open map
- Every monument at least once, the big ones not twice. Three fishing villages and stables per main island, two oil rigs, underwater labs, a bandit camp in the north
  and one in the south, swamps, ruins, caves, jungle ziggurats in north-east Australia.
- Rails round North Island, South Island and Australia, linked by train tunnels. The Train Yard is connected. Rails stay above ground otherwise.
- Roads to every town and monument, bridges over rivers, power lines, road and rail topology. Always pass `paths` to road and rail steps so finished towns keep their ground.
- Cliffs, rocks and offshore things last.

STAGE 5, LIFE
- Zombies, wrecks, overgrown streets, few fires. Real tugboats and rowboats as vehicles, not the static ones.
- Vine trees in the jungle, 9-45 m apart, launch points facing each other with nothing between them.
- Furniture, lights and floors in every building that has a door.

RULES
- At most 80,000 prefabs. Use a Rust prefab before building something from cubes; join or drop cubes nobody sees, but never fill a room with them.
- Nothing floats: everything stands on the ground or on something that does.
- Buildings with a door can be walked into. Doors, ships and vehicles stay at scale 1. Backrests go to the wall.
- Signs: white letters on a dark board, readable from the street, never inside a building.
- Visible faces are at least 0.01 m apart, or they flicker.
- Rocks are hollow at the back and the bottom: lean and lower them until no player can look in, from below either. Check again after every change of the ground.
- white_cube only where something must be bright white. Building topology under everything you built.
- Never overwrite a file I saved. Ask before you delete something I made.

LAST
- validate with layout, double_check, ch47, cargo and save. Then your own checks: walk from outside to the furniture in every building, seats, signs, flicker, hollow rocks,
  tracks clear for trains, bed and water of every river, holes of every shaft, prefab count. Try each check once on a fault you know.
- Pictures of every town at eye height and from above; look at each one.
- Say plainly what you could not test. I will walk through the map in the game and send you positions of what is wrong. For each: fix it, find every other place with
  the same cause, and add it to the checks.
```

## Afterwards

Report faults with a position (F1, `client.printpos`) and what you expected. Those rounds make the difference: on this map they found rivers that hung in the air, doors the game
does not scale, rooms filled by a solid block, rocks one could look into, and benches the wrong way round.
