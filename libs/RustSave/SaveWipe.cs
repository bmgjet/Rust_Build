using System.Numerics;
using System.Text;
using System.Text.Json;

namespace RustBuild.Save;

public readonly record struct SaveWipeProgress(double Fraction, string Stage);

// What the host knows beyond the save: monument areas of the map (for ProtectMonuments).
public sealed class SaveWipeContext
{
    public List<WipeZone> MonumentZones = new();
    public Func<float, float, bool> InsideMonument;   // overrides MonumentZones when set
}

public sealed class SaveWipeEntry
{
    public ulong Uid; public string Prefab = ""; public float X, Y, Z;
    public string Action = "";   // Removed, Items, Changed
    public string Reason = ""; public string Detail = ""; public int Count;
}

public sealed class SaveWipeReport
{
    public bool DryRun; public string Preset = ""; public long Ms; public bool Cancelled;
    public int EntitiesBefore, EntitiesAfter;
    public readonly SortedDictionary<string, (int roots, int total)> Removed = new();
    public readonly SortedDictionary<string, (int stacks, long amount)> Items = new();
    public readonly SortedDictionary<string, int> Changed = new();
    public readonly List<SaveWipeEntry> Entries = new();
    public readonly List<string> Notes = new(), Warnings = new();
    public SaveWipeUndo Undo;   // null for a preview

    public int RemovedEntities => Removed.Values.Sum(v => v.total);
    public long RemovedItems => Items.Values.Sum(v => v.stacks);
    public int ChangedEntities => Changed.Values.Sum();
    public bool Empty => Removed.Count == 0 && Items.Count == 0 && Changed.Count == 0;

    public string Summary() => $"{RemovedEntities} entities removed ({Removed.Values.Sum(v => v.roots)} + their parts), {RemovedItems} item stacks removed or reduced, {ChangedEntities} changes; {EntitiesBefore} → {EntitiesAfter} entities";

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.Append($"Server save wipe{(DryRun ? " (preview)" : "")} — {Preset}\n{Summary()}\n");
        if (Removed.Count > 0) { sb.Append("\nEntities removed (with their parts):\n"); foreach (var kv in Removed) sb.Append($"  {kv.Key}: {kv.Value.roots} ({kv.Value.total})\n"); }
        if (Items.Count > 0) { sb.Append("\nItems removed (stacks / amount):\n"); foreach (var kv in Items) sb.Append($"  {kv.Key}: {kv.Value.stacks} / {kv.Value.amount}\n"); }
        if (Changed.Count > 0) { sb.Append("\nChanged:\n"); foreach (var kv in Changed) sb.Append($"  {kv.Key}: {kv.Value}\n"); }
        foreach (var w in Warnings) sb.Append("\nWarning: ").Append(w);
        foreach (var n in Notes) sb.Append("\nNote: ").Append(n);
        sb.Append("\n\nAction\tReason\tEntity id\tPrefab\tX\tY\tZ\tCount\tDetail\n");
        foreach (var e in Entries) sb.Append($"{e.Action}\t{e.Reason}\t{e.Uid}\t{e.Prefab}\t{e.X:0.#}\t{e.Y:0.#}\t{e.Z:0.#}\t{e.Count}\t{e.Detail}\n");
        return sb.ToString();
    }

    public string ToJson()
    {
        var o = new
        {
            dryRun = DryRun, preset = Preset, ms = Ms, entitiesBefore = EntitiesBefore, entitiesAfter = EntitiesAfter,
            removed = Removed.ToDictionary(k => k.Key, k => new { roots = k.Value.roots, total = k.Value.total }),
            items = Items.ToDictionary(k => k.Key, k => new { stacks = k.Value.stacks, amount = k.Value.amount }),
            changed = Changed, warnings = Warnings, notes = Notes,
            entries = Entries.Select(e => new { action = e.Action, reason = e.Reason, uid = e.Uid, prefab = e.Prefab, x = e.X, y = e.Y, z = e.Z, count = e.Count, detail = e.Detail }),
        };
        return JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true });
    }
}

// Reverses / repeats one applied wipe on the same SavFile (the editor's undo step).
public sealed class SaveWipeUndo
{
    internal SavFile F;
    internal readonly List<(SaveEntity e, byte[] before, byte[] after)> Edits = new();
    internal readonly List<SaveEntity> Deleted = new();
    internal (bool hasJson, string json, bool hasDate, int date) HeadBefore, HeadAfter;
    public IReadOnlyList<SaveEntity> DeletedEntities => Deleted;
    public IEnumerable<SaveEntity> EditedEntities => Edits.Select(x => x.e);

    public void Undo()
    {
        foreach (var e in Deleted) e.Deleted = false;
        for (int i = Edits.Count - 1; i >= 0; i--) Edits[i].e.RestoreBytes(Edits[i].before);
        (F.HasJson, F.Json, F.HasDate, F.Date) = HeadBefore;
        F.Reindex();
    }
    public void Redo()
    {
        foreach (var x in Edits) x.e.RestoreBytes(x.after);
        foreach (var e in Deleted) e.Deleted = true;
        (F.HasJson, F.Json, F.HasDate, F.Date) = HeadAfter;
        F.Reindex();
    }
}

// .sav wipe / reset (UI-independent; the editor and the command line call it). Apply edits the SavFile in place and returns a
// report with an undo; Preview runs the same on a copy. Untouched entities keep their exact bytes.
public static class SaveWipe
{
    public static SaveWipeReport Apply(SavFile f, SaveWipeOptions o, SaveWipeContext ctx = null, IProgress<SaveWipeProgress> progress = null, CancellationToken ct = default)
        => new Wiper(f, o, ctx ?? new SaveWipeContext(), progress, ct, false).Run();

    // Same result as Apply, on a copy of the save (the file is not changed). Entity ids in the report are the file's.
    public static SaveWipeReport Preview(SavFile f, SaveWipeOptions o, SaveWipeContext ctx = null, IProgress<SaveWipeProgress> progress = null, CancellationToken ct = default)
    {
        progress?.Report(new(0, "copying the save"));
        var copy = SavFile.Parse(f.ToBytes());
        copy.PrefabPath = f.PrefabPath; copy.Path = f.Path;
        var r = new Wiper(copy, o, ctx ?? new SaveWipeContext(), progress, ct, true).Run();
        r.Undo = null;
        return r;
    }

