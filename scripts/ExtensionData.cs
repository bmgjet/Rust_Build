using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using RustBuild.MapIO;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// The server extension reads ONLY the protected data block when a map has one (NPC patrols, protect option, inherited): the
// map's older extension data (IO wires, vending / loot profiles, NPC spawners, vehicle spawns, cargo path, APC paths) is then
// ignored. On save such maps get that data in the block too, in the extension's own format:
//   entities           IO entities with wires / settings, vending machines and loot containers with a profile become entity
//                      records (Prefab, Data IOEntity / NPCVendingMachine / LootContainer / settings) and leave the saved prefab
//                      list (the extension spawns them; else they would exist twice); NPC spawners → NPCSpawner records,
//                      vehicle spawns → Prefab records that respawn. From the extension's 2.0.10: a SAM site's / computer
//                      station's Static flag ("SamSite" / "ComputerStation" data), the door a door controller names
//                      ("DoorManipulator".Door, kept from another editor's map), and "AIZone": 0 on plain NPC spawners (the
//                      extension makes an AI zone round each such scientist spawner itself and sleeps its NPC while no
//                      player is within 100 m; NPC patrols get a zone of their own, NpcPatrolsExtension.cs). From the
//                      extension's 2.0.11: an NPC spawn point's Health, DamageScale, AimConeScale and CorpseLoot (a loot
//                      profile of the map its corpse is filled from), only the ones it sets. A map whose NPC spawn points
//                      use them gets the block on save (NpcSettingsBeforeWrite): the older data has no such fields.
//   ServerPaths        cargo path → first ocean patrol, APC paths → APC networks (interest nodes, links).
//   lootprofiles / vendingprofiles   the profiles the map's containers name.
//   crate events       (CrateEvent.cs) → the extension's CH47 landing zones (its 2.0.8): the hackable crate becomes an entity
//                      record that respawns, a "CH47LandingZone" record at the landing point names it (Crates, Scientists =
//                      the event's scientists, FlyInDistance = the length of the flight path). The extension flies its own
//                      straight approach; the path, hack time and flight height stay Rust Build data for the server plugin.
//                      Block "rustbuild.ch47" (a block name: readable in a locked map too) tells the plugin the zones are in
//                      the file, so it leaves the events to an extension that runs them and no second CH47 comes.
//   signs, building skins, cargo stops   only when the map says the extension runs everything it can (ExtensionRuns.cs).
//   rustbuild          marker block: what was added (the server plugin sees the block is complete). Opening the map takes it
//                      all back out and puts the prefabs back at their places, so the editor (and the older data, written as
//                      before) sees the map exactly as it was saved.
public partial class Main
{
    const string ExtensionDataBlock = "rustbuild", ExtensionDataCh47Block = "rustbuild.ch47", ExtensionDataRunsBlock = "rustbuild.ext";
    readonly HashSet<int> _extensionDataDrop = new();   // indices into the save's prefab list kept out of the file (entity records)
    public string ExtensionDataLastInfo = "";

    sealed class ExtensionMark
    {
        public int v { get; set; } = 1;
        public List<ExtensionEntity> ents { get; set; } = new();
        public List<uint> recs { get; set; } = new();
        public List<string> loot { get; set; } = new();
        public List<string> vend { get; set; } = new();
        public List<string> add { get; set; } = new();
        public int ocean { get; set; } = -1;
        public int apc { get; set; } = -1;
        public int apcN { get; set; }
        public int n { get; set; } = -1;   // prefabs in the file (prefabs go back only into that list)
        public int ch47 { get; set; }   // crate events written as CH47 landing zone records
        public bool all { get; set; }   // "the server extension runs everything it can" (ExtensionRuns.cs)
        public int cargo { get; set; } = -1;   // cargo stops added to ServerPaths: first index, count
        public int cargoN { get; set; }
    }
    [ProtoBuf.ProtoContract] public sealed class ExtensionNamed { [ProtoBuf.ProtoMember(1)] public string Filename; }   // any profile: only its name
    sealed class ExtensionEntity { public uint u { get; set; } public int i { get; set; } public string c { get; set; } }

    static readonly string[] ExtensionDataNpcPrefabs = {
        "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_roam.prefab",
        "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_peacekeeper.prefab",
        "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_heavy.prefab",
        "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_junkpile_pistol.prefab",
        "assets/rust.ai/agents/npcplayer/humannpc/banditguard/npc_bandit_guard.prefab",
        "assets/prefabs/npc/scarecrow/scarecrow.prefab",
        "assets/prefabs/npc/scarecrow/scarecrow.prefab" };

