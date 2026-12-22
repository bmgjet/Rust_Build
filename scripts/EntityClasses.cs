using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Node = Godot.Node;

namespace RustBuild;

// Compatible map editors decide what a prefab "is" from the script classes on its root GameObject (ProcessedPrefab.Process):
// LootContainer (+ subclasses) → loot preset, NPCVendingMachine (+ InvisibleVendingMachine) → vending preset,
// BaseVehicle subclasses with a Rigidbody → vehicle (saved in vehiclespawnpoints, not in world prefabs).
// The class sets below are exactly the classes the standard map editor defines (a Rust class missing there binds to
// nothing in that editor, so it is not a loot container / vehicle there either).
public partial class Main
{
    static readonly HashSet<string> LootClasses = new() { "LootContainer", "FreeableLootContainer", "HackableLockedCrate", "LockedByEntCrate", "LootContainerAchievement", "NaturalBeehive", "Stocking", "SupplyDrop", "TimedUnlootableCrate", "VisualStorageContainer", "WhitelistLootContainer" };
    static readonly HashSet<string> VendingClasses = new() { "NPCVendingMachine", "InvisibleVendingMachine" };
    static readonly HashSet<string> VehicleClasses = new() { "BaseVehicle", "BaseArcadeMachine", "BaseBoat", "BaseCar", "BaseCardGameEntity", "BaseHelicopter", "BaseHelicopterVehicle", "BaseModularVehicle", "BaseRidableAnimal", "BaseSiegeWeapon", "BaseSubmarine", "BaseVehicleModule", "BasicCar", "Bike", "CH47Helicopter", "GroundVehicle", "Kayak", "MagnetCrane", "Minicopter", "MiniCopter", "ModularCar", "MotorRowboat", "Parachute", "PlayerHelicopter", "RHIB", "ScrapTransportHelicopter", "Sled", "Snowmobile", "TrainCar", "TrainCarUnloadable", "TrainEngine", "Tugboat", "VehicleModuleSeating", "AttackHelicopter" };

    const string NpcSpawnerPath = "assets/prefabs/npc/scientist/scientistspawn.prefab";
    readonly Dictionary<string, int> _entKindCache = new();   // path → 0 none, 1 loot, 2 vending, 3 vehicle

    static List<string> RootScriptClasses(GameObject go, out bool rigidbody)
    {
        var l = new List<string>(); rigidbody = false;
        if (go == null) return l;
        go.EnsureLinks();
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c)) continue;
            if (c.type == ClassIDType.Rigidbody) rigidbody = true;
            if (c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName != null) l.Add(ms.m_ClassName);
        }
        return l;
    }

    // 1 = loot container, 2 = NPC vending machine, 3 = vehicle (BaseVehicle with a rigidbody), 0 = other.
    int EntKind(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return 0;
        if (_entKindCache.TryGetValue(path, out var k)) return k;
        k = 0;
        try
        {
            var cls = RootScriptClasses(ResolveDataGo(path), out bool rb);
            if (cls.Any(LootClasses.Contains)) k = 1;
            else if (cls.Any(VendingClasses.Contains)) k = 2;
            else if (rb && cls.Any(VehicleClasses.Contains)) k = 3;
        }
        catch (System.Exception ex) { GD.PrintErr($"[ent] class read failed {path}: {ex.Message}"); }
        _entKindCache[path] = k;
        return k;
    }
    bool IsLootPath(string p) => EntKind(p) == 1;
    bool IsVendingPath(string p) => EntKind(p) == 2;



}
