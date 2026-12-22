using System.Buffers.Binary;
using System.Numerics;

namespace RustBuild.Save;

// "Regenerate world, keep players": a running server's save merged with a save the same server wrote on a FIRST start of
// the (edited) map. The first start is what makes every monument part (doors, recyclers, vending machines…), spawn
// population (trees, ores, loot, NPCs, animals) and world vehicle; a server that loads a save never makes them again
// (SaveRestore.Load kills the map's own entities and only spawns what the save lists), so a moved / changed monument keeps
// its old parts until the save is rebuilt.
//   kept from the original:  everything players made or own (Ownership.Player: buildings, deployables, sleepers with their
//                            inventories, bags, corpses, owned vehicles, …), the server singletons that hold player state
//                            (teams, clans, time, buried items, …), unowned vehicles of types the map never spawns (bought or
//                            crafted), and whatever the caller asks for (KeepUids, every vehicle);
//   taken from the first start: every other entity (the fresh world), with new ids above every id of the original.
// Kept entities keep their ids, so the server's side databases (sv.files images keyed by entity id, player.* by SteamID)
// stay valid as they are. A kept entity whose parent is not kept (a box on a world train) is unparented in place.
public sealed class SaveRegenOptions
{
    public bool KeepUnspawnedVehicles = true;   // unowned vehicles of kinds the world never spawns (bought / crafted: minicopters, subs…)
    public bool KeepAllVehicles;                // also unowned vehicles of types the world spawns (roadside cars, boats, horses)
    public bool KeepWipeId = true;              // header JSON (wipe id, discovered livestock) from the original, else the fresh one
    public readonly HashSet<ulong> KeepUids = new();   // more original entities to keep (with their children)
    public ulong MinNewUid;                     // new ids go above this too (e.g. the highest entity id in sv.files)
}

public sealed class SaveRegenResult
{
    public byte[] Bytes;
    public readonly int[] Kept = new int[SaveClassify.CategoryCount], Dropped = new int[SaveClassify.CategoryCount], Added = new int[SaveClassify.CategoryCount];
    public readonly List<string> KeptSystem = new(), FreshSystem = new();
    public readonly List<(ulong uid, string path, SaveEntity parent)> Unparented = new();
    public readonly HashSet<ulong> KeptUids = new();
    public int KeptVehicles, KeptPicked, Renumbered;
    public ulong FirstNewUid, LastNewUid;
    public uint Version; public string WipeId;
    public int KeptTotal => Kept.Sum(); public int DroppedTotal => Dropped.Sum(); public int AddedTotal => Added.Sum();
}

public static class SaveRegen
{
    // server singletons that describe the map rather than the players: the first start's copy matches its fresh world
    static readonly string[] MapSingletons = { "deep_sea_manager" };

    static bool IsMapSingleton(string path) => path != null && MapSingletons.Any(s => path.Contains(s, StringComparison.OrdinalIgnoreCase));

    // Root vehicles the world itself places (trains, monument seats, event vehicles): never "bought by a player".
    public static bool WorldOnlyVehicle(string path)
    {
        string p = path?.ToLowerInvariant() ?? "";
        return p == "" || p.Contains("static") || p.Contains("/trains/") || p.Contains("deepsea") || p.Contains("/npc/") || p.Contains("ptboat") || p.Contains("cargo")
            || p.Contains("_spawned") || p.Contains("/props/") || p.Contains("/deployable/") || p.Contains("/seats/") || p.Contains("/ch47/") || p.Contains("bradley")
            || p.Contains("patrol") || p.Contains("/subents/") || p.Contains("rhibaidriver") || p.Contains("/mlrs/") || p.Contains("magnet") || p.Contains("crane");
    }

    // Vehicle kinds the world's spawn populations place (roadside / shore / wild spawns pick randomly between them, so a kind
    // missing from one first start is no sign a player bought it).
    public static bool WorldSpawnedKind(string path)
    {
        string p = path?.ToLowerInvariant() ?? "";
        return p.Contains("/bikes/") || p.Contains("rowboat") || p.Contains("/rhib/") || p.Contains("horse") || p.Contains("snowmobile") || p.Contains("tugboat") || p.Contains("_spawned");
    }