    // Load → wipe → save to a new file (command line). prefabPath = the game's prefab id → path lookup (string pool).
    public static SaveWipeReport RunFile(string input, string output, SaveWipeOptions o, Func<uint, string> prefabPath, SaveWipeContext ctx = null, IProgress<SaveWipeProgress> progress = null, CancellationToken ct = default, bool dryRun = false)
    {
        progress?.Report(new(0, "loading " + System.IO.Path.GetFileName(input)));
        var f = SavFile.Load(input);
        f.PrefabPath = prefabPath;
        var r = dryRun ? new Wiper(f, o, ctx ?? new SaveWipeContext(), progress, ct, true).Run() : Apply(f, o, ctx, progress, ct);
        if (!dryRun) { progress?.Report(new(0.98, "saving " + System.IO.Path.GetFileName(output))); f.Save(output); }
        progress?.Report(new(1, "done"));
        return r;
    }

    // "<name>.wiped.sav" next to the original (never the original itself; numbered if it exists).
    public static string DefaultOutputPath(string savPath)
    {
        string dir = System.IO.Path.GetDirectoryName(savPath) ?? "", stem = System.IO.Path.GetFileNameWithoutExtension(savPath);
        var m = System.Text.RegularExpressions.Regex.Match(stem, @"^(.*?)(\.\d+)$");   // keep the .<protocol> part last: map.287.sav → map.wiped.287.sav
        string head = m.Success ? m.Groups[1].Value : stem, tail = m.Success ? m.Groups[2].Value : "";
        head = System.Text.RegularExpressions.Regex.Replace(head, @"\.wiped(\d+)?$", "");
        for (int i = 0; ; i++)
        {
            string p = System.IO.Path.Combine(dir, $"{head}.wiped{(i == 0 ? "" : i.ToString())}{tail}.sav");
            if (!System.IO.File.Exists(p)) return p;
        }
    }

    // Names of the rules the options switch on (empty = nothing to do).
    public static List<string> Rules(SaveWipeOptions o)
    {
        var l = new List<string>();
        foreach (var i in SaveWipeOptions.Describe())
        {
            if (i.Group is SaveWipeOptions.GScope || i.Name is nameof(SaveWipeOptions.Preset) or nameof(SaveWipeOptions.MinWeaponTier) or nameof(SaveWipeOptions.VehicleTypesToRemove) or nameof(SaveWipeOptions.VehicleScope)
                or nameof(SaveWipeOptions.Grade) or nameof(SaveWipeOptions.TeleportX) or nameof(SaveWipeOptions.TeleportY) or nameof(SaveWipeOptions.TeleportZ) or nameof(SaveWipeOptions.ItemWhitelist)) continue;
            var v = i.Prop.GetValue(o);
            bool on = v switch { bool b => b, int n => i.Name == nameof(SaveWipeOptions.ResourcePercent) ? n < 100 : n != 0, System.Collections.ICollection c => c.Count > 0, WipeGradeMode g => g != WipeGradeMode.Keep, WipePlayerHealth h => h != WipePlayerHealth.Keep, _ => false };
            if (on) l.Add(i.Label);
        }
        return l;
    }

    // Monument circles from a map's prefab list (path + position + scale), for hosts without monument bounds (command line).
    public static List<WipeZone> MonumentZonesFromPrefabs(IEnumerable<(string path, float x, float z, float scale)> prefabs)
    {
        var l = new List<WipeZone>();
        foreach (var (path, x, z, scale) in prefabs)
        {
            string p = path?.ToLowerInvariant() ?? "";
            if (!p.Contains("/monument/") || p.Contains("cave")) continue;
            string n = System.IO.Path.GetFileNameWithoutExtension(p);
            float r = n.Contains("launch_site") ? 300 : n.Contains("airfield") || n.Contains("military_base") || n.Contains("arctic_research") ? 220
                : n.Contains("powerplant") || n.Contains("trainyard") || n.Contains("water_treatment") || n.Contains("military_tunnel") || n.Contains("harbor") || n.Contains("excavator") || n.Contains("ferry") || n.Contains("compound") || n.Contains("bandit") || n.Contains("nuclear") ? 160
                : n.Contains("oilrig") ? 90 : n.Contains("lighthouse") || n.Contains("gas_station") || n.Contains("supermarket") || n.Contains("warehouse") || n.Contains("mining_quarry") || n.Contains("satellite") || n.Contains("sphere") ? 60 : 100;
            l.Add(new WipeZone { Name = n, Shape = WipeZoneShape.Circle, X = x, Z = z, Radius = r * Math.Max(0.25f, scale) });
        }
        return l;
    }

    // ---------------------------------------------------------------- entity kinds
    internal enum EK : byte { None, Sleeper, Npc, Block, Bag, Shelter, TC, Turret, Trap, Lock, Corpse, Backpack, Dropped, Vehicle, VehiclePart, Electrical, Vending, Explosive, WorldLoot, Held, System, Deployable, World }

    internal static string VehicleType(string p)
    {
        if (p.Contains("horse")) return "Horse";
        if (p.Contains("modularcar") || p.Contains("sedan")) return "Car";
        if (p.Contains("minicopter")) return "Minicopter";
        if (p.Contains("scraptransport")) return "ScrapHeli";
        if (p.Contains("attackhelicopter")) return "AttackHeli";
        if (p.Contains("submarine")) return "Submarine";
        if (p.Contains("/boats/") || p.Contains("kayak")) return "Boat";
        if (p.Contains("snowmobile")) return "Snowmobile";
        if (p.Contains("/bikes/")) return "Bike";
        if (p.Contains("hot air balloon") || p.Contains("hotairballoon")) return "Balloon";
        if (p.Contains("/trains/")) return "Train";
        if (p.Contains("siegeweapons")) return "Siege";
        return "Other";
    }

