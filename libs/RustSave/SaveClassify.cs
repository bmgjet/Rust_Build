namespace RustBuild.Save;

public enum SaveCategory : byte
{
    Player, Npc, Animal, Building, Deployable, Storage, Loot, Vehicle, Electrical, Tree, Bush, Ore, Log, Collectible, Plant,
    Corpse, DroppedItem, HeldItem, MapEntity, System, Other,
}

// Player = made / owned by players (their buildings, deployables, sleepers, bags, corpses, owned vehicles);
// World = map and spawn-population entities (monument doors / recyclers, trees, ores, loot, NPCs, animals, world vehicles);
// System = server singletons (environment, relationship / clan managers, events) that every save carries.
public enum SaveOwnership : byte { World, Player, System }

public static class SaveClassify
{
    public static readonly string[] CategoryNames =
    {
        "Players", "NPCs", "Animals", "Building blocks", "Deployables", "Storage", "Loot", "Vehicles", "Electrical", "Trees", "Bushes", "Ore nodes",
        "Logs", "Collectibles", "Plants", "Corpses", "Dropped items", "Held items", "Monument entities", "System", "Other",
    };
    public const int CategoryCount = 21;

    public static bool IsSteamId(ulong id) => id >= 76561197960265728UL && id < 76561202255233024UL;

    public static SaveCategory Category(SaveEntity e, string path)
    {
        string p = path?.ToLowerInvariant() ?? "";
        if (e.IsPlayer) return IsSteamId(e.UserId) ? SaveCategory.Player : SaveCategory.Npc;
        if (p.Contains("/bundled/prefabs/system/") || e.Has("environment") || e.Has("relationshipManager") || e.Has("clanManager") || e.Has("reclaimManager")
            || e.Has("powergridManager") || e.Has("deepSeaManager") || e.Has("gameMode") || e.Has("territoryZones") || p.Contains("/events/")) return SaveCategory.System;
        if (e.IsBlock) return SaveCategory.Building;
        if (p.Contains("/autospawn/resource/"))
        {
            string dir = p[..Math.Max(0, p.LastIndexOf('/'))]; dir = dir[(dir.LastIndexOf('/') + 1)..];
            if (dir.StartsWith("ore") || dir.Contains("_ore")) return SaveCategory.Ore;
            if (dir.Contains("log") || dir.Contains("driftwood") || p.Contains("dead_log")) return SaveCategory.Log;
            if (dir.Contains("bush") || dir.Contains("cactus")) return SaveCategory.Bush;
            return SaveCategory.Tree;
        }
        if (p.Contains("/autospawn/collectable/")) return SaveCategory.Collectible;
        if (e.Has("lootableCorpse") || e.Has("corpse") || p.Contains("corpse")) return SaveCategory.Corpse;
        if (e.Has("worldItem")) return SaveCategory.DroppedItem;
        if (e.Has("heldEntity") || e.Has("baseProjectile") || e.Has("projectileWeaponMod") || (p.Contains(".entity.prefab") && (p.Contains("/weapons/") || p.Contains("/tools/") || p.Contains("/weapon mods/") || p.Contains("/food/")))) return SaveCategory.HeldItem;
        if (e.Has("lootContainer") || (p.Contains("/radtown/") && (p.Contains("crate") || p.Contains("barrel") || p.Contains("loot"))) || p.Contains("junkpile")) return SaveCategory.Loot;
        if (e.Has("growableEntity") || p.Contains("/plants/")) return SaveCategory.Plant;
        if (p.Contains("ridablehorse") || p.Contains("/horse/")) return SaveCategory.Vehicle;
        if (e.Has("baseNPC") || e.Has("livestockAnimal") || e.Has("critterAnimal") || p.Contains("/rust.ai/agents/") || p.Contains("/animals/") || p.Contains("/rust.ai/gen2/")) return SaveCategory.Animal;
        if (e.Has("baseVehicle") || e.Has("vehicleModule") || e.Has("baseTrain") || e.Has("modularCar") || e.Has("baseBoat") || p.Contains("/vehicles/") || p.Contains("/vehicle/")
            || p.Contains("/ch47/") || p.Contains("/patrol helicopter/") || p.Contains("/bradley/")) return SaveCategory.Vehicle;
        if (p.Contains("/npc/") && !p.Contains("autoturret") && !p.Contains("vending") && !p.Contains("spawner") && !p.Contains("sam_")) return SaveCategory.Npc;
        bool staticEnt = p.Contains("/static/") || p.Contains(".static") || p.Contains("/scenes/prefabs/") || p.Contains("maintainables") || p.Contains("/monument")
            || p.Contains("/misc/permstore/") || p.Contains("/content/structures/") || p.Contains("/content/props/") || p.Contains("/bundled/prefabs/radtown/")
            || p.Contains("npcvendingmachines") || p.Contains("/apartment/") || p.Contains("/deepsea/") || p.Contains("spawner") || p.Contains("sam_static");
        if (staticEnt && e.OwnerId == 0 && e.BuildingId == 0) return SaveCategory.MapEntity;
        if (e.Has("storageBox")) return SaveCategory.Storage;
        if (p.Contains("/io/") || p.Contains("/playerioents/")) return SaveCategory.Electrical;
        if (p.Contains("/deployable/") || p.Contains("/building/") || p.Contains("/locks/") || p.Contains("/voiceaudio/") || p.Contains("/misc/")) return SaveCategory.Deployable;
        return SaveCategory.Other;
    }

    public static SaveOwnership Ownership(SaveEntity e, SaveCategory cat, Func<SaveEntity, SaveCategory> catOf = null)
    {
        if (cat == SaveCategory.System) return SaveOwnership.System;
        if (cat == SaveCategory.Player) return SaveOwnership.Player;
        if (IsSteamId(e.OwnerId) || e.BuildingId != 0 || cat == SaveCategory.Building || IsSteamId(e.CorpsePlayerId)) return SaveOwnership.Player;
        var r = e.Root;
        if (r != e && catOf != null) return Ownership(r, catOf(r), null) == SaveOwnership.Player ? SaveOwnership.Player : SaveOwnership.World;
        if (r != e && (IsSteamId(r.OwnerId) || r.BuildingId != 0 || r.IsBlock || (r.IsPlayer && IsSteamId(r.UserId)))) return SaveOwnership.Player;
        return SaveOwnership.World;
    }
}