    // Both files must be classified (SavFile.Classify, PrefabPath set). Edits in the original (deleted / changed entities)
    // are taken as they are now.
    public static SaveRegenResult Merge(SavFile orig, SavFile fresh, SaveRegenOptions o)
    {
        o ??= new SaveRegenOptions();
        var r = new SaveRegenResult();
        var keep = new HashSet<SaveEntity>();
        void KeepTree(SaveEntity e) { if (e == null || e.Deleted || !keep.Add(e)) return; foreach (var c in e.Children) KeepTree(c); }

        var freshPrefabs = new HashSet<uint>(fresh.Entities.Where(e => !e.Deleted).Select(e => e.PrefabId));
        var freshSystem = fresh.Entities.Where(e => !e.Deleted && e.Ownership == SaveOwnership.System).ToList();
        var keptSystemPrefabs = new HashSet<uint>();
        foreach (var e in orig.Entities)
        {
            if (e.Deleted) continue;
            if (e.Ownership == SaveOwnership.Player) { KeepTree(e); continue; }
            if (e.Ownership == SaveOwnership.System)
            {
                if (IsMapSingleton(e.Path) && freshSystem.Any(f => f.PrefabId == e.PrefabId)) continue;
                KeepTree(e); keptSystemPrefabs.Add(e.PrefabId); r.KeptSystem.Add(Short(e.Path, e.PrefabId));
                continue;
            }
            if (e.Parent == null && e.ParentUid == 0 && e.Category == SaveCategory.Vehicle && !WorldOnlyVehicle(e.Path)
                && (o.KeepAllVehicles || (o.KeepUnspawnedVehicles && !freshPrefabs.Contains(e.PrefabId) && !WorldSpawnedKind(e.Path))) && !keep.Contains(e))
            { KeepTree(e); r.KeptVehicles++; }
        }
        foreach (var uid in o.KeepUids) if (orig.ByUid(uid) is SaveEntity k && !keep.Contains(k)) { KeepTree(k); r.KeptPicked++; }

        foreach (var e in orig.Entities)
        {
            if (e.Deleted) continue;
            if (keep.Contains(e)) { r.Kept[(int)e.Category]++; r.KeptUids.Add(e.Uid); }
            else r.Dropped[(int)e.Category]++;
        }

        // fresh entities: all but the singletons the original already provides; every id they carry gets a new number
        ulong next = Math.Max(Math.Max(SaveScan.MaxUid(orig), orig.Entities.Count == 0 ? 0 : orig.Entities.Max(e => e.Uid)), o.MinNewUid);
        r.FirstNewUid = next + 1;
        var idMap = new Dictionary<ulong, ulong>();
        var freshBodies = new List<byte[]>();
        foreach (var e in fresh.Entities)
        {
            if (e.Deleted || e.Ownership == SaveOwnership.Player) continue;   // a first start has no players; never copy one
            if (e.Ownership == SaveOwnership.System)
            {
                if (keptSystemPrefabs.Contains(e.PrefabId)) continue;
                r.FreshSystem.Add(Short(e.Path, e.PrefabId));
            }
            var t = PbMessage.Parse(e.Src, e.SrcOff, e.SrcLen, SaveSchema.Entity);
            SaveScan.WalkTree(t, (d, f) =>
            {
                if (f.Wire != Wire.Varint || f.Raw == 0 || d.Cast is not ("NetworkableId" or "ItemId" or "ItemContainerId")) return;
                if (!idMap.TryGetValue(f.Raw, out var n)) idMap[f.Raw] = n = ++next;
                f.SetRaw(n);
            });
            freshBodies.Add(t.ToBytes());
            r.Added[(int)e.Category]++;
        }
        r.LastNewUid = next; r.Renumbered = idMap.Count;

        // header: the original's wipe id / date unless asked otherwise; the version the first-start server writes
        var head = orig.EmptyCopy();
        head.Version = fresh.Version;
        if (!o.KeepWipeId && fresh.HasJson) { head.HasJson = true; head.Json = fresh.Json; }
        r.Version = head.Version; r.WipeId = head.WipeId;

        using var ms = new MemoryStream(orig.Data.Length + fresh.Data.Length);
        ms.Write(head.HeaderBytes());
        var lb = new byte[4];
        void Rec(byte[] body) { BinaryPrimitives.WriteUInt32LittleEndian(lb, (uint)body.Length); ms.Write(lb); ms.Write(body); }
        foreach (var b in freshBodies) Rec(b);
        foreach (var e in orig.Entities)
        {
            if (e.Deleted || !keep.Contains(e)) continue;
            if (e.Parent != null && !keep.Contains(e.Parent))   // (a parent already missing in the original stays as it was)
            {
                r.Unparented.Add((e.Uid, e.Path, e.Parent));
                Rec(Unparent(e));
                continue;
            }
            Rec(e.CurrentBytes());
        }
        r.Bytes = ms.ToArray();
        return r;
    }

