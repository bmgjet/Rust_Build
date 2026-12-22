using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using RustBuild.MapIO;

namespace RustBuild;

// sign47: maps whose protected data block holds entity records the editor did not write itself (the other editor saves every
// entity as a record, and re-saving a Rust Build map there drops the `rustbuild` marker, the map's IO / NPC / vending / loot /
// vehicle data and the RustBuild data blob). Opening such a map: every "Prefab" record the editor can represent goes back into
// the prefab list (appended, entity-blob names re-encrypted for the new prefab count) and its data back into the editor's own
// data, so it shows and edits like any placed entity:
//   IOEntity outputs + IO settings (card reader, timers, RF, branch, counter, CCTV, phone, elevator, door controller, turret)
//                       → the IO data (wires by record id → the target's prefab and position)
//   LootContainer / NPCVendingMachine profile → the prefab's ":::profile" tag + the profile from the block → loot / vending data
//   respawning vehicle records → vehicle spawn points; plain NPCSpawner records (no walk path, no AI zone, loadouts or
//                       ranges of their own) → NPC spawn points, with their Health / DamageScale / AimConeScale /
//                       CorpseLoot (the extension's 2.0.11; the corpse's loot profile comes along); the others stay records, as do
//                       "AIZone" records
//   SamSite / ComputerStation Static, the door a DoorManipulator names (the extension's 2.0.10) → the IO data (rbStatic, rbDoor)
//   Signage            Images (pictures stored in the record) and Frames (image URLs) → the sign's pictures (SignImageUrl.cs)
//   BaseCombatEntity / unused TerrainLayerModifier → dropped (the editor writes its own on save)
// Records with anything else (building blocks, custom data, children…) stay in the block as they are. On save Ext32 writes
// the extension's records again from the editor's data, so nothing is doubled. NPC paths stay with NpcX25.
public partial class Main
{
    sealed class RecoveredSign { public int Index; public string[] Urls; public byte[][] Images; }
    readonly List<RecoveredSign> _extensionDataRecoverSigns = new();
    public int ExtensionDataRecoverRecovered; public string ExtensionDataRecoverInfo = "", ExtensionDataRecoverNotice = "";

    static readonly HashSet<string> ExtensionDataRecoverIoKeys = new(System.StringComparer.OrdinalIgnoreCase) { "CardReader", "PressButton", "TimerSwitch", "RFBroadcaster", "RFReceiver", "ElectricalBranch", "PowerCounter", "CCTV_RC", "Telephone", "Elevator", "DoorManipulator", "AutoTurret", "ComputerStation", "SamSite" };
    static readonly HashSet<string> ExtensionDataRecoverKnown = new(ExtensionDataRecoverIoKeys.Concat(new[] { "BaseCombatEntity", "IOEntity", "Signage", "LootContainer", "NPCVendingMachine", "TerrainLayerModifier" }), System.StringComparer.OrdinalIgnoreCase);

