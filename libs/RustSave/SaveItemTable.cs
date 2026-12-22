namespace RustBuild.Save;

// ItemDefinition.category of the game.
public enum ItemCat { Weapon, Construction, Items, Resources, Attire, Tool, Medical, Food, Ammunition, Traps, Misc, All, Common, Component, Search, Favourite, Electrical, Fun }

// What a weapon item is (from its held entity class, else its short name).
public enum WeaponKind { None, Gun, Launcher, Bow, Melee, Throwable, Mod, Siege, Toy }

public sealed class SaveItemInfo
{
    public int Id; public string Short; public ItemCat Category;
    public int Workbench;               // workbench level to craft it (-1 = players can't craft it: loot / shop only)
    public string Held;                 // held entity class (BaseProjectile, BaseMelee, …) or ""
    public WeaponKind Weapon;
    public bool Explosive, ExplosiveIngredient, Armor, Key;
    public override string ToString() => Short;
}

// Item definitions of the game the library was built against (SaveItemTable.g.cs, generated from the item prefabs), plus
// deployable entity prefab → the item that places it. A host with newer game data can add / replace rows (Register).
public static partial class SaveItemTable
{
    static readonly Dictionary<int, SaveItemInfo> _byId = new();
    static readonly Dictionary<string, SaveItemInfo> _byShort = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, string> _deployedBy = new(StringComparer.OrdinalIgnoreCase);
    static readonly object _lock = new();

    static SaveItemTable()
    {
        foreach (var line in ItemRows.Split('\n'))
        {
            var p = line.Trim('\r').Split('|');
            if (p.Length < 5 || !int.TryParse(p[0], out int id)) continue;
            int.TryParse(p[2], out int cat); int.TryParse(p[3], out int wb);
            Add(id, p[1], (ItemCat)cat, wb, p[4]);
        }
        foreach (var line in DeployRows.Split('\n'))
        {
            int bar = line.LastIndexOf('|');
            if (bar > 0) _deployedBy[line[..bar].Trim()] = line[(bar + 1)..].Trim('\r', ' ');
        }
    }

    public static int Count => _byId.Count;
    public static IEnumerable<SaveItemInfo> All { get { lock (_lock) return _byId.Values.ToList(); } }
    public static SaveItemInfo ById(int id) { lock (_lock) return _byId.TryGetValue(id, out var i) ? i : null; }
    public static SaveItemInfo ByShort(string s) { lock (_lock) return s != null && _byShort.TryGetValue(s.Trim(), out var i) ? i : null; }
    // Item short name that deploys this entity prefab (null = not placed from an item).
    public static string DeployedBy(string prefabPath) { lock (_lock) return prefabPath != null && _deployedBy.TryGetValue(prefabPath, out var s) ? s : null; }

    // Live game data from the host (item id, short name, category); workbench / held class kept from the table when known.
    public static void Register(int id, string shortname, int category)
    {
        if (id == 0 || string.IsNullOrEmpty(shortname)) return;
        lock (_lock)
        {
            var old = _byId.TryGetValue(id, out var o) ? o : _byShort.TryGetValue(shortname, out var o2) ? o2 : null;
            Add(id, shortname, (ItemCat)category, old?.Workbench ?? -1, old?.Held ?? "");
        }
    }

    static void Add(int id, string sn, ItemCat cat, int wb, string held)
    {
        var i = new SaveItemInfo { Id = id, Short = sn, Category = cat, Workbench = wb, Held = held ?? "" };
        Classify(i);
        _byId[id] = i; _byShort[sn] = i;
    }

    // ---------------------------------------------------------------- item classes (short names checked against the game's item list)
    static readonly HashSet<string> ExplosiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explosive.timed", "explosive.satchel", "explosives", "grenade.beancan", "grenade.f1", "grenade.bee", "grenade.molotov", "surveycharge",
        "ammo.rifle.explosive", "ammo.grenadelauncher.he", "catapult.ammo.explosive", "catapult.ammo.incendiary", "ballista.bolt.incendiary",
        "submarine.torpedo.straight", "trap.landmine",
    };
    static readonly HashSet<string> IngredientNames = new(StringComparer.OrdinalIgnoreCase) { "gunpowder", "sulfur", "sulfur.ore" };
    static readonly string[] ArmorParts = { "armor", "armour", "helmet", "plate", "roadsign", "facemask", "ballistic", "riot.", "shield", "banditguard", "scientistsuit_heavy", "coffeecan", "hab.armor" };
    static readonly string[] GunPrefixes = { "rifle.", "smg.", "pistol.", "shotgun.", "lmg.", "revolver.", "t1_smg", "hmlmg", "minigun", "m16a2", "blunderbuss", "krieg.shotgun", "50cal" };
    static readonly string[] LauncherPrefixes = { "rocket.launcher", "multiplegrenadelauncher", "homingmissile.launcher", "flamethrower", "military flamethrower" };
    static readonly string[] BowPrefixes = { "bow.", "crossbow", "minicrossbow", "legacy bow", "blowpipe", "speargun" };
    static readonly string[] SiegeNames = { "ballista.", "batteringram", "catapult", "siegetower" };
    static readonly string[] ToyParts = { "water", "paintball", "snowball" };

    static void Classify(SaveItemInfo i)
    {
        string s = i.Short.ToLowerInvariant();
        i.Explosive = ExplosiveNames.Contains(s) || (s.StartsWith("ammo.rocket.") && !s.EndsWith(".smoke")) || (s.Contains("explosive") && !s.StartsWith("component.box"));
        i.ExplosiveIngredient = IngredientNames.Contains(s);
        i.Armor = i.Category == ItemCat.Attire && ArmorParts.Any(s.Contains);
        i.Key = s == "door.key";
        if (i.Category != ItemCat.Weapon) { i.Weapon = i.Explosive && i.Held == "ThrownWeapon" ? WeaponKind.Throwable : WeaponKind.None; return; }
        if (s.StartsWith("weapon.mod.")) i.Weapon = WeaponKind.Mod;
        else if (ToyParts.Any(s.Contains)) i.Weapon = WeaponKind.Toy;
        else if (SiegeNames.Any(s.StartsWith)) i.Weapon = WeaponKind.Siege;
        else if (i.Held is "BaseLauncher" or "FlameThrower" || LauncherPrefixes.Any(s.StartsWith)) i.Weapon = WeaponKind.Launcher;
        else if (i.Held is "BowWeapon" or "CompoundBowWeapon" or "CrossbowWeapon" || BowPrefixes.Any(s.StartsWith)) i.Weapon = WeaponKind.Bow;
        else if (i.Held == "BaseProjectile" || GunPrefixes.Any(s.StartsWith) || s == "pistol.eoka") i.Weapon = WeaponKind.Gun;
        else if (s.StartsWith("grenade.")) i.Weapon = WeaponKind.Throwable;
        else i.Weapon = WeaponKind.Melee;
    }
}
