using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustBuild.Save;

public enum WipeAreaMode { Everywhere, InsideZones, OutsideZones }
public enum WipeZoneShape { Circle, Rectangle }
public enum WipeItemScope { PlayerOwned, Everything }
public enum WipeVehicleScope { OwnedOrLocked, All }
public enum WipeGradeMode { Keep, Set, CapAt, RaiseTo }
public enum WipeGrade { Twigs, Wood, Stone, Metal, TopTier }
public enum WipePlayerHealth { Keep, Heal }

// A zone on the map, in the save's world coordinates (Unity axes: X east, Z north, metres from the map centre).
public sealed class WipeZone
{
    public string Name { get; set; } = "";
    public WipeZoneShape Shape { get; set; } = WipeZoneShape.Circle;
    public float X { get; set; }
    public float Z { get; set; }
    public float Radius { get; set; } = 100f;
    public float SizeX { get; set; } = 200f;
    public float SizeZ { get; set; } = 200f;

    public bool Contains(float x, float z) => Shape == WipeZoneShape.Circle
        ? (x - X) * (x - X) + (z - Z) * (z - Z) <= Radius * Radius
        : Math.Abs(x - X) <= SizeX * 0.5f && Math.Abs(z - Z) <= SizeZ * 0.5f;
    public override string ToString() => Shape == WipeZoneShape.Circle ? $"{Name} circle {X:0},{Z:0} r {Radius:0}" : $"{Name} rect {X:0},{Z:0} {SizeX:0}×{SizeZ:0}";
}

// Label / group / help text of one option (the editor builds its window from these; the command line prints them).
[AttributeUsage(AttributeTargets.Property)]
public sealed class WipeOptAttribute : Attribute
{
    public readonly string Group, Label, Help; public string[] Choices; public float Min = float.NaN, Max = float.NaN;
    public WipeOptAttribute(string group, string label, string help) { Group = group; Label = label; Help = help; }
}

public sealed record WipeOptionInfo(string Name, string Group, string Label, string Help, Type Type, string[] Choices, float Min, float Max, PropertyInfo Prop);

// Every setting of a .sav wipe / reset (SaveWipe.Apply). JSON round-trips through ToJson / FromJson (enums as names,
// missing properties keep their defaults). Defaults change nothing; presets switch groups of options on.
public sealed class SaveWipeOptions
{
    public const string GGeneral = "General", GScope = "Where", GItems = "Items", GContainers = "Containers", GPlayers = "Players", GEntities = "Entities", GBuildings = "Buildings & locks";
    public static readonly string[] DeployableKinds = { "Storage", "Ovens", "Crafting", "Farming", "DoorsWindows", "Defences", "LightsDecor", "Other" };
    public static readonly string[] DeployableKindLabels = { "Storage boxes, stashes, fridges, lockers", "Furnaces, refineries, campfires, BBQs", "Workbenches, research / repair / mixing tables", "Planters, composters, beehives, coops, water catchers", "Doors, hatches, gates, windows, shutters, ladders", "Barricades, high external walls and gates", "Lights, signs, rugs, furniture, decorations", "Any other deployable" };
    public static readonly string[] VehicleTypes = { "Horse", "Car", "Minicopter", "ScrapHeli", "AttackHeli", "Boat", "Submarine", "Snowmobile", "Bike", "Balloon", "Train", "Siege", "Other" };

    // ---- general
    [WipeOpt(GGeneral, "Preset", "Name of the preset these settings started from (information only).")]
    public string Preset { get; set; } = "Custom";
    [WipeOpt(GGeneral, "New wipe id", "Give the save a new wipe id, like a fresh server wipe: per-wipe player data keyed by it (previous-life stats, the wipe id plugins and analytics see) starts over.")]
    public bool NewWipeId { get; set; }
    [WipeOpt(GGeneral, "Reset wipe date", "Set the save's creation time to now (the server reports its wipe / born date from it).")]
    public bool ResetSaveDate { get; set; }