    static string Short(string path, uint id) => path == null ? $"prefab {id}" : Path.GetFileNameWithoutExtension(path);

    // The entity's world transform (parent chain, bones ignored) written as its own, parent removed.
    static byte[] Unparent(SaveEntity e)
    {
        var (pos, rot) = WorldXf(e);
        var t = PbMessage.Parse(e.CurrentBytes(), 0, e.CurrentBytes().Length, SaveSchema.Entity);
        t.RemoveAll("parent");
        var be = t.EnsureSub("baseEntity");
        var eu = UnityEuler(rot);
        void Vec(PbMessage m, Vector3 v) { m.SetFloat("x", v.X); m.SetFloat("y", v.Y); m.SetFloat("z", v.Z); }
        Vec(be.EnsureSub("pos"), pos); Vec(be.EnsureSub("rot"), eu);
        return t.ToBytes();
    }

    public static (Vector3 pos, Quaternion rot) WorldXf(SaveEntity e)
    {
        var pos = e.Pos; var rot = UnityQuat(e.Rot);
        int g = 0;
        for (var p = e.Parent; p != null && g++ < 64; p = p.Parent)
        {
            var pr = UnityQuat(p.Rot);
            pos = p.Pos + Vector3.Transform(pos, pr);
            rot = pr * rot;
        }
        return (pos, rot);
    }

    // Unity Quaternion.Euler: Z, then X, then Y (q = qY * qX * qZ), degrees.
    public static Quaternion UnityQuat(Vector3 eu)
    {
        const float d = MathF.PI / 180f;
        var qx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, eu.X * d);
        var qy = Quaternion.CreateFromAxisAngle(Vector3.UnitY, eu.Y * d);
        var qz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, eu.Z * d);
        return qy * qx * qz;
    }

    public static Vector3 UnityEuler(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        float x = q.X, y = q.Y, z = q.Z, w = q.W;
        float r02 = 2 * (x * z + w * y), r12 = 2 * (y * z - w * x), r22 = 1 - 2 * (x * x + y * y);
        float r10 = 2 * (x * y + w * z), r11 = 1 - 2 * (x * x + z * z), r00 = 1 - 2 * (y * y + z * z), r20 = 2 * (x * z - w * y);
        float ex = MathF.Asin(Math.Clamp(-r12, -1f, 1f)), ey, ez;
        if (MathF.Abs(r12) < 0.9999f) { ey = MathF.Atan2(r02, r22); ez = MathF.Atan2(r10, r11); }
        else { ey = MathF.Atan2(-r20, r00); ez = 0; }
        static float Deg(float a) { float v = a * 180f / MathF.PI; v %= 360f; return v < 0 ? v + 360f : v; }
        return new Vector3(Deg(ex), Deg(ey), Deg(ez));
    }

    // ---------------------------------------------------------------- checks (verifier / preview)
    // Problems in a merged file: duplicate ids, children whose parent is missing, kept entities whose bytes changed.
    // Children whose parent was already missing in their source file are not counted.
    public static List<string> Validate(SavFile merged, SavFile orig, SavFile fresh, SaveRegenResult r, int maxReport = 20)
    {
        var bad = new List<string>();
        var seen = new HashSet<ulong>();
        foreach (var e in merged.Entities) if (e.Uid != 0 && !seen.Add(e.Uid)) { if (bad.Count < maxReport) bad.Add($"duplicate entity id {e.Uid}"); }
        int freshOrphans = fresh.Entities.Count(e => !e.Deleted && e.ParentUid != 0 && e.Parent == null), newOrphans = 0;
        foreach (var e in merged.Entities)
        {
            if (e.ParentUid == 0 || e.Parent != null) continue;
            if (e.Uid >= r.FirstNewUid) { if (++newOrphans <= freshOrphans) continue; }
            else if (orig.ByUid(e.Uid) is SaveEntity a && a.ParentUid == e.ParentUid && a.Parent == null) continue;
            if (bad.Count < maxReport) bad.Add($"entity {e.Uid} has a missing parent {e.ParentUid}");
        }
        var unp = new HashSet<ulong>(r.Unparented.Select(u => u.uid));
        foreach (var uid in r.KeptUids)
        {
            var a = orig.ByUid(uid); var b = merged.ByUid(uid);
            if (b == null) { if (bad.Count < maxReport) bad.Add($"kept entity {uid} is missing"); continue; }
            if (!unp.Contains(uid) && !a.CurrentBytes().AsSpan().SequenceEqual(b.OriginalBytes)) { if (bad.Count < maxReport) bad.Add($"kept entity {uid} changed"); }
        }
        return bad;
    }
}