    static readonly string[] OvenWords = { "furnace", "refinery", "campfire", "bbq", "fireplace", "hobobarrel", "cauldron", "firepit", "fire pit", "skull_fire" };
    static readonly string[] CraftWords = { "workbench", "researchtable", "research table", "repairbench", "mixingtable", "industrialcrafter", "frankensteintable", "io.table" };
    static readonly string[] FarmWords = { "planter", "plantpot", "composter", "beehive", "chickencoop", "water_catcher", "waterbarrel", "water barrel", "hitchtrough", "fishtrap", "hamster" };
    static readonly string[] DoorWords = { "/door", "door.", "hatch", "gate", "window", "shutter", "embrasure", "ladder", "netting", "fence", "garagedoor", "bars", "shopfront" };
    static readonly string[] DefenceWords = { "barricade", "wall.external", "gates.external", "external.high" };
    static readonly string[] DecorWords = { "light", "lamp", "lantern", "torchholder", "sign", "rug", "chair", "table", "shelves", "shelf", "sofa", "plush", "decor", "xmas", "halloween", "sculpture", "poster", "painting", "frame", "figurine", "trophy", "neon", "canvas", "bed", "mannequin", "jukebox", "boombox", "speaker", "stool", "seat", "candle", "flag", "balloon", "skull", "easel", "pooltable", "dartboard", "slotmachine", "arcade" };

    internal static string DeployKind(SaveEntity e, string p)
    {
        if (DefenceWords.Any(p.Contains)) return "Defences";
        if (e.Has("door") || DoorWords.Any(p.Contains)) return "DoorsWindows";
        if (OvenWords.Any(p.Contains)) return "Ovens";
        if (e.Has("workbench") || e.Has("researchTable") || e.Has("mixingTable") || CraftWords.Any(p.Contains) || p.Contains("cookingworkbench")) return "Crafting";
        if (e.Has("growableEntity") || e.Has("composter") || e.Has("beehive") || e.Has("chickenCoop") || FarmWords.Any(p.Contains)) return "Farming";
        if (e.Has("sign") || e.Has("photoFrame") || e.Has("neonSign") || e.Has("paintableSign") || DecorWords.Any(p.Contains)) return "LightsDecor";
        if (e.Has("storageBox")) return "Storage";
        var it = SaveItemTable.ByShort(SaveItemTable.DeployedBy(p));
        if (it != null && it.Category is ItemCat.Fun or ItemCat.Misc) return "LightsDecor";
        return "Other";
    }

    sealed class Wiper
    {
        readonly SavFile F; readonly SaveWipeOptions O; readonly SaveWipeContext C; readonly IProgress<SaveWipeProgress> P; readonly CancellationToken Ct; readonly bool Dry;
        readonly SaveWipeReport R = new();
        readonly Dictionary<SaveEntity, byte[]> _before = new();
        readonly List<SaveEntity> _deleted = new();
        readonly Dictionary<SaveEntity, EK> _kind = new();
        readonly Dictionary<uint, Vector2> _bcenter = new();
        readonly HashSet<ulong> _keep; readonly HashSet<uint> _keptBuildings = new();
        readonly HashSet<string> _deployKinds, _vehTypes; readonly HashSet<int> _black = new(), _white = new();
        readonly HashSet<MessageDef> _holdsContainer = new();
        (bool, string, bool, int) _head;

        public Wiper(SavFile f, SaveWipeOptions o, SaveWipeContext c, IProgress<SaveWipeProgress> p, CancellationToken ct, bool dry)
        {
            F = f; O = o; C = c; P = p; Ct = ct; Dry = dry;
            _keep = new HashSet<ulong>(o.KeepSteamIds ?? new());
            _deployKinds = new HashSet<string>(o.RemoveDeployables ?? new(), StringComparer.OrdinalIgnoreCase);
            _vehTypes = new HashSet<string>(o.VehicleTypesToRemove ?? new(), StringComparer.OrdinalIgnoreCase);
            foreach (var (list, set) in new[] { (o.ItemBlacklist, _black), (o.ItemWhitelist, _white) })
                foreach (var s in list ?? new())
                    if (int.TryParse(s, out int id)) set.Add(id); else if (SaveItemTable.ByShort(s) is SaveItemInfo i) set.Add(i.Id);
        }

        void Report(double frac, string stage) => P?.Report(new(frac, stage));

        public SaveWipeReport Run()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            R.DryRun = Dry; R.Preset = O.Preset ?? "Custom";
            _head = (F.HasJson, F.Json, F.HasDate, F.Date);
            R.EntitiesBefore = F.Count;
            foreach (var w in O.Validate()) R.Warnings.Add(w);
            if (F.PrefabPath == null) R.Warnings.Add("No prefab names available: entities are recognised by their saved components only.");
            if (O.ProtectMonuments && C.InsideMonument == null && C.MonumentZones.Count == 0) R.Warnings.Add("Leave monuments alone is on but no monument areas are known (open the map first).");
            try
            {
                Report(0.02, "sorting entities");
                F.Classify();
                Prepare();
                Ct.ThrowIfCancellationRequested();
                RemoveEntities();
                Ct.ThrowIfCancellationRequested();
                Items();
                Ct.ThrowIfCancellationRequested();
                Edits();
                Header();
                Report(0.97, "finishing");
                Finish();
            }
            catch (OperationCanceledException)
            {
                Rollback();
                throw;
            }
            R.EntitiesAfter = F.Count;
            if (O.RemoveBlueprints || O.RemovePlayerMade) R.Notes.Add("Learned blueprints are kept by the server in player.blueprints.*.db (not in the .sav); delete that file for a blueprint wipe.");
            if (O.RemoveTeams) R.Notes.Add("Clans are kept in clans.*.db, not in the .sav.");
            R.Ms = sw.ElapsedMilliseconds;
            Report(1, "done");
            return R;
        }