    // ---- where
    [WipeOpt(GScope, "Area", "Everywhere, only inside the zones, or only outside the zones.")]
    public WipeAreaMode AreaMode { get; set; } = WipeAreaMode.Everywhere;
    [WipeOpt(GScope, "Zones", "Circles / rectangles in map coordinates (X east, Z north, from the map centre). A building counts as inside when its centre is.")]
    public List<WipeZone> Zones { get; set; } = new();
    [WipeOpt(GScope, "Leave monuments alone", "Nothing inside a monument is touched (needs the map: the editor uses the open map's monuments; the command line uses the .map file).")]
    public bool ProtectMonuments { get; set; }
    [WipeOpt(GScope, "Keep these players", "SteamIDs whose things are never touched: their sleeper and inventory, anything they own or placed, bags assigned to them, and every building whose tool cupboard authorises them.")]
    public List<ulong> KeepSteamIds { get; set; } = new();
    [WipeOpt(GScope, "Item rules apply to", "PlayerOwned: player inventories and containers players placed or own (plus corpses, backpacks and dropped items). Everything: also world loot crates, barrels and monument containers.")]
    public WipeItemScope ItemScope { get; set; } = WipeItemScope.PlayerOwned;

    // ---- items
    [WipeOpt(GItems, "Explosives", "C4, satchel charges, beancans, F1 / sticky grenades, molotovs, rockets (all but smoke), explosive 5.56, 40 mm HE, explosives, survey charges, landmines, explosive / incendiary catapult and ballista ammo, torpedoes.")]
    public bool RemoveExplosives { get; set; }
    [WipeOpt(GItems, "Explosive ingredients", "Gunpowder, sulfur and sulfur ore.")]
    public bool RemoveExplosiveIngredients { get; set; }
    [WipeOpt(GItems, "Guns", "Pistols, revolvers, SMGs, shotguns, rifles, LMGs, miniguns, mounted 50 cal.")]
    public bool RemoveGuns { get; set; }
    [WipeOpt(GItems, "Launchers & flamethrowers", "Rocket launchers, grenade launchers, homing launchers, flamethrowers.")]
    public bool RemoveLaunchers { get; set; }
    [WipeOpt(GItems, "Bows & crossbows", "Bows, compound bows, crossbows, blowpipes, spearguns.")]
    public bool RemoveBows { get; set; }
    [WipeOpt(GItems, "Melee weapons", "Swords, spears, knives, clubs, maces, machetes and other melee weapons.")]
    public bool RemoveMelee { get; set; }
    [WipeOpt(GItems, "Weapon attachments", "Scopes, sights, silencers, lasers, extended magazines… (also those fitted on guns that stay).")]
    public bool RemoveWeaponMods { get; set; }
    [WipeOpt(GItems, "Lowest weapon tier", "Weapon rules only remove weapons of this workbench tier or higher (0 = all; 1, 2, 3 = tier 1 / 2 / 3 and loot-only weapons).", Min = 0, Max = 3)]
    public int MinWeaponTier { get; set; }
    [WipeOpt(GItems, "Ammunition", "Every ammo type: bullets, shells, arrows, rockets, darts, bolts.")]
    public bool RemoveAmmo { get; set; }
    [WipeOpt(GItems, "Armour", "Helmets, face masks, chest plates, road sign / wood / bone / heavy plate armour, riot gear, shields.")]
    public bool RemoveArmor { get; set; }
    [WipeOpt(GItems, "All clothing", "Every wearable item (armour included).")]
    public bool RemoveClothing { get; set; }
    [WipeOpt(GItems, "Resources", "Wood, stone, ores, metal fragments, high quality metal, cloth, leather, fat, charcoal, fuel… (also see Resource amount).")]
    public bool RemoveResources { get; set; }
    [WipeOpt(GItems, "Resource amount %", "Keep this percentage of every resource stack (100 = unchanged). Ignored when Resources are removed.", Min = 0, Max = 100)]
    public int ResourcePercent { get; set; } = 100;
    [WipeOpt(GItems, "Components", "Gears, springs, pipes, tech trash, rope, sewing kits, road signs, sheet metal and other components.")]
    public bool RemoveComponents { get; set; }
    [WipeOpt(GItems, "Tools", "Pickaxes, hatchets, salvaged tools, chainsaws, jackhammers, hammers, building plans, torches.")]
    public bool RemoveTools { get; set; }
    [WipeOpt(GItems, "Medical", "Bandages, syringes, med kits.")]
    public bool RemoveMedical { get; set; }
    [WipeOpt(GItems, "Food", "Food and drink.")]
    public bool RemoveFood { get; set; }
    [WipeOpt(GItems, "Construction items", "Doors, locks, ladders, barricades, windows, walls and other building items not placed yet.")]
    public bool RemoveConstructionItems { get; set; }
    [WipeOpt(GItems, "Deployable items", "Boxes, furnaces, workbenches, sleeping bags and other placeable items not placed yet.")]
    public bool RemoveDeployableItems { get; set; }
    [WipeOpt(GItems, "Trap & turret items", "Turrets, traps, landmines, SAM sites not placed yet.")]
    public bool RemoveTrapItems { get; set; }
    [WipeOpt(GItems, "Electrical items", "Electrical and industrial items not placed yet.")]
    public bool RemoveElectricalItems { get; set; }
    [WipeOpt(GItems, "Misc & fun items", "Miscellaneous items, instruments, fireworks and other fun items.")]
    public bool RemoveMiscItems { get; set; }
    [WipeOpt(GItems, "Blueprint items", "Blueprints lying in boxes / inventories. Learned blueprints are kept by the server in player.blueprints.*.db, not in the .sav.")]
    public bool RemoveBlueprints { get; set; }
    [WipeOpt(GItems, "Door keys", "Keys for key locks.")]
    public bool RemoveDoorKeys { get; set; }
    [WipeOpt(GItems, "Always remove", "Item short names (or item ids) that are always removed, e.g. rifle.ak, explosive.timed.")]
    public List<string> ItemBlacklist { get; set; } = new();
    [WipeOpt(GItems, "Never remove", "Item short names (or item ids) that no item rule removes (whole-container emptying and removed entities still take them).")]
    public List<string> ItemWhitelist { get; set; } = new();