    static float ExtensionDataF(XElement e, string n) => float.TryParse(e?.Element(n)?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0f;
    static int X32I(XElement e, string n) => int.TryParse(e?.Element(n)?.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
    static bool ExtensionDataB(XElement e, string n) => string.Equals(e?.Element(n)?.Value?.Trim(), "true", System.StringComparison.OrdinalIgnoreCase);
    static VectorData ExtensionDataV(XElement e) => new VectorData(ExtensionDataF(e, "x"), ExtensionDataF(e, "y"), ExtensionDataF(e, "z"));
    static JsonObject ExtensionDataJ(VectorData v) => NpxVec(v.x, v.y, v.z);
    static bool ExtensionDataNil(XElement e) => e == null || e.Attributes().Any(a => a.Name.LocalName == "nil" && a.Value == "true");
    // "path|x|y|z" (IOEntityRec.door)
    static bool ExtensionDataDoor(string s, out string path, out VectorData pos)
    {
        path = null; pos = null;
        var a = (s ?? "").Split('|');
        var ci = System.Globalization.CultureInfo.InvariantCulture; var fl = System.Globalization.NumberStyles.Float;
        if (a.Length != 4 || a[0].Length == 0 || !float.TryParse(a[1], fl, ci, out float x) || !float.TryParse(a[2], fl, ci, out float y) || !float.TryParse(a[3], fl, ci, out float z)) return false;
        path = a[0]; pos = new VectorData(x, y, z);
        return true;
    }

    // Hook (PdWriteBlob, first): NPC spawn points with NPC settings (health, damage, aim, corpse loot) need the block: the
    // server reads them only from its NPCSpawner records. Like NPC patrols and AI zones the block is made unprotected
    // (protected when File ▸ Map Password… protects prefab and entity data); custom topology stays where it is.
    void NpcSettingsBeforeWrite()
    {
        if (_pd != null || _pdCreate || !_npc.Any(s => s.HasCombat)) return;
        _pdCreate = true;
        foreach (var c in _customTopo) if (c?.name != null) _pdTopoPlain.Add(c.name);
        GD.Print("[npc] the map gets a prefab / entity data block for its NPC spawner settings");
    }

    // Hook (PdWriteBlob, before Build): the blocks written to the file (plain = the editor's own copy, left unchanged).
    List<ProtectedEntry> ExtensionDataFill(List<ProtectedEntry> plain, List<MapData> maps, List<PrefabData> prefabs)
    {
        _extensionDataDrop.Clear();
        var file = plain.Where(e => e.name != ExtensionDataBlock && e.name != ExtensionDataCh47Block && e.name != ExtensionDataRunsBlock).Select(e => new ProtectedEntry { name = e.name, data = e.data }).ToList();
        int count = prefabs.Count;
        XElement Blob(string id)
        {
            foreach (var m in maps)
                if (m?.data != null && BlobCrypto.DecryptName(m.name, count) == id)
                    try { return XDocument.Parse(System.Text.Encoding.UTF8.GetString(m.data).TrimStart('﻿')).Root; } catch { }
            return null;
        }
        byte[] Get(string n) => file.LastOrDefault(e => e.name == n)?.data;
        var mark = new ExtensionMark();
        JsonArray ents; bool wrapped = false;
        try { ents = Get(ProtectedData.Entities) is byte[] eb ? PdJsonArray(eb, out wrapped) ?? new JsonArray() : new JsonArray(); }
        catch (System.Exception ex) { GD.PrintErr($"[extdata] entity list unreadable ({ex.Message}): extension data not added"); return file; }
        var used = new HashSet<uint>(); NpxCollectIds(ents, used);
        uint nextId = System.Math.Max(5000u, used.Count == 0 ? 0u : used.Max() + 1u);
        uint NewId() { while (used.Contains(nextId) || nextId == 0) nextId++; used.Add(nextId); return nextId; }
        var keep = new HashSet<int>();   // prefabs with a worldPrefabs record stay prefabs
        try { if (Get(ProtectedData.WorldPrefabs) is byte[] wb) foreach (var n in PdJsonArray(wb, out _)) if (n is JsonObject o) keep.Add((int)PdNum(PdProp(o, "Index"), -1)); } catch { }

        var byId = new Dictionary<uint, List<int>>();
        for (int i = 0; i < count; i++) { if (!byId.TryGetValue(prefabs[i].id, out var l)) byId[prefabs[i].id] = l = new(); l.Add(i); }
        int Find(string path, VectorData p)
        {
            uint id = string.IsNullOrEmpty(path) ? 0u : pool.TryGetId(path) ?? 0u;
            if (id == 0 || !byId.TryGetValue(id, out var l)) return -1;
            int best = -1; float bd = 0.05f * 0.05f;
            foreach (int i in l) { var q = prefabs[i].position; float d = (q.x - p.x) * (q.x - p.x) + (q.y - p.y) * (q.y - p.y) + (q.z - p.z) * (q.z - p.z); if (d <= bd) { bd = d; best = i; } }
            return best;
        }
        var moved = new SortedDictionary<int, JsonObject>();   // prefab index → Data
        var uid = new Dictionary<int, uint>();
        JsonObject DataOf(int i) { if (!moved.TryGetValue(i, out var d)) { moved[i] = d = new JsonObject(); uid[i] = NewId(); } return d; }

        // IO entities: wires (outputs → the target's record id) and settings
        var io = Blob("ioentitydata")?.Element("entities")?.Elements("SerializedIOEntity").ToList() ?? new List<XElement>();
        var ioIdx = new List<int>();
        foreach (var e in io)
        {
            int i = Find(e.Element("fullPath")?.Value, ExtensionDataV(e.Element("position")));
            ioIdx.Add(i);
            if (i < 0 || keep.Contains(i)) continue;
            if (PaintableInfo(e.Element("fullPath")?.Value) != null && !(e.Element("outputs")?.Elements().Any(c => !ExtensionDataNil(c)) ?? false) && !(e.Element("inputs")?.Elements().Any(c => !ExtensionDataNil(c)) ?? false)) { ioIdx[^1] = -1; continue; }   // sign47: an unwired sign stays a prefab (its picture is RustBuild data)
            // a computer station has an IO record as soon as it was selected: without camera bookmarks or a Static setting it stays a prefab
            if ((e.Element("fullPath")?.Value ?? "").Contains("computerstation", System.StringComparison.OrdinalIgnoreCase) && e.Element("rbStatic") == null && IoBookmarksClean(e.Element("rbBookmarks")?.Value).Length == 0) { ioIdx[^1] = -1; continue; }
            DataOf(i);
            foreach (var c in e.Element("outputs")?.Elements() ?? Enumerable.Empty<XElement>())
                if (!ExtensionDataNil(c)) { int t = Find(c.Element("fullPath")?.Value, ExtensionDataV(c.Element("position"))); if (t >= 0 && !keep.Contains(t)) DataOf(t); }
        }
        int wires = 0;
        for (int k = 0; k < io.Count; k++)
        {
            int i = ioIdx[k]; if (i < 0 || !moved.TryGetValue(i, out var d)) continue;
            var e = io[k]; string path = (e.Element("fullPath")?.Value ?? "").ToLowerInvariant();
            var outs = new JsonArray(); bool any = false;
            foreach (var c in e.Element("outputs")?.Elements() ?? Enumerable.Empty<XElement>())
            {
                int t = ExtensionDataNil(c) ? -1 : Find(c.Element("fullPath")?.Value, ExtensionDataV(c.Element("position")));
                if (t < 0 || !uid.ContainsKey(t)) { outs.Add(null); continue; }
                outs.Add(new JsonObject { ["ConnectedEntity"] = uid[t], ["ConnectedSlot"] = X32I(c, "connectedTo"), ["Type"] = X32I(c, "type"), ["WireColor"] = 0 });
                any = true; wires++;
            }
            if (any) d["IOEntity"] = new JsonObject { ["Outputs"] = outs };
            float timer = ExtensionDataF(e, "timerLength"); int freq = X32I(e, "frequency");
            if (path.Contains("cardreader")) { int lv = System.Math.Clamp(X32I(e, "accessLevel"), 0, 2); d["CardReader"] = new JsonObject { ["Level"] = lv, ["AccessLevel"] = lv + 1, ["Duration"] = timer }; }   // Level 0-based, AccessLevel Rust's 1..3 (the extension prefers it; CardReaderLevels.cs)
            else if (path.Contains("pressbutton") || path.EndsWith("/button.prefab"))
            {
                float ppt = ExtensionDataF(e, "rbPressPowerTime"); int ppa = X32I(e, "rbPressPowerAmount");
                if (timer > 0 || ppt > 0 || ppa > 0) d["PressButton"] = new JsonObject { ["PressDuration"] = timer, ["PressPowerTime"] = ppt, ["PressPowerAmount"] = ppa };   // 0 = the game's value
            }
            else if (path.Contains("timerswitch")) d["TimerSwitch"] = new JsonObject { ["TimerLength"] = timer };
            if (path.Contains("rfbroadcaster")) d["RFBroadcaster"] = new JsonObject { ["Frequency"] = freq };
            if (path.Contains("rfreceiver")) d["RFReceiver"] = new JsonObject { ["Frequency"] = freq };
            if (path.Contains("branch") && X32I(e, "branchAmount") > 0) d["ElectricalBranch"] = new JsonObject { ["BranchAmount"] = X32I(e, "branchAmount") };
            if (path.Contains("counter") && X32I(e, "targetCounterNumber") > 0) d["PowerCounter"] = new JsonObject { ["Target"] = X32I(e, "targetCounterNumber"), ["Passthrough"] = ExtensionDataB(e, "counterPassthrough") };
            if (!string.IsNullOrEmpty(e.Element("rcIdentifier")?.Value)) d["CCTV_RC"] = new JsonObject { ["Identifier"] = e.Element("rcIdentifier").Value };
            // static (the extension's 2.0.10): a SAM site of the IO data is static unless switched off (as the plugin and the older
            // data's extension always made them); a computer station only when the map says so (no value = the prefab's own)
            bool hasStatic = e.Element("rbStatic") != null, isStatic = ExtensionDataB(e, "rbStatic");
            if (path.Contains("sam_site") || path.Contains("sam_static") || path.Contains("samsite")) d["SamSite"] = new JsonObject { ["Static"] = !hasStatic || isStatic };
            string marks = IoBookmarksClean(e.Element("rbBookmarks")?.Value);
            if (marks.Length > 0 || (hasStatic && path.Contains("computerstation")))
            {
                var cs = new JsonObject();
                if (marks.Length > 0) cs["Bookmarks"] = new JsonArray(marks.Split(',').Select(m => (JsonNode)JsonValue.Create(m)).ToArray());   // camera ids the station starts with (the extension's 2.0.8)
                if (hasStatic && path.Contains("computerstation")) cs["Static"] = isStatic;
                d["ComputerStation"] = cs;
            }
            if (!string.IsNullOrEmpty(e.Element("phoneName")?.Value)) d["Telephone"] = new JsonObject { ["PhoneName"] = e.Element("phoneName").Value };
            if (path.Contains("elevator") && X32I(e, "floors") > 1) d["Elevator"] = new JsonObject { ["Floors"] = X32I(e, "floors") };
            if ((path.Contains("doormanipulator") || path.Contains("doorcontroller")) && X32I(e, "doorEffect") >= 0 && e.Element("doorEffect") != null)
            {
                var dm = new JsonObject { ["Action"] = X32I(e, "doorEffect") };
                // the door another editor's record named (ExtensionDataRecover keeps it): still next to the controller → it is a record
                // again and named by its id (the extension's 2.0.10; without it the nearest door within 1 m is taken)
                if (ExtensionDataDoor(e.Element("rbDoor")?.Value, out string dp, out VectorData dv) && NpxLen(dv, ExtensionDataV(e.Element("position"))) <= 4f)
                {
                    int t = Find(dp, dv);
                    if (t >= 0 && !keep.Contains(t)) { DataOf(t); dm["Door"] = uid[t]; }
                }
                d["DoorManipulator"] = dm;
            }
            if (path.Contains("autoturret") || path.Contains("sentry") || path.Contains("turret"))
                d["AutoTurret"] = new JsonObject { ["WeaponShortname"] = e.Element("autoTurretWeapon")?.Value ?? "", ["UnlimitedAmmo"] = ExtensionDataB(e, "unlimitedAmmo"), ["PeaceKeeper"] = ExtensionDataB(e, "peaceKeeper") };
        }

        // vending machines / loot containers that name a profile (category ":::profile")
        var vend = Blob("vendingdata")?.Element("entities")?.Elements("VendingContainerData").ToList() ?? new List<XElement>();
        var loot = Blob("lootcontainerdata")?.Element("entities")?.Elements("LootableContainerData").ToList() ?? new List<XElement>();
        var vendNames = new HashSet<string>(vend.Select(x => x.Element("filename")?.Value ?? ""), System.StringComparer.OrdinalIgnoreCase);
        var lootNames = new HashSet<string>(loot.Select(x => x.Element("filename")?.Value ?? ""), System.StringComparer.OrdinalIgnoreCase);
        int nVend = 0, nLoot = 0;
        for (int i = 0; i < count; i++)
        {
            var a = (prefabs[i].category ?? "").Split(':');
            if (a.Length < 4 || a[3].Length == 0 || keep.Contains(i)) continue;
            string tag = a[3], path = (pool.TryGet(prefabs[i].id) ?? "").ToLowerInvariant();
            if (vendNames.Contains(tag) && path.Contains("vending")) { DataOf(i)["NPCVendingMachine"] = new JsonObject { ["VendingProfile"] = tag }; nVend++; }
            else if (lootNames.Contains(tag) && !path.Contains("vending")) { var d = DataOf(i); d["LootContainer"] = new JsonObject { ["LootProfile"] = tag }; d["BaseCombatEntity"] = new JsonObject { ["Indestructible"] = false, ["RespawnDelayMin"] = LootRespawnExtResp(prefabs[i], false), ["RespawnDelayMax"] = LootRespawnExtResp(prefabs[i], true) }; nLoot++; }   // LootRespawn.cs: respawn timer
        }

        // signs with still pictures, building blocks with a skin (ExtensionRuns.cs)
        var runs = new List<string>(); int nSign = 0, nBlock = 0;
        if (_extensionRuns)
        {
            nSign = ExtensionRunsSigns((path, pos) => { int i = Find(path, pos); return i < 0 || keep.Contains(i) ? null : DataOf(i); });
            nBlock = ExtensionRunsBlocks((path, pos) => { int i = Find(path, pos); return i < 0 || keep.Contains(i) ? null : DataOf(i); });
            if (nSign > 0) runs.Add("signs");
            if (nBlock > 0) runs.Add("blocks");
        }

        // crate events: the crate becomes a record that respawns (a little before the plugin's own respawn, so a server with an
        // older extension and the plugin gets one crate: the plugin takes the one that is there)
        var zones = new List<(int i, CrateEv e, VectorData land)>();
        foreach (var e in CevLive.ToList())
        {
            if (!e.Cfg.Enabled || !InstAlive(e.Crate) || e.Pv?.Data?.nodes == null || CevLand(e) is not VectorData land) continue;
            var pd = ExtSavedPd(e.Crate);
            int i = pd == null ? -1 : prefabs.IndexOf(pd);
            if (i < 0 && pd != null) i = Find(InstPath(e.Crate), pd.position);
            if (i < 0 || keep.Contains(i)) continue;
            float resp = Mathf.Max(30f, Mathf.Max(1f, e.Cfg.Respawn) * 60f - 10f);
            DataOf(i)["BaseCombatEntity"] = new JsonObject { ["Indestructible"] = false, ["RespawnDelayMin"] = resp, ["RespawnDelayMax"] = resp };
            zones.Add((i, e, land));
        }

        foreach (var kv in moved)
        {
            var p = prefabs[kv.Key];
            ents.Add(new JsonObject
            {
                ["Type"] = "Prefab", ["UniqueId"] = uid[kv.Key], ["PrefabID"] = p.id, ["Category"] = "Decor",
                ["Position"] = ExtensionDataJ(p.position), ["Rotation"] = ExtensionDataJ(p.rotation), ["Scale"] = ExtensionDataJ(p.scale ?? new VectorData(1, 1, 1)), ["Data"] = kv.Value,
            });
            mark.ents.Add(new ExtensionEntity { u = uid[kv.Key], i = kv.Key, c = p.category });
            _extensionDataDrop.Add(kv.Key);
        }
        // CH47 landing zones of the crate events: records only
        int nZone = 0;
        foreach (var (i, e, land) in zones)
        {
            // coordinates as the crate event's own data keeps them (4 decimals), so saving the reopened map gives the same record
            float R4(float v) => float.Parse(F(v), System.Globalization.CultureInfo.InvariantCulture);
            VectorData V4(VectorData v) => new VectorData(R4(v.x), R4(v.y), R4(v.z));
            uint u = NewId(); var nodes = e.Pv.Data.nodes.Select(V4).ToArray(); float fly = 0f;
            var land4 = V4(land);
            for (int k = 1; k < nodes.Length; k++) fly += NpxLen(nodes[k - 1], nodes[k]);
            if (nodes.Length > 0) fly += NpxLen(nodes[^1], land4);
            ents.Add(new JsonObject
            {
                ["Type"] = "CH47LandingZone", ["UniqueId"] = u, ["Position"] = ExtensionDataJ(land4), ["Rotation"] = NpxVec(0, 0, 0), ["Scale"] = NpxVec(1, 1, 1),
                ["Crates"] = new JsonArray(JsonValue.Create(uid[i])), ["Alarms"] = new JsonArray(), ["Scientists"] = Mathf.Clamp(e.Cfg.Npcs, 1, 11), ["FlyInDistance"] = Mathf.Clamp(fly, 150f, 2000f),
                ["Data"] = new JsonObject(),
            });
            mark.recs.Add(u); nZone++;
        }
        mark.ch47 = nZone;
        // NPC spawners and vehicle spawns: records only (they are no prefabs)
        int nNpc = 0, nVeh = 0;
        foreach (var s in Blob("npcspawnpoints")?.Element("npcSpawners")?.Elements("SerializedNPCSpawner") ?? Enumerable.Empty<XElement>())
        {
            uint u = NewId(); int t = Mathf.Clamp(X32I(s, "npcType"), 0, ExtensionDataNpcPrefabs.Length - 1);
            ents.Add(new JsonObject
            {
                ["Type"] = "NPCSpawner", ["UniqueId"] = u, ["Position"] = ExtensionDataJ(ExtensionDataV(s.Element("position"))), ["Rotation"] = NpxVec(0, 0, 0), ["Scale"] = NpxVec(1, 1, 1),
                ["Prefab"] = ExtensionDataNpcPrefabs[t], ["RespawnDelayMin"] = X32I(s, "respawnMin"), ["RespawnDelayMax"] = System.Math.Max(X32I(s, "respawnMin"), X32I(s, "respawnMax")),
                ["InitialSpawn"] = true, ["OneTimeSpawn"] = false, ["WalkPathEntity"] = 0, ["WalkPathSpline"] = -1, ["Loadouts"] = new JsonArray(), ["AIZone"] = AzZoneFor(ExtensionDataV(s.Element("position"))), ["Data"] = new JsonObject(),   // AiZones.cs: the zone it stands in, when that zone takes its spawners
            });
            // NPC settings (the extension's 2.0.11): only the ones the spawn point sets
            var rec = (JsonObject)ents[^1];
            float hp = ExtensionDataF(s, "rbHealth"), dmg = ExtensionDataF(s, "rbDamageScale"), aim = ExtensionDataF(s, "rbAimCone"); string corpse = s.Element("rbCorpseLoot")?.Value?.Trim();
            if (hp > 0f) rec["Health"] = hp;
            if (dmg > 0f && dmg != 1f) rec["DamageScale"] = dmg;
            if (aim > 0f) rec["AimConeScale"] = aim;
            if (!string.IsNullOrEmpty(corpse)) rec["CorpseLoot"] = corpse;
            mark.recs.Add(u); nNpc++;
        }
        foreach (var v in Blob("vehiclespawnpoints")?.Element("vehicles")?.Elements("PrefabData") ?? Enumerable.Empty<XElement>())
        {
            uint u = NewId();
            ents.Add(new JsonObject
            {
                ["Type"] = "Prefab", ["UniqueId"] = u, ["PrefabID"] = uint.TryParse(v.Element("id")?.Value?.Trim(), out var vid) ? vid : 0u, ["Category"] = "Decor",
                ["Position"] = ExtensionDataJ(ExtensionDataV(v.Element("position"))), ["Rotation"] = ExtensionDataJ(ExtensionDataV(v.Element("rotation"))), ["Scale"] = NpxVec(1, 1, 1),
                ["Data"] = new JsonObject { ["BaseCombatEntity"] = new JsonObject { ["Indestructible"] = false, ["RespawnDelayMin"] = 600, ["RespawnDelayMax"] = 900 } },
            });
            mark.recs.Add(u); nVeh++;
        }
        string json = ents.ToJsonString(PdJsonOpts);
        if (wrapped) json = JsonValue.Create(json).ToJsonString(PdJsonOpts);
        PdSetBlock(file, ProtectedData.Entities, System.Text.Encoding.UTF8.GetBytes(json));

        // server paths: cargo path first (the extension uses the first ocean patrol), APC paths after the block's own
        byte[] sp = Get(ProtectedData.ServerPaths);
        var ocean = Blob("oceanpathpoints")?.Element("vectorData")?.Elements("VectorData").Select(ExtensionDataV).ToList();
        if (ocean != null && ocean.Count >= 2)
        {
            var o = new PdOcean { Points = ocean, Spacing = 0f };
            sp = PdProto.ReplaceField(sp, 2, new[] { PdProto.Write(o) }.Concat(PdProto.Fields(sp, 2)).ToList(), new byte[] { 0x08, 0x03 });
            mark.ocean = 0;
        }
        var apcs = new List<byte[]>();
        foreach (var p in Blob("bradleypathpoints")?.Element("paths")?.Elements("SerializedAPCPath") ?? Enumerable.Empty<XElement>())
        {
            var nodes = p.Element("nodes")?.Elements("VectorData").Select(ExtensionDataV).ToList() ?? new();
            if (nodes.Count < 2) continue;
            var net = new PdApcNet { Settings = new PdApcSettings() };
            bool loop = nodes.Count > 2 && NpxLen(nodes[0], nodes[^1]) < 1f;
            if (loop) nodes.RemoveAt(nodes.Count - 1);
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = new PdApcNode { Position = nodes[i] };
                if (i + 1 < nodes.Count) n.Links.Add(i + 1); else if (loop) n.Links.Add(0);
                net.Nodes.Add(n);
            }
            var interest = p.Element("interestNodes")?.Elements("VectorData").Select(ExtensionDataV).ToList() ?? new();
            // the Bradley picks interest nodes more than 10 m away from itself (else the game logs "Returning default interest zone"):
            // the path's own ones plus its start, middle and end, at least 10 m apart
            foreach (int i in new[] { 0, nodes.Count / 2, nodes.Count - 1 })
                if (interest.Count < 3 && interest.All(q => NpxLen(q, nodes[i]) > 10f)) interest.Add(nodes[i]);
            foreach (var q in interest)
            {
                int best = 0; float bd = float.MaxValue;
                for (int i = 0; i < nodes.Count; i++) { float d = NpxLen(nodes[i], q); if (d < bd) { bd = d; best = i; } }
                net.InterestNodes.Add(new PdApcInterest { Position = q, NearestNode = best });
            }
            apcs.Add(PdProto.Write(net));
        }
        if (apcs.Count > 0)
        {
            var old = PdProto.Fields(sp, 3);
            mark.apc = old.Count; mark.apcN = apcs.Count;
            sp = PdProto.ReplaceField(sp, 3, old.Concat(apcs).ToList(), new byte[] { 0x08, 0x03 });
        }
        var docks = _extensionRuns && mark.ocean == 0 ? ExtensionRunsStops(ocean) : new List<byte[]>();   // stops on the map's own cargo path
        if (docks.Count > 0)
        {
            var old = PdProto.Fields(sp, 4);
            mark.cargo = old.Count; mark.cargoN = docks.Count; runs.Add("stops");
            sp = PdProto.ReplaceField(sp, 4, old.Concat(docks).ToList(), new byte[] { 0x08, 0x03 });
        }
        if (sp != null) PdSetBlock(file, ProtectedData.ServerPaths, sp);

        // profiles the containers name
        void Profiles(string block, IEnumerable<(string name, byte[] data)> mine, List<string> owned)
        {
            var old = Get(block);
            var raws = PdProto.Fields(old, 1);
            var have = new HashSet<string>(raws.Select(r => PdProto.Read<ExtensionNamed>(r)?.Filename ?? ""), System.StringComparer.OrdinalIgnoreCase);
            int before = raws.Count;
            foreach (var (n, d) in mine) if (n.Length > 0 && have.Add(n)) { raws.Add(d); owned.Add(n); }
            if (raws.Count == before) return;
            if (old == null) mark.add.Add(block);
            PdSetBlock(file, block, PdProto.ReplaceField(old, 1, raws));
        }
        Profiles(ProtectedData.LootProfiles, loot.Select(x => (x.Element("filename")?.Value ?? "", PdProto.Write(new PdLootProfile
        {
            Filename = x.Element("filename")?.Value ?? "",
            Items = x.Element("items")?.Elements("LootableItemData").Select(it =>
            {
                var li = new PdLootItem { Shortname = it.Element("shortname")?.Value, Minimum = X32I(it, "minimum"), Maximum = X32I(it, "maximum"), Blueprint = ExtensionDataB(it, "blueprint") };
                // item details (LootItemDetails.cs) the extension's profiles have a field for: skin, name, text, condition, weight
                if (LootItemDetailsParse(LootItemDetailsFromXml(it)) is ItemX d)
                {
                    li.SkinId = d.Skin; li.ItemName = string.IsNullOrEmpty(d.Name) ? null : d.Name; li.ItemText = string.IsNullOrEmpty(d.Text) ? null : d.Text;
                    if (d.Weight is float w && w > 0f) li.Weight = w;
                    if (d.Cond > 0) { li.MaxCondition = Mathf.Clamp(d.Cond / 100f, 0.01f, 1f); li.MinCondition = d.CondMin > 0 ? Mathf.Min(li.MaxCondition, Mathf.Clamp(d.CondMin / 100f, 0.01f, 1f)) : li.MaxCondition; }
                    else if (d.CondMin > 0) li.MinCondition = Mathf.Clamp(d.CondMin / 100f, 0.01f, 1f);
                }
                return li;
            }).ToList() ?? new(),
            RespawnMin = X32I(x, "respawnRateMin"), RespawnMax = X32I(x, "respawnRateMax"), RefreshMin = X32I(x, "refreshRateMin"), RefreshMax = X32I(x, "refreshRateMax"),
            AmountMin = X32I(x, "spawnAmountMin"), AmountMax = X32I(x, "spawnAmountMax"),
        }))), mark.loot);
        Profiles(ProtectedData.VendingProfiles, vend.Select(x => (x.Element("filename")?.Value ?? "", PdProto.Write(new PdVendProfile
        {
            Filename = x.Element("filename")?.Value ?? "",
            NoDynamicPrice = ExtensionDataB(x, "rbNoDynamicPrice"),
            Items = x.Element("items")?.Elements("VendingItemData").Select(it =>
            {
                var vi = new PdVendItem
                {
                    Sell = it.Element("sellItemShortname")?.Value, SellAmount = System.Math.Max(1, X32I(it, "sellItemAmount")), SellBp = ExtensionDataB(it, "sellItemBlueprint"),
                    Currency = it.Element("currencyItemShortname")?.Value, CurrencyAmount = System.Math.Max(1, X32I(it, "currencyItemAmount")), CurrencyBp = ExtensionDataB(it, "currencyItemBlueprint"),
                    Weight = System.Math.Max(1, X32I(it, "weight")),
                };
                // stock and random prices kept in the item details (LootItemDetails.cs)
                if (LootItemDetailsParse(LootItemDetailsFromXml(it)) is ItemX d)
                {
                    if (d.Stock is int st) vi.MaxStock = st;
                    if (d.Refill is int rf) vi.RefillAmount = rf;
                    if (d.RefillDelay is float rd) vi.RefillDelay = rd;
                    vi.RandomPrice = d.RndPrice; vi.MinPrice = d.PriceMin; vi.MaxPrice = d.PriceMax; vi.LowPriceChance = d.LowChance; vi.LowPriceMin = d.LowMin; vi.LowPriceMax = d.LowMax;
                }
                return vi;
            }).ToList() ?? new(),
        }))), mark.vend);

        mark.n = count - _extensionDataDrop.Count;
        mark.all = _extensionRuns;
        if (runs.Count > 0) file.Add(new ProtectedEntry { name = ExtensionDataRunsBlock, data = System.Text.Encoding.ASCII.GetBytes(string.Join(",", runs)) });   // the server plugin leaves these to the extension
        file.Add(new ProtectedEntry { name = ExtensionDataBlock, data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(mark) });
        if (nZone > 0) file.Add(new ProtectedEntry { name = ExtensionDataCh47Block, data = System.Text.Encoding.ASCII.GetBytes(nZone.ToString(System.Globalization.CultureInfo.InvariantCulture)) });
        ExtensionDataLastInfo = $"CH47 landing zones {nZone}, signs {nSign}, building blocks {nBlock}, cargo stops {docks.Count}, entities {moved.Count} (IO {ioIdx.Count(i => i >= 0 && moved.ContainsKey(i))}, wires {wires}, vending {nVend}, loot {nLoot}), NPC spawners {nNpc}, vehicles {nVeh}, cargo path {(mark.ocean == 0 ? ocean.Count + " points" : "none")}, APC paths {apcs.Count}, loot profiles {mark.loot.Count}, vending profiles {mark.vend.Count}";
        GD.Print($"[extdata] server extension data in the protected block: {ExtensionDataLastInfo}");
        return file;
    }

    // Hook (SaveTo): the prefab list written to the file.
    List<PrefabData> ExtensionDataFilePrefabs(List<PrefabData> prefabs)
    {
        if (_extensionDataDrop.Count == 0) return prefabs;
        var r = new List<PrefabData>(prefabs.Count - _extensionDataDrop.Count);
        for (int i = 0; i < prefabs.Count; i++) if (!_extensionDataDrop.Contains(i)) r.Add(prefabs[i]);
        _extensionDataDrop.Clear();
        return r;
    }

    // Hook (PdOnBuild, before the block is parsed): take back out what ExtensionDataFill added; prefabs return to their places.
    void ExtensionDataRestore(PdState st, WorldData w)
    {
        st?.Plain?.RemoveAll(e => e.name == ExtensionDataCh47Block || e.name == ExtensionDataRunsBlock);
        if (!ReferenceEquals(w, _world)) _extensionRuns = false;   // another map; the open one keeps its setting
        var mb = st?.Plain?.LastOrDefault(e => e.name == ExtensionDataBlock)?.data;
        if (mb == null || w?.prefabs == null) return;
        ExtensionMark mark;
        try { mark = System.Text.Json.JsonSerializer.Deserialize<ExtensionMark>(mb); } catch (System.Exception ex) { GD.PrintErr($"[extdata] marker unreadable: {ex.Message}"); return; }
        if (mark.all) _extensionRuns = true;
        var plain = st.Plain;
        byte[] Get(string n) => plain.LastOrDefault(e => e.name == n)?.data;
        var byUid = mark.ents.ToDictionary(e => e.u);
        var recs = new HashSet<uint>(mark.recs);
        int back = 0, fileCount = w.prefabs.Count; bool fileList = mark.n < 0 || mark.n == w.prefabs.Count;   // an internal reload of the open map has its prefabs already
        if (Get(ProtectedData.Entities) is byte[] eb)
            try
            {
                var arr = PdJsonArray(eb, out bool wrapped);
                var put = new List<(int i, PrefabData p)>();
                for (int k = arr.Count - 1; k >= 0; k--)
                {
                    if (arr[k] is not JsonObject o) continue;
                    uint u = (uint)PdNum(PdProp(o, "UniqueId"));
                    if (byUid.TryGetValue(u, out var me))
                    {
                        var V = (string n) => { var v = PdVec(PdProp(o, n)); return new VectorData(v.X, v.Y, v.Z); };
                        put.Add((me.i, new PrefabData { id = (uint)PdNum(PdProp(o, "PrefabID")), category = me.c, position = V("Position"), rotation = V("Rotation"), scale = V("Scale") }));
                        arr.RemoveAt(k);
                    }
                    else if (recs.Contains(u)) arr.RemoveAt(k);
                }
                if (fileList) foreach (var (i, p) in put.OrderBy(x => x.i)) { w.prefabs.Insert(System.Math.Min(i, w.prefabs.Count), p); back++; }
                string json = arr.ToJsonString(PdJsonOpts);
                if (wrapped) json = JsonValue.Create(json).ToJsonString(PdJsonOpts);
                PdSetBlock(plain, ProtectedData.Entities, System.Text.Encoding.UTF8.GetBytes(json));
                // worldPrefabs indices: file list → full list
                if (fileList && put.Count > 0 && Get(ProtectedData.WorldPrefabs) is byte[] wb)
                {
                    var ins = new HashSet<int>(put.Select(x => x.i));
                    var map = new List<int>(); for (int i = 0; i < w.prefabs.Count; i++) if (!ins.Contains(i)) map.Add(i);
                    var wa = PdJsonArray(wb, out bool ww);
                    foreach (var n in wa) if (n is JsonObject o) { int fi = (int)PdNum(PdProp(o, "Index"), -1); if (fi >= 0 && fi < map.Count) PdSetProp(o, "Index", JsonValue.Create(map[fi])); }
                    string wj = wa.ToJsonString(PdJsonOpts); if (ww) wj = JsonValue.Create(wj).ToJsonString(PdJsonOpts);
                    PdSetBlock(plain, ProtectedData.WorldPrefabs, System.Text.Encoding.UTF8.GetBytes(wj));
                }
            }
            catch (System.Exception ex) { GD.PrintErr($"[extdata] entity list unreadable ({ex.Message})"); }
        if (Get(ProtectedData.ServerPaths) is byte[] sp)
        {
            if (mark.ocean >= 0) { var l = PdProto.Fields(sp, 2); if (mark.ocean < l.Count) l.RemoveAt(mark.ocean); sp = PdProto.ReplaceField(sp, 2, l); }
            if (mark.apc >= 0) { var l = PdProto.Fields(sp, 3); if (mark.apc < l.Count) l.RemoveRange(mark.apc, System.Math.Min(mark.apcN, l.Count - mark.apc)); sp = PdProto.ReplaceField(sp, 3, l); }
            if (mark.cargo >= 0) { var l = PdProto.Fields(sp, 4); if (mark.cargo < l.Count) l.RemoveRange(mark.cargo, System.Math.Min(mark.cargoN, l.Count - mark.cargo)); sp = PdProto.ReplaceField(sp, 4, l); }
            PdSetBlock(plain, ProtectedData.ServerPaths, sp);
        }
        void Profiles(string block, List<string> owned)
        {
            if (owned.Count == 0 || Get(block) is not byte[] old) return;
            var set = new HashSet<string>(owned, System.StringComparer.OrdinalIgnoreCase);
            var raws = PdProto.Fields(old, 1).Where(r => !set.Contains(PdProto.Read<ExtensionNamed>(r)?.Filename ?? "")).ToList();
            if (raws.Count == 0 && mark.add.Contains(block)) plain.RemoveAll(e => e.name == block);
            else PdSetBlock(plain, block, PdProto.ReplaceField(old, 1, raws));
        }
        Profiles(ProtectedData.LootProfiles, mark.loot);
        Profiles(ProtectedData.VendingProfiles, mark.vend);
        plain.RemoveAll(e => e.name == ExtensionDataBlock);
        if (back > 0 && w.maps != null)   // the names are for the file's count: now for the full list
            foreach (var m in w.maps)
                if (m?.name != null && m.name.Length >= 24 && BlobCrypto.DecryptName(m.name, fileCount) is string id) m.name = BlobCrypto.EncryptName(id, w.prefabs.Count);
        _loadedPrefabCount = w.prefabs.Count;
        GD.Print($"[extdata] server extension data taken out of the protected block: {back} prefab(s) back in the prefab list, {mark.recs.Count} record(s), {mark.loot.Count + mark.vend.Count} profile(s)");
    }

    public const ulong ExtensionDataDoorSkin = 2368189752UL;   // Brit Wooden Door (Steam Workshop skin of door.hinged.wood)

    public const ulong ExtensionDataBoxSkin = 2012101320UL;   // XPOINT Ammo - Large Wood Box (Steam Workshop skin of box.wooden.large)
}