        // ---------------------------------------------------------------- preparation
        void Prepare()
        {
            // buildings: centre of their blocks (a building is inside / outside a zone as a whole)
            var sums = new Dictionary<uint, (Vector2 s, int n)>();
            foreach (var e in F.Entities)
                if (!e.Deleted && e.IsBlock && e.BuildingId != 0 && e.Parent == null)
                { var c = sums.TryGetValue(e.BuildingId, out var v) ? v : default; sums[e.BuildingId] = (c.s + new Vector2(e.Pos.X, e.Pos.Z), c.n + 1); }
            foreach (var kv in sums) _bcenter[kv.Key] = kv.Value.s / kv.Value.n;
            if (_keep.Count > 0)
                foreach (var e in F.Entities)
                {
                    if (e.Deleted || e.BuildingId == 0) continue;
                    if (_keep.Contains(e.OwnerId)) _keptBuildings.Add(e.BuildingId);
                    else if (e.Has("buildingPrivilege") && Safe(() => e.Tree.Sub("buildingPrivilege").All("users").Any(u => _keep.Contains(u.Msg?.GetU64("userid") ?? 0)))) _keptBuildings.Add(e.BuildingId);
                }
            // message types that can hold an ItemContainer below them (not through Item: nested items are walked as items)
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var m in SaveSchema.All)
                {
                    if (_holdsContainer.Contains(m) || m.Name == "ProtoBuf.Item") continue;
                    if (m.ByNum.Values.Any(fd => fd.Kind == K.Msg && fd.Sub != null && (fd.SubName == "ProtoBuf.ItemContainer" || _holdsContainer.Contains(fd.Sub)))) { _holdsContainer.Add(m); changed = true; }
                }
            }
            foreach (var e in F.Entities) if (!e.Deleted) _kind[e] = Kind(e);
        }

        static bool Safe(Func<bool> f) { try { return f(); } catch { return false; } }
        static string P0(SaveEntity e) => e.Path?.ToLowerInvariant() ?? "";

        EK Kind(SaveEntity e)
        {
            string p = P0(e);
            switch (e.Category)
            {
                case SaveCategory.Player: return EK.Sleeper;
                case SaveCategory.Npc when e.IsPlayer: return EK.Npc;
                case SaveCategory.System: return EK.System;
                case SaveCategory.Building: return EK.Block;
                case SaveCategory.HeldItem: return EK.Held;
                case SaveCategory.Corpse: return EK.Corpse;
                case SaveCategory.DroppedItem: return EK.Dropped;
            }
            if (p.Contains("item_drop")) return EK.Backpack;
            if (e.Has("sleepingBag")) return EK.Bag;
            if (e.Has("legacyShelter") || p.Contains("legacy.shelter")) return EK.Shelter;
            if (e.Has("explosive") || e.Has("dudExplosive") || p.Contains("explosive.timed.deployed") || p.Contains("explosive.satchel.deployed") || p.Contains("siegedeployable")) return EK.Explosive;
            var root = e.Root;
            bool underVehicle = root != e && root.Category == SaveCategory.Vehicle;
            if (e.Category == SaveCategory.Vehicle || underVehicle)
            {
                if (root == e && IsVehicleRoot(e, p)) return EK.Vehicle;
                if (underVehicle) return EK.VehiclePart;
            }
            if (e.Has("buildingPrivilege") || e.Has("buildingPrivilegeRetro")) return EK.TC;
            if (e.Has("codeLock") || e.Has("keyLock")) return EK.Lock;
            if (e.Category == SaveCategory.Loot && e.Has("lootContainer") && !p.Contains("supply_drop") && !p.Contains("hackable") && !p.Contains("lockedcrate")) return EK.WorldLoot;
            var item = SaveItemTable.ByShort(SaveItemTable.DeployedBy(p));
            if (p.Contains("autoturret") || p.Contains("flameturret") || p.Contains("guntrap") || p.Contains("shotgun.trap") || p.Contains("sam_site_turret_deployed")) return EK.Turret;
            if (p.Contains("landmine") || p.Contains("beartrap") || p.Contains("spikes.floor") || p.Contains("spikes.trap") || (item != null && item.Category == ItemCat.Traps)) return EK.Trap;
            if (e.Has("vendingMachine") && !e.Has("npcVendingMachine")) return EK.Vending;
            if (e.Category == SaveCategory.Electrical) return EK.Electrical;
            if (e.Category is SaveCategory.Deployable or SaveCategory.Storage or SaveCategory.Other or SaveCategory.Plant) return EK.Deployable;
            return EK.World;
        }

        static readonly string[] NotVehicles = { "static", "/props/", "card table", "cardtable", "sofa", "arcade", "playground", "bench", "/misc/", "seat", "chair", "blackjack", "slotmachine", "mlrs", "/npc/", "/ch47/", "crane" };
        static bool IsVehicleRoot(SaveEntity e, string p)
        {
            if (NotVehicles.Any(p.Contains)) return false;
            return e.Has("baseVehicle") || e.Has("baseBoat") || e.Has("horse") || e.Has("modularCar") || e.Has("baseTrain") || e.Has("miniCopter") || e.Has("hotAirBalloon")
                || e.Has("snowmobile") || e.Has("submarine") || e.Has("bike") || e.Has("motorBoat") || e.Has("attackHeli") || e.Has("diverPropulsionVehicle") || p.Contains("/vehicles/") || p.Contains("hot air balloon");
        }

        EK KindOf(SaveEntity e) => _kind.TryGetValue(e, out var k) ? k : (_kind[e] = Kind(e));

        // A player made / owns it (or it belongs to something that is).
        static bool PlayerMade(SaveEntity e) => e.Ownership == SaveOwnership.Player || e.Root.Ownership == SaveOwnership.Player;

        Vector2 XZ(SaveEntity e)
        {
            var r = e.Root;
            uint b = e.BuildingId != 0 ? e.BuildingId : r.BuildingId;
            if (b != 0 && _bcenter.TryGetValue(b, out var c)) return c;
            return new Vector2(r.Pos.X, r.Pos.Z);
        }

        bool InMonument(Vector2 p) => C.InsideMonument != null ? C.InsideMonument(p.X, p.Y) : C.MonumentZones.Any(z => z.Contains(p.X, p.Y));

        // Outside the chosen area, in a monument (when protected) or belonging to a kept player.
        bool Protected(SaveEntity e)
        {
            if (O.AreaMode != WipeAreaMode.Everywhere || O.ProtectMonuments)
            {
                var p = XZ(e);
                if (O.AreaMode != WipeAreaMode.Everywhere)
                {
                    bool inside = O.Zones.Any(z => z.Contains(p.X, p.Y));
                    if (inside != (O.AreaMode == WipeAreaMode.InsideZones)) return true;
                }
                if (O.ProtectMonuments && InMonument(p)) return true;
            }
            if (_keep.Count == 0) return false;
            var r = e.Root;
            if (_keep.Contains(e.OwnerId) || _keep.Contains(r.OwnerId) || _keep.Contains(e.UserId) || _keep.Contains(r.UserId) || _keep.Contains(e.CorpsePlayerId)) return true;
            if ((e.BuildingId != 0 && _keptBuildings.Contains(e.BuildingId)) || (r.BuildingId != 0 && _keptBuildings.Contains(r.BuildingId))) return true;
            if (e.Has("sleepingBag") && Safe(() => _keep.Contains(e.Tree.Sub("sleepingBag").GetU64("deployerID")))) return true;
            return false;
        }

        // ---------------------------------------------------------------- bookkeeping
        void Touch(SaveEntity e) { if (!_before.ContainsKey(e)) _before[e] = e.CurrentBytes(); }

        static string Short(SaveEntity e) => e.Path != null ? System.IO.Path.GetFileNameWithoutExtension(e.Path) : $"prefab {e.PrefabId}";
        SaveWipeEntry Entry(SaveEntity e, string action, string reason, string detail = "", int count = 1)
        {
            var r = e.Root;
            var x = new SaveWipeEntry { Uid = e.Uid, Prefab = Short(e), X = r.Pos.X, Y = r.Pos.Y, Z = r.Pos.Z, Action = action, Reason = reason, Detail = detail, Count = count };
            R.Entries.Add(x);
            return x;
        }
        void Count(string reason) => R.Changed[reason] = R.Changed.TryGetValue(reason, out var n) ? n + 1 : 1;

        // Entity + children + entities its items point at (held weapons, sub-entities).
        int Kill(SaveEntity e, string reason, bool entry = true)
        {
            if (e.Deleted) return 0;
            var list = F.Delete(e);
            _deleted.AddRange(list);
            int total = list.Count;
            foreach (var x in list)
                foreach (var uid in SaveScan.ItemEntityRefs(x))
                    if (F.ByUid(uid) is SaveEntity h && !h.Deleted) total += Kill(h, reason, false);
            if (entry)
            {
                var c = R.Removed.TryGetValue(reason, out var v) ? v : default;
                R.Removed[reason] = (c.roots + 1, c.total + total);
                Entry(e, "Removed", reason, total > 1 ? $"{total - 1} parts / held items with it" : "", total);
            }
            return total;
        }

        // ---------------------------------------------------------------- 1. entities
        void RemoveEntities()
        {
            var snap = F.Entities.ToList();
            for (int i = 0; i < snap.Count; i++)
            {
                if ((i & 2047) == 0) { Ct.ThrowIfCancellationRequested(); Report(0.05 + 0.35 * i / Math.Max(1, snap.Count), "removing entities"); }
                var e = snap[i];
                if (e.Deleted) continue;
                string why = KillReason(e);
                if (why != null && !Protected(e)) Kill(e, why);
            }
        }

        string KillReason(SaveEntity e)
        {
            var k = KindOf(e);
            string p = P0(e);
            switch (k)
            {
                case EK.Sleeper: return O.RemoveSleepers ? "Sleepers" : null;
                case EK.Held: case EK.System: case EK.Npc: return null;
                case EK.Explosive: if (O.RemoveExplosives) return "Placed explosives"; break;
                case EK.WorldLoot: return O.RemoveWorldLoot ? "World loot" : null;
                case EK.Corpse: return O.RemoveCorpses ? "Corpses" : null;
                case EK.Backpack: return O.RemoveBackpacks ? "Backpacks & item drops" : null;
                case EK.Dropped: return O.RemoveDroppedItems ? "Dropped items" : null;
                case EK.Vehicle:
                    if (O.RemoveVehicles)
                    {
                        string t = VehicleType(p);
                        if ((_vehTypes.Count == 0 || _vehTypes.Contains(t)) && (O.VehicleScope == WipeVehicleScope.All || VehicleOwned(e))) return "Vehicles: " + t;
                    }
                    if (O.RemovePlayerMade && PlayerMade(e)) return "Everything players made";
                    return null;
                case EK.Bag:
                    if (O.RemoveSleepingBags && (PlayerMade(e) || Safe(() => SaveClassify.IsSteamId(e.Tree.Sub("sleepingBag").GetU64("deployerID"))))) return "Sleeping bags & beds";
                    break;
            }
            if (k is EK.VehiclePart) return null;   // goes with its vehicle (bags in campers are handled above)
            if (!PlayerMade(e) || e.Root.Category == SaveCategory.Player) return null;
            if (O.RemovePlayerMade) return "Everything players made";
            if (O.RemoveBuildings && (k == EK.Block || e.BuildingId != 0)) return "Buildings";
            switch (k)
            {
                case EK.Shelter: return O.RemoveShelters ? "Wooden shelters" : null;
                case EK.TC: return O.RemoveToolCupboards ? "Tool cupboards" : null;
                case EK.Turret: return O.RemoveTurrets ? "Turrets" : null;
                case EK.Trap: return O.RemoveTraps ? "Traps" : null;
                case EK.Lock: return O.RemoveLocks ? "Locks" : null;
                case EK.Electrical: return O.RemoveElectrical ? "Electrical" : null;
                case EK.Vending: return _deployKinds.Contains("Storage") ? "Deployables: Storage" : null;
                case EK.Deployable: { string dk = DeployKind(e, p); return _deployKinds.Contains(dk) ? "Deployables: " + dk : null; }
            }
            return null;
        }

        bool VehicleOwned(SaveEntity e)
        {
            if (SaveClassify.IsSteamId(e.OwnerId) || e.Ownership == SaveOwnership.Player) return true;
            if (e.Has("modularCar") && Safe(() => e.Tree.Sub("modularCar").GetBool("hasLock"))) return true;
            foreach (var c in e.Children) if (!c.Deleted && (c.Has("codeLock") || c.Has("keyLock") || SaveClassify.IsSteamId(c.OwnerId))) return true;
            return false;
        }

        // ---------------------------------------------------------------- 2. containers + items
        enum CC { None, Player, Box, Furnace, Locker, Vending, TC, Vehicle, Other }

        CC ContainerClass(SaveEntity e)
        {
            var k = KindOf(e);
            if (k == EK.Sleeper) return CC.Player;
            if (k is EK.Vehicle or EK.VehiclePart) return CC.Vehicle;
            if (k == EK.TC) return CC.TC;
            if (k == EK.Vending) return CC.Vending;
            if (k is EK.Corpse or EK.Backpack or EK.Dropped or EK.WorldLoot or EK.Npc or EK.World or EK.System or EK.Held) return CC.None;
            string p = P0(e);
            if (p.Contains("locker")) return CC.Locker;
            if (k == EK.Deployable) return DeployKind(e, p) switch { "Storage" => CC.Box, "Ovens" => CC.Furnace, _ => CC.Other };
            return CC.Other;
        }

        bool ItemScope(SaveEntity e)
        {
            if (O.ItemScope == WipeItemScope.Everything) return true;
            var k = KindOf(e);
            return k is EK.Sleeper or EK.Corpse or EK.Backpack or EK.Dropped || (k != EK.Npc && PlayerMade(e));
        }

        bool AnyItemRule => O.RemoveExplosives || O.RemoveExplosiveIngredients || O.RemoveGuns || O.RemoveLaunchers || O.RemoveBows || O.RemoveMelee || O.RemoveWeaponMods || O.RemoveAmmo
            || O.RemoveArmor || O.RemoveClothing || O.RemoveResources || O.ResourcePercent < 100 || O.RemoveComponents || O.RemoveTools || O.RemoveMedical || O.RemoveFood
            || O.RemoveConstructionItems || O.RemoveDeployableItems || O.RemoveTrapItems || O.RemoveElectricalItems || O.RemoveMiscItems || O.RemoveBlueprints || O.RemoveDoorKeys || _black.Count > 0;

        // Every ItemContainer of an entity (not those inside items): (field path, container).
        List<(string path, PbMessage c)> Containers(SaveEntity e)
        {
            var l = new List<(string, PbMessage)>();
            void Walk(PbMessage m, string path, int depth)
            {
                if (m == null || depth > 8) return;
                foreach (var f in m.Fields)
                {
                    if (!f.IsMessage || f.Def.Sub == null) continue;
                    if (f.Def.SubName == "ProtoBuf.ItemContainer") { PbMessage c = null; try { c = f.Msg; } catch { } if (c != null) l.Add((path + f.Name, c)); }
                    else if (_holdsContainer.Contains(f.Def.Sub)) { PbMessage s = null; try { s = f.Msg; } catch { } Walk(s, path + f.Name + ".", depth + 1); }
                }
            }
            Walk(e.Tree, "", 0);
            return l;
        }

        bool MayHoldItems(SaveEntity e)
        {
            foreach (var part in e.Parts) if (SaveSchema.Entity.Get(part) is FieldDef d && d.Kind == K.Msg && d.Sub != null && (d.SubName == "ProtoBuf.ItemContainer" || _holdsContainer.Contains(d.Sub))) return true;
            return false;
        }

        void Items()
        {
            bool rules = AnyItemRule;
            bool empty = O.EmptyBoxes || O.EmptyFurnaces || O.EmptyLockers || O.EmptyVending || O.EmptyToolCupboards || O.EmptyVehicleStorage || O.EmptyOtherContainers;
            bool inv = O.ClearInventories || O.ClearClothing;
            if (!rules && !empty && !inv) return;
            var snap = F.Entities.ToList();
            for (int i = 0; i < snap.Count; i++)
            {
                if ((i & 1023) == 0) { Ct.ThrowIfCancellationRequested(); Report(0.4 + 0.45 * i / Math.Max(1, snap.Count), "checking items"); }
                var e = snap[i];
                if (e.Deleted || e.ParseError != null || !MayHoldItems(e) || Protected(e)) continue;
                var cc = ContainerClass(e);
                bool playerMade = PlayerMade(e);
                string emptyWhy = !playerMade && cc != CC.Player ? null : cc switch
                {
                    CC.Box when O.EmptyBoxes => "Emptied: storage boxes", CC.Furnace when O.EmptyFurnaces => "Emptied: furnaces & ovens", CC.Locker when O.EmptyLockers => "Emptied: lockers",
                    CC.Vending when O.EmptyVending => "Emptied: vending machines", CC.TC when O.EmptyToolCupboards => "Emptied: tool cupboards", CC.Vehicle when O.EmptyVehicleStorage => "Emptied: vehicle storage",
                    CC.Other when O.EmptyOtherContainers => "Emptied: other containers", _ => null,
                };
                if (cc == CC.Vehicle && O.EmptyVehicleStorage && emptyWhy == null && (O.VehicleScope == WipeVehicleScope.All || VehicleOwned(e.Root))) emptyWhy = "Emptied: vehicle storage";
                bool scoped = rules && ItemScope(e);
                if (emptyWhy == null && !scoped && !(inv && cc == CC.Player)) continue;
                var touched = new Dictionary<string, (int stacks, long amount)>();
                var removedNames = new Dictionary<string, long>();
                var refs = new List<ulong>();
                byte[] before = null;
                foreach (var (path, cont) in Containers(e))
                {
                    string why = emptyWhy;
                    if (cc == CC.Player)
                    {
                        bool wear = path.EndsWith("invWear");
                        why = (wear ? O.ClearClothing : O.ClearInventories) ? (wear ? "Player clothing" : "Player inventories") : null;
                    }
                    var items = SaveItems.Items(cont);
                    if (items.Count == 0) continue;
                    before ??= e.CurrentBytes();
                    Process(cont, why, scoped, touched, removedNames, refs, 0);
                }
                if (touched.Count == 0) continue;
                if (!_before.ContainsKey(e)) _before[e] = before;
                foreach (var kv in touched)
                {
                    var c = R.Items.TryGetValue(kv.Key, out var v) ? v : default;
                    R.Items[kv.Key] = (c.stacks + kv.Value.stacks, c.amount + kv.Value.amount);
                }
                if (e.Has("baseOven") && touched.Keys.Any(k => k.StartsWith("Emptied"))) e.Tree.Sub("baseOven")?.RemoveAll("cookingItems");
                int stacks = touched.Values.Sum(v => v.stacks);
                Entry(e, "Items", string.Join(", ", touched.Keys), string.Join(", ", removedNames.OrderByDescending(x => x.Value).Take(12).Select(x => $"{x.Key}×{x.Value}")) + (removedNames.Count > 12 ? ", …" : ""), stacks);
                foreach (var uid in refs) if (F.ByUid(uid) is SaveEntity h && !h.Deleted) Kill(h, "Held items of removed items", false);
            }
            int heldGone = _deleted.Count(x => x.Category == SaveCategory.HeldItem);
            if (heldGone > 0) R.Notes.Add($"{heldGone} held-item entities (weapons, tools in hand) went with their items.");
        }

        void Process(PbMessage cont, string emptyWhy, bool rules, Dictionary<string, (int, long)> touched, Dictionary<string, long> names, List<ulong> refs, int depth)
        {
            if (cont == null || depth > 8) return;
            foreach (var it in SaveItems.Items(cont))
            {
                var info = SaveItemTable.ById(it.ItemId);
                string why = emptyWhy;
                bool scale = false;
                if (why == null && rules) why = ItemReason(it, info, out scale);
                if (why == null) { Process(it.Contents, null, rules, touched, names, refs, depth + 1); continue; }
                string nm = info?.Short ?? $"item {it.ItemId}";
                int amt = it.Amount;
                if (scale)
                {
                    int keep = (int)Math.Floor(amt * O.ResourcePercent / 100.0);
                    if (keep >= amt) continue;
                    var t0 = touched.TryGetValue(why, out var v0) ? v0 : default;
                    touched[why] = (t0.Item1 + 1, t0.Item2 + (amt - keep));
                    names[nm] = (names.TryGetValue(nm, out var n0) ? n0 : 0) + (amt - keep);
                    if (keep > 0) { it.Amount = keep; continue; }
                }
                else
                {
                    var t = touched.TryGetValue(why, out var v) ? v : default;
                    touched[why] = (t.Item1 + 1, t.Item2 + amt);
                    names[nm] = (names.TryGetValue(nm, out var n) ? n : 0) + amt;
                }
                SaveScan.WalkTree(it.Msg, (d, f) => { if (f.Raw != 0 && d.Cast == "NetworkableId" && d.Name is "heldEntity" or "subEntity") refs.Add(f.Raw); });
                SaveItems.Remove(it);
            }
        }

        string ItemReason(SaveItem it, SaveItemInfo info, out bool scale)
        {
            scale = false;
            int id = it.ItemId;
            if (_white.Contains(id)) return null;
            if (_black.Contains(id)) return "Always remove";
            if (info == null) return null;
            if (it.IsBlueprint) return O.RemoveBlueprints ? "Blueprint items" : null;
            if (info.Explosive && O.RemoveExplosives) return "Explosives";
            if (info.ExplosiveIngredient && O.RemoveExplosiveIngredients) return "Explosive ingredients";
            if (info.Weapon != WeaponKind.None && (info.Workbench < 0 ? 3 : info.Workbench) >= O.MinWeaponTier)
            {
                switch (info.Weapon)
                {
                    case WeaponKind.Gun when O.RemoveGuns: return "Guns";
                    case WeaponKind.Launcher when O.RemoveLaunchers: return "Launchers & flamethrowers";
                    case WeaponKind.Bow when O.RemoveBows: return "Bows & crossbows";
                    case WeaponKind.Melee when O.RemoveMelee: return "Melee weapons";
                    case WeaponKind.Mod when O.RemoveWeaponMods: return "Weapon attachments";
                }
            }
            if (info.Key && O.RemoveDoorKeys) return "Door keys";
            switch (info.Category)
            {
                case ItemCat.Ammunition when O.RemoveAmmo: return "Ammunition";
                case ItemCat.Attire when O.RemoveClothing: return "All clothing";
                case ItemCat.Attire when info.Armor && O.RemoveArmor: return "Armour";
                case ItemCat.Resources when O.RemoveResources: return "Resources";
                case ItemCat.Resources when O.ResourcePercent < 100: scale = true; return "Resource amount %";
                case ItemCat.Component when O.RemoveComponents: return "Components";
                case ItemCat.Tool when O.RemoveTools: return "Tools";
                case ItemCat.Medical when O.RemoveMedical: return "Medical";
                case ItemCat.Food when O.RemoveFood: return "Food";
                case ItemCat.Construction when O.RemoveConstructionItems: return "Construction items";
                case ItemCat.Items when O.RemoveDeployableItems: return "Deployable items";
                case ItemCat.Traps when O.RemoveTrapItems: return "Trap & turret items";
                case ItemCat.Electrical when O.RemoveElectricalItems: return "Electrical items";
                case ItemCat.Misc or ItemCat.Fun when O.RemoveMiscItems: return "Misc & fun items";
            }
            return null;
        }

        // ---------------------------------------------------------------- 3. other edits
        static readonly float[] GradeHealth = { 10f, 250f, 500f, 1000f, 2000f };
        static readonly string[] GradeNames = { "Twigs", "Wood", "Stone", "Metal", "TopTier" };

        void Edits()
        {
            bool grades = O.GradeMode != WipeGradeMode.Keep, any = grades || O.ResetDecay || O.ClearAuth || O.ClearLockCodes || O.RemoveTeams || O.PlayerHealth != WipePlayerHealth.Keep || O.TeleportSleepers;
            if (!any) return;
            var rnd = new Random(F.Entities.Count);
            int sleeperIx = 0, n = F.Entities.Count, i = 0;
            bool reparented = false;
            foreach (var e in F.Entities.ToList())
            {
                if ((i++ & 2047) == 0) { Ct.ThrowIfCancellationRequested(); Report(0.85 + 0.1 * i / Math.Max(1, n), "changing entities"); }
                if (e.Deleted || e.ParseError != null) continue;
                var k = KindOf(e);
                if (O.RemoveTeams && e.Has("relationshipManager") && e.Tree.Sub("relationshipManager").All("teamList").Any())
                { Touch(e); int t = e.Tree.Sub("relationshipManager").All("teamList").Count(); e.Tree.Sub("relationshipManager").RemoveAll("teamList"); Count("Teams disbanded"); Entry(e, "Changed", "Teams disbanded", $"{t} teams", t); }
                if (Protected(e)) continue;
                bool pm = PlayerMade(e);
                if (k == EK.Sleeper)
                {
                    var bp = e.Tree.Sub("basePlayer");
                    if (O.RemoveTeams && bp != null && (bp.GetU64("currentTeam") != 0 || bp.GetInt("clanId") != 0))
                    { Touch(e); bp.SetU64("currentTeam", 0); bp.SetInt("clanId", 0); Count("Player team / clan cleared"); }
                    if (O.PlayerHealth == WipePlayerHealth.Heal && bp != null)
                    {
                        Touch(e);
                        e.SetHealth(100f);
                        var met = bp.EnsureSub("metabolism");
                        met.SetFloat("health", 100f); met.SetFloat("calories", 500f); met.SetFloat("hydration", 250f); met.SetFloat("oxygen", 1f);
                        foreach (var z in new[] { "poison", "radiation_level", "radiation_poisoning", "bleeding", "wetness", "dirtyness", "pending_health" }) if (met.Get(z) != null) met.SetFloat(z, 0f);
                        int pf = (int)bp.GetInt("playerFlags"); if ((pf & 0x40) != 0) bp.SetInt("playerFlags", pf & ~0x40);
                        Count("Players healed");
                    }
                    if (O.TeleportSleepers)
                    {
                        Touch(e);
                        float a = sleeperIx * 2.39996f, r = 1.5f * MathF.Sqrt(sleeperIx++);
                        if (e.ParentUid != 0) { e.Tree.RemoveAll("parent"); bp?.SetU64("mounted", 0); reparented = true; }
                        e.SetTransform(new Vector3(O.TeleportX + r * MathF.Cos(a), O.TeleportY, O.TeleportZ + r * MathF.Sin(a)), e.Rot);
                        Count("Sleepers moved");
                        Entry(e, "Changed", "Sleepers moved", $"{e.PlayerName} → {O.TeleportX:0},{O.TeleportY:0},{O.TeleportZ:0}");
                    }
                    continue;
                }
                if (!pm) continue;
                if (grades && e.IsBlock)
                {
                    int g = e.Grade, want = (int)O.Grade;
                    int ng = O.GradeMode switch { WipeGradeMode.Set => want, WipeGradeMode.CapAt => Math.Min(g, want), WipeGradeMode.RaiseTo => Math.Max(g, want), _ => g };
                    if (ng != g && g >= 0 && g < 5)
                    {
                        Touch(e);
                        float hp = e.Health;
                        e.SetGrade(ng);
                        if (e.SkinId != 0) e.SetSkin(0);
                        if (!float.IsNaN(hp) && e.Has("baseCombat")) e.SetHealth(MathF.Max(1f, hp * GradeHealth[ng] / GradeHealth[g]));
                        string why = ng < g ? "Blocks downgraded" : "Blocks upgraded";
                        Count(why);
                        if (R.Changed[why] <= 20000) Entry(e, "Changed", why, $"{GradeNames[g]} → {GradeNames[ng]}");
                    }
                }
                if (O.ResetDecay && e.Has("decayEntity") && e.Tree.Sub("decayEntity") is PbMessage de && (de.GetFloat("decayTimer") != 0 || de.GetFloat("upkeepTimer") != 0))
                { Touch(e); de.SetFloat("decayTimer", 0f); de.SetFloat("upkeepTimer", 0f); Count("Decay timers reset"); }
                if (O.ClearAuth)
                {
                    if (e.Has("buildingPrivilege") && e.Tree.Sub("buildingPrivilege") is PbMessage tc && tc.All("users").Any()) { Touch(e); int u = tc.All("users").Count(); tc.RemoveAll("users"); Count("Tool cupboard auth cleared"); Entry(e, "Changed", "Tool cupboard auth cleared", $"{u} players", u); }
                    if (e.Has("autoturret") && e.Tree.Sub("autoturret") is PbMessage at && at.All("users").Any()) { Touch(e); at.RemoveAll("users"); Count("Turret auth cleared"); }
                    if (e.Has("codeLock") && e.Tree.Sub("codeLock") is PbMessage cl && cl.Sub("pv") is PbMessage pv && (pv.All("users").Any() || pv.All("guestUsers").Any()))
                    { Touch(e); pv.RemoveAll("users"); pv.RemoveAll("guestUsers"); cl.SetBool("hasAuth", false); cl.SetBool("hasGuestAuth", false); Count("Code lock auth cleared"); }
                }
                if (O.ClearLockCodes)
                {
                    if (e.Has("codeLock") && e.Tree.Sub("codeLock") is PbMessage cl && (cl.GetBool("hasCode") || cl.Sub("pv")?.GetString("code") != null || (e.Flags & 16) != 0))
                    {
                        Touch(e);
                        if (cl.Sub("pv") is PbMessage pv) { pv.SetString("code", null); pv.SetString("guestCode", null); pv.RemoveAll("users"); pv.RemoveAll("guestUsers"); }
                        cl.SetBool("hasCode", false); cl.SetBool("hasGuestCode", false); cl.SetBool("hasAuth", false); cl.SetBool("hasGuestAuth", false);
                        if ((e.Flags & 16) != 0) e.SetFlags(e.Flags & ~16);
                        Count("Code locks reset");
                    }
                    if (e.Has("keyLock") && e.Tree.Sub("keyLock") is PbMessage kl)
                    {
                        Touch(e);
                        int code; do code = rnd.Next(100000, 999999999); while (code == kl.GetInt("code"));
                        kl.SetInt("code", code);
                        if ((e.Flags & 16) != 0) e.SetFlags(e.Flags & ~16);
                        Count("Key locks re-keyed");
                    }
                }
            }
            if (reparented) F.Reindex();
        }

        void Header()
        {
            if (O.NewWipeId)
            {
                string id = Guid.NewGuid().ToString("N");
                System.Text.Json.Nodes.JsonObject j = null;
                try { j = F.HasJson && !string.IsNullOrEmpty(F.Json) ? System.Text.Json.Nodes.JsonNode.Parse(F.Json) as System.Text.Json.Nodes.JsonObject : null; } catch { }
                j ??= new System.Text.Json.Nodes.JsonObject();
                string old = j["WipeId"]?.ToString();
                j["WipeId"] = id;
                F.Json = j.ToJsonString(); F.HasJson = true;
                Count("New wipe id");
                R.Notes.Add($"Wipe id {old ?? "(none)"} → {id}");
            }
            if (O.ResetSaveDate)
            {
                F.Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(); F.HasDate = true;
                Count("Wipe date reset");
            }
        }

        void Finish()
        {
            var u = new SaveWipeUndo { F = F, HeadBefore = _head, HeadAfter = (F.HasJson, F.Json, F.HasDate, F.Date) };
            foreach (var kv in _before)
            {
                var e = kv.Key;
                e.CleanIfUnchanged();
                e.RefreshSummary();
                var after = e.CurrentBytes();
                if (after.AsSpan().SequenceEqual(kv.Value)) continue;
                u.Edits.Add((e, kv.Value, after));
            }
            u.Deleted.AddRange(_deleted);
            R.Undo = u;
        }

        void Rollback()
        {
            foreach (var e in _deleted) e.Deleted = false;
            foreach (var kv in _before) kv.Key.RestoreBytes(kv.Value);
            (F.HasJson, F.Json, F.HasDate, F.Date) = _head;
            F.Reindex();
            R.Cancelled = true;
        }
    }
}