    // ---- containers
    [WipeOpt(GContainers, "Empty storage boxes", "Wooden / large boxes, stashes, coffins, fridges, cabinets, barrels and other storage.")]
    public bool EmptyBoxes { get; set; }
    [WipeOpt(GContainers, "Empty furnaces & ovens", "Furnaces, large furnaces, electric furnaces, refineries, campfires, BBQs, fireplaces.")]
    public bool EmptyFurnaces { get; set; }
    [WipeOpt(GContainers, "Empty lockers", "Lockers (their clothing and weapon slots).")]
    public bool EmptyLockers { get; set; }
    [WipeOpt(GContainers, "Empty vending machines", "Player vending machines' stock (sell orders stay).")]
    public bool EmptyVending { get; set; }
    [WipeOpt(GContainers, "Empty tool cupboards", "Upkeep resources in tool cupboards: buildings start decaying.")]
    public bool EmptyToolCupboards { get; set; }
    [WipeOpt(GContainers, "Empty vehicle storage", "Fuel tanks, storage modules, boat dry boxes, saddle bags of vehicles.")]
    public bool EmptyVehicleStorage { get; set; }
    [WipeOpt(GContainers, "Empty other containers", "Workbenches, research / repair / mixing tables, planters, composters, turrets, water catchers, weapon racks and every other player container.")]
    public bool EmptyOtherContainers { get; set; }
    [WipeOpt(GContainers, "Remove world loot", "Delete loot crates and barrels (not supply drops / locked crates in progress) so the server spawns fresh ones.")]
    public bool RemoveWorldLoot { get; set; }

