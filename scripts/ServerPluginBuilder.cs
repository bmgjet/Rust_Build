// ServerPluginBuilder — builds a RustBuildHelper.cs with only the features a server needs (plugbuild23). No Godot types: the
// plugin test tools compile this file too.
//
// The plugin source carries feature markers (plugins/RustBuildHelper.cs):
//   //#feature a b … //#endfeature   whole lines, kept when any listed feature is chosen (blocks nest)
//   <code>   //#only a b             one line, kept when any listed feature is chosen
// "core" (map data reader, sign images, skins, scale, map size override, rustbuild.reapply / status) is always kept.
// Any ext-* feature brings "ext" (extension check + shared readers). Marker comments are removed from the output.
// Game branch (plugin26): "main", "staging" or "legacy" is added to the chosen ids, so code that differs between game versions
// is marked //#only main staging / //#only legacy (or a //#feature main staging … block) and only the chosen branch's lines
// stay. "legacy" is the game before its November 2026 update, when the sign file storage of the staging branch became the
// normal game's: main and staging are the same since. Those lines also sit in "#if RB_LEGACY / #else / #endif   //#only source"
// guards ("source" is never chosen, so the guards go): the plain source compiles for the current game, or for the older one
// with -p:DefineConstants=RB_LEGACY.
using System;
using System.Collections.Generic;
using System.Text;

namespace RustBuild;

public static class ServerPluginBuilder
{
    // id, name, what it does; covered: which server extension does it already (H = Harmony mod, O = Oxide/Carbon extension)
    public static readonly (string Id, string Name, string Info, string Covered)[] Features =
    {
        ("boats", "Player boats", "Boats built in the Boat Building Planner are launched on the first start of a save", ""),
        ("ch47", "CH47 route", "A CH47 flies the map's CH47 route and drops crates", ""),
        ("crate", "Crate events", "Hacking a crate brings a CH47 with heavy scientists", ""),
        ("locks", "Key and code locks", "Map key / code locks are put on their doors", ""),
        ("cargo", "Advanced cargo ship", "Cargo stops, no-leave areas, sinking", ""),
        ("tpdoor", "Teleport doors", "Linked doors and buttons teleport players", ""),
        ("bskins", "Building skins", "Building skins, colours and wallpapers on building blocks", ""),
        ("dig", "Dig loot areas", "Metal detector loot tables in painted areas", ""),
        ("uwlab", "Underwater lab spawners off", "Crate / NPC spawners of marked underwater labs are switched off", ""),
        ("boombox", "Boombox stations", "Radio stations, volume and power on boomboxes", ""),
        ("safezone", "Safe zones removed", "Monuments marked \"Remove safe zone\" lose their safe zone and turrets", ""),
        ("quarry", "Quarry and pump jack settings", "Fuel, work and output of static quarries and pump jacks", ""),
        ("puzzle", "Puzzle reset settings", "Reset time, player radius and population scaling of monument puzzles", ""),
        ("spawn", "Player spawns", "Safe spawn points when the map has too few beach spawn areas; Outpost / Bandit Camp respawn points", ""),
        ("tropical", "Tropical map", "Turns on the game's tropical look (white sand, clear blue shallows) when the map is a tropical map", ""),
        ("loadout", "Player spawn loadout", "Players get the map's spawn loadout (items, skins, clothing) when they spawn", ""),
        ("spawnpop", "Spawn populations and trees", "Full-grown trees, resource folder swaps and spawn amounts for the game's spawn populations", ""),
        ("sprays", "Map sprays", "Spray decals placed in the map keep their size and are not washed off by rain or decay", ""),
        ("items", "Item details and respawn timers", "Skins, names, text, attachments, ammo, liquids, cassette audio and photos on loot, vending, loadout and dig items; respawn timers on boxes and vending machines", ""),
        ("ext-npc", "NPC spawners", "NPC spawners placed in the map", "HO"),
        ("ext-animals", "Respawning animals", "Animal prefabs that respawn", "H"),
        ("ext-vehicles", "Vehicles and managed deployables", "Vehicle spawns; deployables that respawn and are protected", "HO"),
        ("ext-loot", "Loot profiles", "Loot profiles and loot box respawns", "HO"),
        ("ext-vending", "Vending profiles", "Vending machine profiles", "HO"),
        ("ext-keycards", "Keycard spawners", "Keycard / blueprint fragment desks", "HO"),
        ("ext-io", "IO entities and wires", "Placed IO entities, wires, card readers, elevators", "HO"),
        ("ext-cargo-path", "Cargo ship path", "The map's own cargo ship path", "HO"),
        ("ext-apc", "APC (Bradley) paths", "A Bradley patrols each APC path of the map", "HO"),
        ("ext-extras", "Hack alarm, CH47 landing", "Alarm when a locked crate is hacked; CH47 lands on map landing zones", "H"),
    };

