# Generator steps on the open map

Indices of the world setup in Rust Build 1.0.0 beta. **They can change with the game**: compare with `procgen_steps` first.

| Steps | What |
| --- | --- |
| 6, 7, 8, 9 | canyons, jungle swamps, lakes, oases |
| 17, 18 | harbors, fishing villages |
| 19, 20, 21 | desert military base, arctic research base, main monuments (very large to small) |
| 22, 23, 24 | tunnel entrances, ring rail, train tunnels |
| 25, 26, 27, 28 | rail layout, branches, sidings, rail terrain |
| 29, 30, 31, 32 | tiny monuments, jungle ruins, swamps, ice lakes |
| 34, 35, 36 | road layout, trails, roadside monuments |
| 37, 38 | road topology, rail topology |
| 39, 40, 41, 42 | road terrain, water pipes, road texture, rail texture |
| 43-48, 77 | road objects, power lines, poles, towers |
| 49, 50, 51 | caves, underwater labs |
| 52-71 | ocean topology, cliff topology, cliffs, rocks and decor |
| 73, 74, 75, 76, 78, 79, 81 | offshore, lighthouses, ice, wrecks, vines |
| 86, 87, 88 | ocean, cliff and clutter topology again |

## An order that worked on an 8 km map with four islands

1. 17, 18: harbors and villages
2. 19, 20, 21: big monuments. Keep small islands out with `keep_out`, or a train yard may land there
3. 22, 23, 24, 25, 26, 27, then 28: tunnels and rails
4. 29-32, then 34, 35, 36: small monuments and roads
5. 39 with `paths` = the new roads and the ones they cross; `bridges_build`
6. 37, 38, then 41 and 42 with `paths`, then 40, 43-48, 77
7. 49, 50, 51; then 52-81 for cliffs, rocks and offshore; 86, 87, 88 last

## Settings for one run (`settings`)

| Key | Use |
| --- | --- |
| `mon.nodouble` = true | no second copy of a monument |
| `mon.every` = true | try to place every monument once; with `mon.every.flatten` = false it leaves steep ground alone |
| `mon.unique` | groups of monuments that count as one; empty text lets both harbors in |
| `mon.more.fishing` = true, `.count`, `.islands` | villages per island and number of islands |
| `mon.more.stables` = true, `.count`, `.islands` | the same for stables |
| `island.multi` = true, `island.max`, `island.rails` | use several islands; how many get a ring rail |
| `rail.tunnel.islands` = true | tunnels under the sea between islands |
| `rail.grade.on` = true, `rail.maxgrade` = 9 | limit rail grades (percent) |

`procgen_settings` {filter} finds the rest.

## What went wrong, and the answer

- **Monuments missing after `mon.every`**: no room of the right kind. Labs and rigs may be put outside the map; undo and place them with
  `monument_place` (rigs, lighthouses and fishing villages belong at y 0, harbors at y 1).
- **Roads end in the wild**: leave `join_paths` on, so new roads end on existing ones.
- **A tunnel piece needs replacing**: cells are 216 m apart. Straight pieces, intersections and `tunnel-upwards` pieces must agree with
  their neighbours in track side, or a transition piece must lie between them.
- **Moving a tunnel exit** moves its terrain stamp too: place it with `monument_place`, which applies the stamp, and restore the old
  ground from a height grid you sampled earlier.
- **Power poles on roads**: poles are placed along the line, not the road. Scan the roads and move those that stand on one.