    // ---- players
    [WipeOpt(GPlayers, "Remove sleepers", "Delete every player body in the save: players start fresh (new spawn, empty inventory) when they join.")]
    public bool RemoveSleepers { get; set; }
    [WipeOpt(GPlayers, "Clear inventories", "Empty players' main inventory and hot bar.")]
    public bool ClearInventories { get; set; }
    [WipeOpt(GPlayers, "Clear worn clothing", "Take off everything players wear (armour, clothing, backpacks).")]
    public bool ClearClothing { get; set; }
    [WipeOpt(GPlayers, "Health & metabolism", "Heal: full health, food and water; no bleeding, radiation, poison, wetness.")]
    public WipePlayerHealth PlayerHealth { get; set; } = WipePlayerHealth.Keep;
    [WipeOpt(GPlayers, "Move sleepers", "Move every sleeper to the point below (spread over a few metres), e.g. to Outpost.")]
    public bool TeleportSleepers { get; set; }
    [WipeOpt(GPlayers, "Move to X", "Map X (east) of the point sleepers are moved to.")]
    public float TeleportX { get; set; }
    [WipeOpt(GPlayers, "Move to Y", "Height of the point sleepers are moved to (ground height there).")]
    public float TeleportY { get; set; }
    [WipeOpt(GPlayers, "Move to Z", "Map Z (north) of the point sleepers are moved to.")]
    public float TeleportZ { get; set; }
    [WipeOpt(GPlayers, "Remove teams", "Disband every team and clear players' team / clan references in the save (clans themselves live in clans.*.db).")]
    public bool RemoveTeams { get; set; }

    // ---- entities
    [WipeOpt(GEntities, "Everything players made", "Delete everything built, placed or owned by players: buildings, deployables, owned vehicles, bags, player corpses (not the players themselves — see Remove sleepers).")]
    public bool RemovePlayerMade { get; set; }
    [WipeOpt(GEntities, "Buildings", "Delete player buildings: building blocks plus everything attached to them (doors, deployables with the building's id).")]
    public bool RemoveBuildings { get; set; }
    [WipeOpt(GEntities, "Sleeping bags & beds", "Sleeping bags, beds, beach towels, camper van beds (players lose their respawn points).")]
    public bool RemoveSleepingBags { get; set; }
    [WipeOpt(GEntities, "Wooden shelters", "Legacy wood shelters (respawn points).")]
    public bool RemoveShelters { get; set; }
    [WipeOpt(GEntities, "Tool cupboards", "Delete tool cupboards: no building privilege, buildings decay.")]
    public bool RemoveToolCupboards { get; set; }
    [WipeOpt(GEntities, "Turrets", "Auto turrets, flame turrets, shotgun traps, player SAM sites.")]
    public bool RemoveTurrets { get; set; }
    [WipeOpt(GEntities, "Traps", "Landmines, bear traps, floor spikes.")]
    public bool RemoveTraps { get; set; }
    [WipeOpt(GEntities, "Electrical", "Player electrical, water and industrial entities (generators, batteries, switches, lights, pumps, conveyors…).")]
    public bool RemoveElectrical { get; set; }
    [WipeOpt(GEntities, "Deployables", "Placed deployables of these kinds (player-placed only).", Choices = new[] { "Storage", "Ovens", "Crafting", "Farming", "DoorsWindows", "Defences", "LightsDecor", "Other" })]
    public List<string> RemoveDeployables { get; set; } = new();
    [WipeOpt(GEntities, "Corpses", "Player and NPC corpses (and their loot).")]
    public bool RemoveCorpses { get; set; }
    [WipeOpt(GEntities, "Backpacks & item drops", "Dropped backpacks and death bags lying in the world.")]
    public bool RemoveBackpacks { get; set; }
    [WipeOpt(GEntities, "Dropped items", "Single items lying on the ground.")]
    public bool RemoveDroppedItems { get; set; }
    [WipeOpt(GEntities, "Vehicles", "Delete vehicles of the types below (none ticked = every type).")]
    public bool RemoveVehicles { get; set; }
    [WipeOpt(GEntities, "Vehicle types", "Which vehicle types Vehicles removes (empty = all).", Choices = new[] { "Horse", "Car", "Minicopter", "ScrapHeli", "AttackHeli", "Boat", "Submarine", "Snowmobile", "Bike", "Balloon", "Train", "Siege", "Other" })]
    public List<string> VehicleTypesToRemove { get; set; } = new();
    [WipeOpt(GEntities, "Which vehicles", "OwnedOrLocked: only vehicles with an owner or a lock (the game records no owner for most vehicles). All: every vehicle (the server respawns world ones).")]
    public WipeVehicleScope VehicleScope { get; set; } = WipeVehicleScope.OwnedOrLocked;