    static JsonObject ExtensionDataRecoverObj(JsonObject o, string n) => PdProp(o, n) as JsonObject;
    static bool ExtensionDataRecoverBool(JsonObject o, string n) { var v = PdProp(o, n); return v != null && v.ToJsonString().Trim('"').Equals("true", System.StringComparison.OrdinalIgnoreCase); }
    static string ExtensionDataRecoverF(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static XElement ExtensionDataRecoverVec(string name, Vector3 v) => new(name, new XElement("x", ExtensionDataRecoverF(v.X)), new XElement("y", ExtensionDataRecoverF(v.Y)), new XElement("z", ExtensionDataRecoverF(v.Z)));
    static byte[] ExtensionDataRecoverXml(XElement root)
    {
        root.Add(new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"), new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"));
        var doc = new XDocument(new XDeclaration("1.0", null, null), root);
        var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = true, IndentChars = "  ", CloseOutput = false };
        using var ms = new System.IO.MemoryStream();
        using (var xw = System.Xml.XmlWriter.Create(ms, settings)) doc.Save(xw);
        return ms.ToArray();
    }

    // an NPC spawner record with nothing an NPC spawn point of the editor cannot hold: no walk path, AI zone (the extension's
    // 2.0.10), loadouts or ranges of its own, spawned at start and again after each death (its 2.0.11 health, damage,
    // aim and corpse loot are NPC spawn point settings). Any other stays a record, untouched.
    static bool ExtensionDataRecoverPlainSpawner(JsonObject o)
    {
        if (PdNum(PdProp(o, "WalkPathEntity")) != 0 || PdNum(PdProp(o, "AIZone")) != 0) return false;
        if (System.Array.IndexOf(ExtensionDataNpcPrefabs, PdStr(o, "Prefab") ?? "") < 0) return false;
        if (PdProp(o, "Loadouts") is JsonArray { Count: > 0 }) return false;
        foreach (var k in new[] { "MaxRoamDistance", "SenseRange", "ListenRange", "TargetLostRange" }) if (PdNum(PdProp(o, k)) != 0) return false;
        if (ExtensionDataRecoverBool(o, "OneTimeSpawn")) return false;
        if (PdProp(o, "InitialSpawn") != null && !ExtensionDataRecoverBool(o, "InitialSpawn")) return false;
        return true;
    }

    // a record this editor can turn into a prefab + its own data
    bool ExtensionDataRecoverImportable(JsonObject o)
    {
        if (PdStr(o, "Type") != "Prefab" || PdProp(o, "Children") is JsonArray { Count: > 0 }) return false;
        uint pid = (uint)PdNum(PdProp(o, "PrefabID"));
        if (pid == 0 || pool?.TryGet(pid) == null) return false;
        if (PdProp(o, "Data") is JsonObject d)
            foreach (var kv in d)
            {
                if (!ExtensionDataRecoverKnown.Contains(kv.Key)) return false;
                // an entity the server keeps in its save (the extension's 2.0.8): the editor has no such setting, the record stays
                if (kv.Key.Equals("BaseCombatEntity", System.StringComparison.OrdinalIgnoreCase) && kv.Value is JsonObject bc && ExtensionDataRecoverBool(bc, "SaveOnServer")) return false;
                if (kv.Key.Equals("TerrainLayerModifier", System.StringComparison.OrdinalIgnoreCase) && kv.Value is JsonObject t
                    && new[] { "UseHeight", "UseSplat", "UseBiome", "UseTopology", "UseAlpha" }.Any(k => ExtensionDataRecoverBool(t, k))) return false;
            }
        return true;
    }

    // Hook (PdOnBuild, after ExtensionDataRestore): records → prefabs + editor data.
    void ExtensionDataRecover(PdState st, WorldData w)
    {
        _extensionDataRecoverSigns.Clear(); ExtensionDataRecoverRecovered = 0; ExtensionDataRecoverInfo = ""; ExtensionDataRecoverNotice = "";
        var plain = st?.Plain;
        if (plain == null || w?.prefabs == null) return;
        byte[] Get(string n) => plain.LastOrDefault(e => e.name == n)?.data;
        if (Get(ProtectedData.Entities) is not byte[] eb) return;
        JsonArray arr; bool wrapped;
        try { arr = PdJsonArray(eb, out wrapped); } catch (System.Exception ex) { GD.PrintErr($"[extrecover] entity list unreadable ({ex.Message})"); return; }
        if (arr == null) return;
        int oldCount = _loadedPrefabCount;
        bool HasBlob(string id) => w.maps.Any(m => m?.data != null && BlobCrypto.DecryptName(m.name, oldCount) == id);
        bool ioIn = !HasBlob("ioentitydata"), lootIn = !HasBlob("lootcontainerdata"), vendIn = !HasBlob("vendingdata"), npcIn = !HasBlob("npcspawnpoints"), vehIn = !HasBlob("vehiclespawnpoints");

        // Records other records name by their id must keep that id, so they stay records: the crates and alarms of a CH47 landing
        // zone (the extension's 2.0.8), and everything wired to a record the editor cannot take (a monument IO port, a computer
        // station with camera bookmarks, an entity kept in the server's save…). Taking only one end of a link would leave the
        // other end pointing at nothing: on the server the zone would find no crate and the wire no entity.
        var blocked = new HashSet<uint>();
        {
            var flat = new List<JsonObject>();
            void Flat(JsonArray a) { foreach (var n in a) if (n is JsonObject o) { flat.Add(o); if (PdProp(o, "Children") is JsonArray ch) Flat(ch); } }
            Flat(arr);
            var links = new Dictionary<uint, HashSet<uint>>();
            void Link(uint a, uint b) { if (a == 0 || b == 0 || a == b) return; foreach (var (x, y) in new[] { (a, b), (b, a) }) { if (!links.TryGetValue(x, out var s)) links[x] = s = new(); s.Add(y); } }
            void Scan(JsonNode n, uint me)
            {
                if (n is JsonArray ja) { foreach (var c in ja) Scan(c, me); return; }
                if (n is not JsonObject jo) return;
                foreach (var kv in jo)
                    if (kv.Key.Equals("ConnectedEntity", System.StringComparison.OrdinalIgnoreCase)) Link(me, (uint)PdNum(kv.Value));
                    else if (kv.Key.Equals("Door", System.StringComparison.OrdinalIgnoreCase) && kv.Value is JsonValue) Link(me, (uint)PdNum(kv.Value));   // a door controller's door (2.0.10)
                    else Scan(kv.Value, me);
            }
            var seeds = new Queue<uint>();
            foreach (var o in flat)
            {
                uint me = (uint)PdNum(PdProp(o, "UniqueId"));
                Scan(PdProp(o, "Data"), me);
                foreach (var key in new[] { "Crates", "Alarms" })
                    if (PdStr(o, "Type") == "CH47LandingZone" && PdProp(o, key) is JsonArray ids) foreach (var id in ids) Link(me, (uint)PdNum(id));
            }
            foreach (var o in flat)
            {
                uint me = (uint)PdNum(PdProp(o, "UniqueId"));
                if (me != 0 && links.ContainsKey(me) && !ExtensionDataRecoverImportable(o) && blocked.Add(me)) seeds.Enqueue(me);
            }
            while (seeds.Count > 0)
                foreach (uint t in links[seeds.Dequeue()]) if (blocked.Add(t) && links.ContainsKey(t)) seeds.Enqueue(t);
            if (blocked.Count > 0) GD.Print($"[extrecover] {blocked.Count} record(s) stay in the block: named by a CH47 landing zone or wired to a record the editor does not take");
        }

        // pick the records (any depth) and remove them from the list
        var take = new List<JsonObject>(); var npcs = new List<JsonObject>();
        void Walk(JsonArray a)
        {
            for (int k = a.Count - 1; k >= 0; k--)
            {
                if (a[k] is not JsonObject o) continue;
                if (PdProp(o, "Children") is JsonArray ch && ch.Count > 0) Walk(ch);
                string type = PdStr(o, "Type");
                if (type == "NPCSpawner" && npcIn && ExtensionDataRecoverPlainSpawner(o)) { npcs.Insert(0, o); a.RemoveAt(k); }
                else if (!blocked.Contains((uint)PdNum(PdProp(o, "UniqueId"))) && ExtensionDataRecoverImportable(o))
                {
                    var d = ExtensionDataRecoverObj(o, "Data");
                    bool io = d != null && (ExtensionDataRecoverObj(d, "IOEntity") != null || d.Any(kv => ExtensionDataRecoverIoKeys.Contains(kv.Key)));
                    bool loot = d != null && ExtensionDataRecoverObj(d, "LootContainer") != null, vend = d != null && ExtensionDataRecoverObj(d, "NPCVendingMachine") != null;
                    if ((io && !ioIn) || (loot && !lootIn) || (vend && !vendIn)) continue;   // the map has that data already: leave the record
                    take.Insert(0, o); a.RemoveAt(k);
                }
            }
        }
        Walk(arr);
        if (take.Count == 0 && npcs.Count == 0) return;
        var corpseProfiles = npcs.Select(o => PdStr(o, "CorpseLoot")?.Trim()).Where(n => !string.IsNullOrEmpty(n)).ToList();

        // prefabs (an existing prefab at the same spot is reused: internal reloads of a recovered map)
        var byId = new Dictionary<uint, List<int>>();
        for (int i = 0; i < w.prefabs.Count; i++) { if (!byId.TryGetValue(w.prefabs[i].id, out var l)) byId[w.prefabs[i].id] = l = new(); l.Add(i); }
        var byUid = new Dictionary<uint, (int idx, string path, Vector3 pos)>();
        var lootProfiles = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase); var vendProfiles = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        if (lootIn) foreach (var n in corpseProfiles) lootProfiles.Add(n);   // a recovered NPC spawn point's corpse loot
        var vehicles = new List<XElement>(); var ioRecs = new List<JsonObject>();
        int added = 0, reused = 0, nIo = 0, nLoot = 0, nVend = 0, nVeh = 0, nSign = 0;
        VectorData VD(Vector3 v) => new(v.X, v.Y, v.Z);
        foreach (var o in take)
        {
            uint pid = (uint)PdNum(PdProp(o, "PrefabID"));
            string path = pool.TryGet(pid);
            var pos = PdVec(PdProp(o, "Position")); var rot = PdVec(PdProp(o, "Rotation"));
            var scl = PdProp(o, "Scale") is JsonObject ? PdVec(PdProp(o, "Scale")) : Vector3.One;
            var d = ExtensionDataRecoverObj(o, "Data") ?? new JsonObject();
            string cat = PdStr(o, "Category") ?? "Decor";
            var bce = ExtensionDataRecoverObj(d, "BaseCombatEntity");
            // a respawning vehicle record → vehicle spawn point (no prefab)
            if (vehIn && bce != null && PdNum(PdProp(bce, "RespawnDelayMin")) > 0 && d.Count == 1 && (path.Contains("/vehicles/", System.StringComparison.OrdinalIgnoreCase) || path.Contains("ridablehorse", System.StringComparison.OrdinalIgnoreCase)))
            {
                vehicles.Add(new XElement("PrefabData", new XElement("category", cat), new XElement("id", pid), ExtensionDataRecoverVec("position", pos), ExtensionDataRecoverVec("rotation", rot), ExtensionDataRecoverVec("scale", scl)));
                nVeh++; continue;
            }
            string lootP = PdStr(ExtensionDataRecoverObj(d, "LootContainer") ?? new JsonObject(), "LootProfile"), vendP = PdStr(ExtensionDataRecoverObj(d, "NPCVendingMachine") ?? new JsonObject(), "VendingProfile");
            if (!string.IsNullOrEmpty(vendP)) { cat = ":::" + vendP; vendProfiles.Add(vendP); nVend++; }
            else if (!string.IsNullOrEmpty(lootP)) { cat = ":::" + lootP; lootProfiles.Add(lootP); nLoot++; }
            int idx = -1;
            if (byId.TryGetValue(pid, out var cands)) foreach (int i in cands) { var q = w.prefabs[i].position; if (new Vector3(q.x, q.y, q.z).DistanceSquaredTo(pos) < 0.05f * 0.05f) { idx = i; break; } }
            if (idx < 0)
            {
                idx = w.prefabs.Count;
                w.prefabs.Add(new PrefabData { id = pid, category = cat, position = VD(pos), rotation = VD(rot), scale = VD(scl) });
                if (!byId.TryGetValue(pid, out cands)) byId[pid] = cands = new(); cands.Add(idx);
                added++;
            }
            else { if (cat.StartsWith(":::")) w.prefabs[idx].category = cat; reused++; }
            uint uid = (uint)PdNum(PdProp(o, "UniqueId"));
            if (uid != 0) byUid[uid] = (idx, path, pos);
            if (ExtensionDataRecoverObj(d, "IOEntity") != null || d.Any(kv => ExtensionDataRecoverIoKeys.Contains(kv.Key))) ioRecs.Add(o);
            if (ExtensionDataRecoverObj(d, "Signage") is JsonObject sg)
            {
                var urls = (PdProp(sg, "Frames") as JsonArray)?.Select(n => { try { return n?.GetValue<string>() ?? ""; } catch { return ""; } }).ToArray() ?? new string[0];
                var imgs = (PdProp(sg, "Images") as JsonArray)?.Select(n => { try { return n == null ? null : System.Convert.FromBase64String(n.GetValue<string>()); } catch { return null; } }).ToArray() ?? new byte[0][];
                if (urls.Any(u => !string.IsNullOrWhiteSpace(u)) || imgs.Any(b => b != null && b.Length > 0)) { _extensionDataRecoverSigns.Add(new RecoveredSign { Index = idx, Urls = urls, Images = imgs }); nSign++; }
            }
        }

        // IO data: entities with wires, wire targets and entities with settings
        var newMaps = new List<(string id, byte[] data)>();
        if (ioIn && ioRecs.Count > 0)
        {
            var targets = new HashSet<uint>(); var inputs = new Dictionary<uint, SortedDictionary<int, XElement>>();
            foreach (var o in ioRecs)
            {
                var outs = PdProp(ExtensionDataRecoverObj(ExtensionDataRecoverObj(o, "Data"), "IOEntity") ?? new JsonObject(), "Outputs") as JsonArray;
                uint me = (uint)PdNum(PdProp(o, "UniqueId"));
                if (outs != null) for (int s = 0; s < outs.Count; s++)
                    {
                        if (outs[s] is not JsonObject c) continue;
                        uint t = (uint)PdNum(PdProp(c, "ConnectedEntity"));
                        if (!byUid.ContainsKey(t) || !byUid.ContainsKey(me)) continue;
                        targets.Add(t);
                        if (!inputs.TryGetValue(t, out var ins)) inputs[t] = ins = new();
                        var src = byUid[me];
                        ins[(int)PdNum(PdProp(c, "ConnectedSlot"))] = new XElement("SerializedConnectionData", new XElement("fullPath", src.path), ExtensionDataRecoverVec("position", src.pos), new XElement("input", "true"), new XElement("connectedTo", s), new XElement("type", (int)PdNum(PdProp(c, "Type"))));
                    }
            }
            XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
            XElement Nil() => new("SerializedConnectionData", new XAttribute(xsi + "nil", "true"));
            var ents = new XElement("entities");
            foreach (var o in ioRecs)
            {
                uint me = (uint)PdNum(PdProp(o, "UniqueId"));
                if (!byUid.TryGetValue(me, out var self)) continue;
                var d = ExtensionDataRecoverObj(o, "Data");
                var outs = PdProp(ExtensionDataRecoverObj(d, "IOEntity") ?? new JsonObject(), "Outputs") as JsonArray;
                var outEl = new List<XElement>();
                if (outs != null)
                    for (int s = 0; s < outs.Count; s++)
                    {
                        if (outs[s] is JsonObject c && byUid.TryGetValue((uint)PdNum(PdProp(c, "ConnectedEntity")), out var tg))
                            outEl.Add(new XElement("SerializedConnectionData", new XElement("fullPath", tg.path), ExtensionDataRecoverVec("position", tg.pos), new XElement("input", "false"), new XElement("connectedTo", (int)PdNum(PdProp(c, "ConnectedSlot"))), new XElement("type", (int)PdNum(PdProp(c, "Type")))));
                        else outEl.Add(null);
                    }
                while (outEl.Count > 0 && outEl[^1] == null) outEl.RemoveAt(outEl.Count - 1);
                bool settings = d.Any(kv => ExtensionDataRecoverIoKeys.Contains(kv.Key));
                if (outEl.Count == 0 && !targets.Contains(me) && !settings) continue;   // an unwired entity without settings (signs…)
                var inEl = new XElement("inputs");
                if (inputs.TryGetValue(me, out var il)) for (int s = 0; s <= il.Keys.Max(); s++) inEl.Add(il.TryGetValue(s, out var x) ? x : Nil());
                var e = new XElement("SerializedIOEntity", new XElement("fullPath", self.path), ExtensionDataRecoverVec("position", self.pos), inEl, new XElement("outputs", outEl.Select(x => x ?? Nil())));
                JsonObject C(string n) => ExtensionDataRecoverObj(d, n);
                int access = 0, door = -1, freq = 0, branch = 0, target = 0, floors = 1; double timer = 0; bool pass = false, unl = false, peace = false; string weapon = "", rc = "", phone = "";
                if (C("CardReader") is JsonObject cr) { int al = (int)PdNum(PdProp(cr, "AccessLevel"), 0); access = System.Math.Clamp(al > 0 ? al - 1 : (int)PdNum(PdProp(cr, "Level"), 0), 0, 2); timer = PdNum(PdProp(cr, "Duration")); }   // as the extension: AccessLevel (1..3) wins, else Level (0-based)
                double ppt = 0; int ppa = 0; string marks = "";
                if (C("PressButton") is JsonObject pb) { timer = PdNum(PdProp(pb, "PressDuration")); ppt = PdNum(PdProp(pb, "PressPowerTime")); ppa = (int)PdNum(PdProp(pb, "PressPowerAmount")); }
                if (C("ComputerStation") is JsonObject cs && PdProp(cs, "Bookmarks") is JsonArray bm) marks = IoBookmarksClean(string.Join(",", bm.Select(n => { try { return n?.GetValue<string>() ?? ""; } catch { return ""; } })));
                if (C("TimerSwitch") is JsonObject ts) timer = PdNum(PdProp(ts, "TimerLength"));
                if (C("RFBroadcaster") is JsonObject rb) freq = (int)PdNum(PdProp(rb, "Frequency"));
                if (C("RFReceiver") is JsonObject rr) freq = (int)PdNum(PdProp(rr, "Frequency"));
                if (C("ElectricalBranch") is JsonObject br) branch = (int)PdNum(PdProp(br, "BranchAmount"));
                if (C("PowerCounter") is JsonObject pc) { target = (int)PdNum(PdProp(pc, "Target")); pass = ExtensionDataRecoverBool(pc, "Passthrough"); }
                if (C("CCTV_RC") is JsonObject cc) rc = PdStr(cc, "Identifier") ?? "";
                if (C("Telephone") is JsonObject tp) phone = PdStr(tp, "PhoneName") ?? "";
                if (C("Elevator") is JsonObject el) floors = (int)PdNum(PdProp(el, "Floors"), 1);
                string doorAt = ""; int stat = -1;
                if (C("DoorManipulator") is JsonObject dm)
                {
                    door = (int)PdNum(PdProp(dm, "Action"), -1);
                    if (byUid.TryGetValue((uint)PdNum(PdProp(dm, "Door")), out var dr)) doorAt = $"{dr.path}|{ExtensionDataRecoverF(dr.pos.X)}|{ExtensionDataRecoverF(dr.pos.Y)}|{ExtensionDataRecoverF(dr.pos.Z)}";
                }
                if (C("SamSite") is JsonObject ss) stat = ExtensionDataRecoverBool(ss, "Static") ? 1 : 0;   // a block with no value clears the flag on the server
                if (C("ComputerStation") is JsonObject cst && PdProp(cst, "Static") is JsonValue sv && sv.ToJsonString() != "null") stat = ExtensionDataRecoverBool(cst, "Static") ? 1 : 0;
                if (C("AutoTurret") is JsonObject at) { weapon = PdStr(at, "WeaponShortname") ?? ""; unl = ExtensionDataRecoverBool(at, "UnlimitedAmmo"); peace = ExtensionDataRecoverBool(at, "PeaceKeeper"); }
                e.Add(new XElement("accessLevel", access), new XElement("doorEffect", door), new XElement("timerLength", ExtensionDataRecoverF(timer)), new XElement("frequency", freq),
                    new XElement("unlimitedAmmo", unl ? "true" : "false"), new XElement("peaceKeeper", peace ? "true" : "false"), new XElement("autoTurretWeapon", weapon),
                    new XElement("branchAmount", branch), new XElement("targetCounterNumber", target), new XElement("rcIdentifier", rc),
                    new XElement("counterPassthrough", pass ? "true" : "false"), new XElement("floors", floors), new XElement("phoneName", phone),
                    ppt > 0 ? new XElement("rbPressPowerTime", ExtensionDataRecoverF(ppt)) : null, ppa > 0 ? new XElement("rbPressPowerAmount", ppa) : null, marks.Length > 0 ? new XElement("rbBookmarks", marks) : null,
                    stat >= 0 ? new XElement("rbStatic", stat == 1 ? "true" : "false") : null, doorAt.Length > 0 ? new XElement("rbDoor", doorAt) : null);
                ents.Add(e); nIo++;
            }
            if (nIo > 0) newMaps.Add(("ioentitydata", ExtensionDataRecoverXml(new XElement("SerializedIOData", new XAttribute(IoAccessMarker, "0"), ents))));
        }

        // profiles the recovered containers name: out of the block into the loot / vending data
        List<byte[]> TakeProfiles(string block, HashSet<string> names)
        {
            var got = new List<byte[]>();
            if (names.Count == 0 || Get(block) is not byte[] old) return got;
            var raws = PdProto.Fields(old, 1); var keep = new List<byte[]>();
            foreach (var r in raws) (names.Contains(PdProto.Read<ExtensionNamed>(r)?.Filename ?? "") ? got : keep).Add(r);
            if (got.Count > 0) { if (keep.Count == 0) plain.RemoveAll(e => e.name == block); else PdSetBlock(plain, block, PdProto.ReplaceField(old, 1, keep)); }
            return got;
        }
        if (lootIn)
        {
            var ents = new XElement("entities");
            foreach (var p in TakeProfiles(ProtectedData.LootProfiles, lootProfiles).Select(PdProto.Read<PdLootProfile>).Where(p => p != null))
                ents.Add(new XElement("LootableContainerData", new XElement("filename", p.Filename),
                    new XElement("items", p.Items.Select(it => new XElement("LootableItemData", new XElement("shortname", it.Shortname ?? ""), new XElement("minimum", it.Minimum), new XElement("maximum", it.Maximum), new XElement("blueprint", it.Blueprint ? "true" : "false"),
                        // skin, name, text, condition and pick weight → the item details (shown and edited in Item Details; written back on save)
                        LootItemDetailsXmlEl(LootItemDetailsStr(new ItemX
                        {
                            Skin = it.SkinId, Name = it.ItemName, Text = it.ItemText,
                            Cond = it.MaxCondition < 0.995f ? Mathf.Clamp(Mathf.RoundToInt(it.MaxCondition * 100f), 1, 99) : it.MinCondition < 0.995f ? 100 : 0,
                            CondMin = it.MinCondition < it.MaxCondition - 0.005f ? Mathf.Clamp(Mathf.RoundToInt(it.MinCondition * 100f), 1, 100) : 0,
                            Weight = Mathf.Abs(it.Weight - 1f) > 0.0001f ? it.Weight : null,
                        }))))),
                    new XElement("respawnRateMin", p.RespawnMin), new XElement("respawnRateMax", p.RespawnMax), new XElement("refreshRateMin", p.RefreshMin), new XElement("refreshRateMax", p.RefreshMax),
                    new XElement("spawnAmountMin", p.AmountMin), new XElement("spawnAmountMax", p.AmountMax)));
            if (ents.HasElements) newMaps.Add(("lootcontainerdata", ExtensionDataRecoverXml(new XElement("SerializedLootableContainerData", ents))));
        }
        if (vendIn)
        {
            var ents = new XElement("entities");
            foreach (var p in TakeProfiles(ProtectedData.VendingProfiles, vendProfiles).Select(PdProto.Read<PdVendProfile>).Where(p => p != null))
                ents.Add(new XElement("VendingContainerData", new XElement("filename", p.Filename),
                    new XElement("items", p.Items.Select(it => new XElement("VendingItemData", new XElement("sellItemShortname", it.Sell ?? ""), new XElement("sellItemAmount", it.SellAmount), new XElement("sellItemBlueprint", it.SellBp ? "true" : "false"),
                        new XElement("currencyItemShortname", it.Currency ?? ""), new XElement("currencyItemAmount", it.CurrencyAmount), new XElement("currencyItemBlueprint", it.CurrencyBp ? "true" : "false"), new XElement("weight", it.Weight),
                        // stock, refill and random prices have no field in the older vending data: kept in the item details, written back on save
                        LootItemDetailsXmlEl(LootItemDetailsStr(new ItemX
                        {
                            Stock = it.MaxStock != -1 ? it.MaxStock : null, Refill = it.RefillAmount != 1 ? it.RefillAmount : null, RefillDelay = Mathf.Abs(it.RefillDelay - 10f) > 0.0001f ? it.RefillDelay : null,
                            RndPrice = it.RandomPrice, PriceMin = it.MinPrice, PriceMax = it.MaxPrice, LowChance = it.LowPriceChance, LowMin = it.LowPriceMin, LowMax = it.LowPriceMax,
                        }))))),
                    p.NoDynamicPrice ? new XElement("rbNoDynamicPrice", "true") : null));
            if (ents.HasElements) newMaps.Add(("vendingdata", ExtensionDataRecoverXml(new XElement("SerializedVendingContainerData", ents))));
        }
        if (npcs.Count > 0)
            newMaps.Add(("npcspawnpoints", ExtensionDataRecoverXml(new XElement("SerializedNPCData", new XElement("npcSpawners", npcs.Select(o =>
            {
                double rmin = PdNum(PdProp(o, "RespawnDelayMin")), rmax = PdNum(PdProp(o, "RespawnDelayMax"));
                double hp = PdNum(PdProp(o, "Health")), dmg = PdNum(PdProp(o, "DamageScale")), aim = PdNum(PdProp(o, "AimConeScale")); string corpse = PdStr(o, "CorpseLoot")?.Trim();
                return new XElement("SerializedNPCSpawner", new XElement("npcType", System.Array.IndexOf(ExtensionDataNpcPrefabs, PdStr(o, "Prefab"))), new XElement("respawnMin", (int)rmin), new XElement("respawnMax", (int)System.Math.Max(rmin, rmax)),
                    ExtensionDataRecoverVec("position", PdVec(PdProp(o, "Position"))), new XElement("category", "Decor"),
                    hp > 0 ? new XElement("rbHealth", ExtensionDataRecoverF(hp)) : null, dmg > 0 && dmg != 1 ? new XElement("rbDamageScale", ExtensionDataRecoverF(dmg)) : null,
                    aim > 0 ? new XElement("rbAimCone", ExtensionDataRecoverF(aim)) : null, !string.IsNullOrEmpty(corpse) ? new XElement("rbCorpseLoot", corpse) : null);
            }))))));
        if (vehicles.Count > 0) newMaps.Add(("vehiclespawnpoints", ExtensionDataRecoverXml(new XElement("SerializedVehicleData", new XElement("vehicles", vehicles)))));

        // the entity list without the recovered records; blob names follow the new prefab count
        string json = arr.ToJsonString(PdJsonOpts);
        if (wrapped) json = JsonValue.Create(json).ToJsonString(PdJsonOpts);
        PdSetBlock(plain, ProtectedData.Entities, System.Text.Encoding.UTF8.GetBytes(json));
        int newCount = w.prefabs.Count;
        if (newCount != oldCount)
            foreach (var m in w.maps)
                if (m?.name != null && m.name.Length >= 24 && BlobCrypto.DecryptName(m.name, oldCount) is string id) m.name = BlobCrypto.EncryptName(id, newCount);
        foreach (var (id, data) in newMaps) w.maps.Add(new MapData { name = BlobCrypto.EncryptName(id, newCount), data = data });
        _loadedPrefabCount = newCount;
        ExtensionDataRecoverRecovered = take.Count + npcs.Count;
        ExtensionDataRecoverInfo = $"{ExtensionDataRecoverRecovered} record(s): {added} prefab(s) added, {reused} already placed; IO {nIo}, loot {nLoot}, vending {nVend}, vehicles {nVeh}, NPC spawners {npcs.Count}, signs with pictures {nSign}; {arr.Count} record(s) left in the block";
        GD.Print($"[extrecover] entity records → prefabs and map data: {ExtensionDataRecoverInfo}");
    }

    // Hook (BuildWorldAsync, after LoadMapExt): pictures of recovered signs; the one-line notice about what the file lacks.
    void ExtensionDataRecoverAfterExt()
    {
        int n = 0;
        foreach (var s in _extensionDataRecoverSigns)
        {
            var ins = instances.FirstOrDefault(i => i.MapIndex == s.Index && InstAlive(i));
            if (ins == null || !IsExtInst(ins)) continue;
            if (SignImageUrlApplyRecord(ins, s.Urls, s.Images)) n++;   // SignImageUrl.cs
        }
        if (_extensionDataRecoverSigns.Count > 0) GD.Print($"[extrecover] {n}/{_extensionDataRecoverSigns.Count} recovered sign(s) got their pictures / image URLs");
        _extensionDataRecoverSigns.Clear();
        SignImageUrlEnsureTick();   // URL pictures still to download
        if (ExtensionDataRecoverRecovered > 0 && _world != null && FindExtBlob(_world, _loadedPrefabCount) == null)
        {
            ExtensionDataRecoverNotice = $"Recovered {ExtensionDataRecoverRecovered} entities from the map's entity data. Rust Build extras (sign pictures, skins, lock codes, building blocks, teleport doors and other Rust Build settings) are not in this file: the other editor did not keep them.";
            Notify(ExtensionDataRecoverNotice, LogWarn);
        }
    }
}