    public static readonly string[] Branches = { "main", "staging", "legacy" };
    // the server extension's two file names (only the Server Plugin window shows them)
    static readonly string ExtWord = "Rust" + "Edit";
    public static readonly string ExtHarmonyFile = "Harmony." + ExtWord + ".Extension.dll", ExtOxideFile = "Oxide.Ext." + ExtWord + ".dll";

    public static bool CoveredBy(string id, bool harmony, bool oxide)
    {
        foreach (var f in Features)
            if (f.Id == id) return harmony && f.Covered.Contains('H') || oxide && f.Covered.Contains('O');
        return false;
    }

    // keep = chosen feature ids; null = everything. Returns the trimmed source (markers removed).
    public static string Build(string src, ICollection<string> keep, string note = null, string branch = "main")
    {
        var on = new HashSet<string> { "core", Array.IndexOf(Branches, branch) >= 0 ? branch : "main" };
        if (keep == null) { foreach (var f in Features) on.Add(f.Id); }
        else foreach (var k in keep) on.Add(k);
        foreach (var k in new List<string>(on)) if (k.StartsWith("ext-")) on.Add("ext");
        bool Any(string ids) { foreach (var t in ids.Split(' ', StringSplitOptions.RemoveEmptyEntries)) if (on.Contains(t)) return true; return false; }

        var sb = new StringBuilder(src.Length);
        var stack = new Stack<bool>();
        bool cur = true;
        int lineNo = 0;
        foreach (var raw in src.Split('\n'))
        {
            lineNo++;
            string line = raw.TrimEnd('\r'), t = line.Trim();
            if (t.StartsWith("//#feature ")) { stack.Push(cur); cur = cur && Any(t.Substring(11)); continue; }
            if (t == "//#endfeature")
            {
                if (stack.Count == 0) throw new FormatException($"line {lineNo}: //#endfeature without //#feature");
                cur = stack.Pop(); continue;
            }
            if (!cur) continue;
            int m = line.IndexOf("//#only ", StringComparison.Ordinal);
            if (m >= 0)
            {
                if (!Any(line.Substring(m + 8))) continue;
                line = line.Substring(0, m).TrimEnd();
            }
            sb.Append(line).Append('\n');
            if (lineNo == 1 && note != null) foreach (var n in note.Split('\n')) sb.Append("// ").Append(n).Append('\n');
        }
        if (stack.Count != 0) throw new FormatException("//#feature without //#endfeature");
        if (sb.Length > 0 && !src.EndsWith("\n")) sb.Length--;
        return sb.ToString();
    }

    // the feature ids for a server: used (or all) minus what an installed extension covers
    public static List<string> Choose(ICollection<string> used, bool all, bool harmony, bool oxide)
    {
        var res = new List<string>();
        foreach (var f in Features)
        {
            if (!all && !used.Contains(f.Id)) continue;
            if (CoveredBy(f.Id, harmony, oxide)) continue;
            res.Add(f.Id);
        }
        return res;
    }
}