    // ---- buildings & locks
    [WipeOpt(GBuildings, "Building grade", "Keep, Set every block to the grade, CapAt (downgrade blocks above it) or RaiseTo (upgrade blocks below it). Health keeps its fraction; grade skins reset.")]
    public WipeGradeMode GradeMode { get; set; } = WipeGradeMode.Keep;
    [WipeOpt(GBuildings, "Grade", "Twigs, Wood, Stone, Metal or TopTier (armoured).")]
    public WipeGrade Grade { get; set; } = WipeGrade.Stone;
    [WipeOpt(GBuildings, "Reset decay & upkeep", "Restart decay and upkeep timers of every player building and deployable.")]
    public bool ResetDecay { get; set; }
    [WipeOpt(GBuildings, "Clear authorisations", "Nobody is authorised on tool cupboards, turrets or code locks any more.")]
    public bool ClearAuth { get; set; }
    [WipeOpt(GBuildings, "Clear lock codes", "Code locks lose their code and guest code and unlock; key locks unlock and get a new key code (old keys no longer fit).")]
    public bool ClearLockCodes { get; set; }
    [WipeOpt(GBuildings, "Remove locks", "Delete every code lock and key lock.")]
    public bool RemoveLocks { get; set; }

    // ---------------------------------------------------------------- presets
    public static readonly string[] PresetNames = { "Custom", "Full wipe (players gone)", "Gun wipe", "Explosives wipe", "Loot wipe (empty boxes)", "Soft wipe (keep buildings, clear inventories)" };
    public static readonly string[] PresetHelp =
    {
        "Your own choice: tick the settings you need in the tabs below (hover one for what it does).",
        "Everything players made or own is deleted, sleepers too; dropped items, corpses and backpacks gone, teams disbanded, world loot respawns, new wipe id and date. The map's world entities stay.",
        "Guns, launchers, ammunition and weapon attachments are removed from every player inventory and container.",
        "Every explosive and rocket is removed, and gunpowder / sulfur with them.",
        "Every player container is emptied (boxes, furnaces, lockers, vending machines, vehicles, other containers; tool cupboards keep upkeep); dropped items, backpacks and corpses removed; world loot respawns.",
        "Buildings stay with their tool cupboards and upkeep; players' inventories, worn clothing and every other container are emptied, players healed, decay timers restarted.",
    };

    public static SaveWipeOptions FromPreset(string name)
    {
        var o = new SaveWipeOptions { Preset = PresetNames.Contains(name) ? name : "Custom" };
        switch (Array.IndexOf(PresetNames, name))
        {
            case 1:
                o.RemovePlayerMade = o.RemoveSleepers = o.RemoveDroppedItems = o.RemoveCorpses = o.RemoveBackpacks = o.RemoveTeams = o.RemoveWorldLoot = true;
                o.NewWipeId = o.ResetSaveDate = true;
                break;
            case 2: o.RemoveGuns = o.RemoveLaunchers = o.RemoveAmmo = o.RemoveWeaponMods = true; break;
            case 3: o.RemoveExplosives = o.RemoveExplosiveIngredients = true; break;
            case 4:
                o.EmptyBoxes = o.EmptyFurnaces = o.EmptyLockers = o.EmptyVending = o.EmptyVehicleStorage = o.EmptyOtherContainers = true;
                o.RemoveDroppedItems = o.RemoveBackpacks = o.RemoveCorpses = o.RemoveWorldLoot = true;
                break;
            case 5:
                o.ClearInventories = o.ClearClothing = true;
                o.EmptyBoxes = o.EmptyFurnaces = o.EmptyLockers = o.EmptyVending = o.EmptyVehicleStorage = o.EmptyOtherContainers = true;
                o.RemoveDroppedItems = o.RemoveBackpacks = o.RemoveCorpses = true;
                o.PlayerHealth = WipePlayerHealth.Heal; o.ResetDecay = true;
                break;
        }
        return o;
    }

    // ---------------------------------------------------------------- JSON
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() },
    };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static SaveWipeOptions FromJson(string json) => JsonSerializer.Deserialize<SaveWipeOptions>(json, Json) ?? new SaveWipeOptions();
    public SaveWipeOptions Clone() => FromJson(ToJson());

    public static IReadOnlyList<WipeOptionInfo> Describe() => _describe ??= typeof(SaveWipeOptions).GetProperties()
        .Select(p => (p, a: p.GetCustomAttribute<WipeOptAttribute>())).Where(x => x.a != null)
        .Select(x => new WipeOptionInfo(x.p.Name, x.a.Group, x.a.Label, x.a.Help, x.p.PropertyType, x.a.Choices, x.a.Min, x.a.Max, x.p)).ToList();
    static List<WipeOptionInfo> _describe;

    // Plain-text option reference (name, type, default, help) for the command line's help.
    public static string Reference()
    {
        var d = new SaveWipeOptions(); var sb = new System.Text.StringBuilder();
        foreach (var g in Describe().GroupBy(i => i.Group))
        {
            sb.Append("== ").Append(g.Key).Append('\n');
            foreach (var i in g)
            {
                string type = i.Type.IsEnum ? string.Join(" | ", Enum.GetNames(i.Type)) : i.Choices != null ? "list of " + string.Join(", ", i.Choices) : i.Type == typeof(bool) ? "true | false" : i.Type.Name;
                sb.Append($"  {i.Name} ({type}; default {JsonSerializer.Serialize(i.Prop.GetValue(d), Json).Replace("\n", "").Replace("  ", "")}): {i.Label}. {i.Help}\n");
            }
        }
        sb.Append("Presets: ").Append(string.Join("; ", PresetNames)).Append('\n');
        return sb.ToString();
    }

    // Settings that can't work as given (empty = fine).
    public List<string> Validate()
    {
        var l = new List<string>();
        if (AreaMode != WipeAreaMode.Everywhere && Zones.Count == 0) l.Add("Area is limited to zones but no zone is set.");
        foreach (var z in Zones) if ((z.Shape == WipeZoneShape.Circle && z.Radius <= 0) || (z.Shape == WipeZoneShape.Rectangle && (z.SizeX <= 0 || z.SizeZ <= 0))) l.Add($"Zone '{z.Name}' has no size.");
        if (ResourcePercent is < 0 or > 100) l.Add("Resource amount must be 0–100 %.");
        if (MinWeaponTier is < 0 or > 3) l.Add("Lowest weapon tier must be 0–3.");
        foreach (var k in RemoveDeployables) if (!DeployableKinds.Contains(k, StringComparer.OrdinalIgnoreCase)) l.Add($"Unknown deployable kind '{k}' (use {string.Join(", ", DeployableKinds)}).");
        foreach (var k in VehicleTypesToRemove) if (!VehicleTypes.Contains(k, StringComparer.OrdinalIgnoreCase)) l.Add($"Unknown vehicle type '{k}' (use {string.Join(", ", VehicleTypes)}).");
        foreach (var s in ItemBlacklist.Concat(ItemWhitelist)) if (!int.TryParse(s, out _) && SaveItemTable.ByShort(s) == null) l.Add($"Unknown item '{s}'.");
        return l;
    }

    // True when nothing would change.
    public bool IsEmpty => SaveWipe.Rules(this).Count == 0;
}
