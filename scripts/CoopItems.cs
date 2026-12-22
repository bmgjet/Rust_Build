using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using RustBuild.MapIO;

namespace RustBuild;

// Co-op protocol 5 (Coop.cs / CoopSync.cs have the transport and the prefab / terrain sync):
//   • Per-item merge for paths and entity data. Items: every road / river / rail / powerline (world.paths), the ocean
//     path, each APC route (nodes + interest nodes), each NPC spawner, vehicle, loot preset, vending container and IO
//     entity. Each item has a network id ("<peer>:i<n>"; the host sends the ids of everything in its snapshot, in save
//     order). An editor sends only the items that differ from its shadow plus the removed ids, with the usual
//     [origin][sequence] header, so two people editing different items at the same time both keep their edits; an item
//     changed here but not sent yet is kept over a remote update of the same item (ours reaches the host after it).
//     Entity records travel as their XML elements (exactly what the map file stores) and the merged list goes through
//     the normal blob loaders; entity undo/redo swaps in clones, so ids follow by content, then by list position.
//   • Custom topology: one item per layer (name, resolution, topology names); its cells keep going as terrain tiles.
//   • Session end: the host finishes any half-sent frame, sends Bye and waits (≤ 1.5 s) for the editors to hang up
//     before it closes — closing with unread data sends a TCP reset and the editor showed "lost connection". Kicked or
//     rejected editors get the same grace (linger list). A clean hang-up without Bye reads as "the host ended the session".
//   • Map password: see CoopTrustedLoad below.
public partial class Main
{
    static readonly string[] CoopItemKinds = { "paths", "ocean", "apc", "npc", "vehicle", "loot", "vending", "io", "ch47", "locks", "tpdoor", "cargo", "crate", "bskin", "dig", "boombox", "uwlab", "tropic", "loadout", "spawnpop", "skin37" };   // tropic: TropicalMap.cs; loadout / spawnpop: SpawnLoadout.cs / SpawnPopulations.cs; skin37: CustomImages.cs
    static bool CoopIsPathKind(string k) => k is "paths" or "ocean" or "apc" or "ch47" or "cargo" or "crate";
    System.Runtime.CompilerServices.ConditionalWeakTable<object, string> _coopItemIds = new();
    static long _coopItemSerial;   // never reset: new ids stay unique for the editor's lifetime
    sealed class CoopItemShadow { public List<string> Order = new(); public Dictionary<string, ulong> H = new(); }
    readonly Dictionary<string, CoopItemShadow> _coopItemShadow = new();
    readonly Dictionary<string, string> _coopCtShadow = new();   // custom topology: layer name → signature as last sent / received
    int _coopItemsKept;
    string _coopLastMapFile;
    List<(string kind, List<string> ids)> _coopSnapItemIds;

    void CoopItemsReset()
    {
        _coopItemIds = new(); _coopItemShadow.Clear(); _coopCtShadow.Clear(); _coopSnapItemIds = null; _coopPwSent = null; _coopLastMapFile = null;
    }

    CoopItemShadow CoopShadow(string kind)
    {
        if (!_coopItemShadow.TryGetValue(kind, out var s)) _coopItemShadow[kind] = s = new CoopItemShadow();
        return s;
    }

    static byte[] Utf8(string s) => System.Text.Encoding.UTF8.GetBytes(s ?? "");
    static string Utf8s(byte[] b) => System.Text.Encoding.UTF8.GetString(b ?? System.Array.Empty<byte>());

    // ---------------------------------------------------------------- items of a kind
    List<object> CoopEntityObjects(string kind) => kind switch
    {
        "npc" => _npc.Cast<object>().ToList(),
        "vehicle" => _vehicle.Cast<object>().ToList(),
        "loot" => _loot?.Cast<object>().ToList() ?? new List<object>(),
        "vending" => _vending?.Cast<object>().ToList() ?? new List<object>(),
        "io" => _io.Where(RecLive).Cast<object>().ToList(),   // records of deleted prefabs are not written (BuildIOXml)
        _ => new List<object>(),
    };

    XElement CoopApcEl(PathViz pv)
    {
        var e = new XElement("SerializedAPCPath", new XElement("nodes", (pv.Data.nodes ?? System.Array.Empty<VectorData>()).Select(VdEl)));
        if (pv.InterestNodesRaw != null) e.Add(new XElement(pv.InterestNodesRaw));
        return e;
    }

    // Objects of a kind with their bytes, in save order.
    List<(object o, byte[] d)> CoopItemsRaw(string kind)
    {
        var l = new List<(object, byte[])>();
        if (_world == null) return l;
        try
        {
            switch (kind)
            {
                case "paths":
                    foreach (var pd in _world.paths ?? new List<PathData>()) { using var ms = new MemoryStream(); ProtoBuf.Serializer.Serialize(ms, pd); l.Add((pd, ms.ToArray())); }
                    break;
                case "ocean": if (_oceanViz?.Data?.nodes != null) l.Add((_oceanViz, BuildOceanXml())); break;
                case "apc": foreach (var pv in _apcVizes) l.Add((pv, Utf8(CoopApcEl(pv).ToString(SaveOptions.DisableFormatting)))); break;
                case "ch47": if (ChRouteBytes() is byte[] cb) l.Add((Ch47Route, cb)); break;   // Ch47Route.cs
                case "tpdoor": if (CoopTpDoorBytes() is byte[] tb) l.Add((_tpLinks, tb)); break;   // TeleportDoors.cs
                case "dig": if (CoopDigBytes() is byte[] db) l.Add((_digAreas, db)); break;   // DigLoot.cs
                case "locks": l.AddRange(CoopLockItems()); break;   // DoorLocks.cs: code lock codes
                case "cargo": if (CoopCargoAdvBytes() is byte[] gb) l.Add((_ca, gb)); break;   // CargoAdvanced.cs
                case "crate": l.AddRange(CoopCrateItems()); break;   // CrateEvent.cs
                case "bskin": l.AddRange(CoopBskinItems()); break;   // BuildingSkins.cs: building skins + wallpapers
                case "uwlab": l.AddRange(CoopUwItems()); break;   // UnderwaterLabsBuild.cs: underwater lab records
                case "boombox": if (CoopBoomboxBytes() is byte[] bb) l.Add((_bbSets, bb)); break;   // BoomboxStations.cs
                case "tropic": if (CoopTropicBytes() is byte[] trb) l.Add((CoopTropicKey, trb)); break;   // TropicalMap.cs
                case "loadout": if (CoopLoBytes() is byte[] lob) l.Add((CoopLoKey, lob)); break;   // SpawnLoadout.cs
                case "spawnpop": if (CoopSpBytes() is byte[] spb) l.Add((CoopSpKey, spb)); break;   // SpawnPopulations.cs
                case "skin37": if (CustomImagesBytes() is byte[] skb) l.Add(("skin37", skb)); break;   // CustomImages.cs
                default:
                {
                    var xml = CoopEntityBytes(kind);   // first: IO records follow moved prefabs
                    var objs = CoopEntityObjects(kind);
                    if (xml.Length == 0) break;
                    var els = XDocument.Parse(Utf8s(xml)).Root?.Elements().FirstOrDefault()?.Elements().ToList() ?? new List<XElement>();
                    if (els.Count != objs.Count) GD.PrintErr($"[coop] {kind}: {els.Count} records written for {objs.Count} in the editor");
                    for (int i = 0; i < els.Count && i < objs.Count; i++) l.Add((objs[i], Utf8(els[i].ToString(SaveOptions.DisableFormatting))));
                    break;
                }
            }
        }
        catch (System.Exception ex) { GD.PrintErr($"[coop] items {kind}: {ex.Message}"); }
        return l;
    }

    struct CoopItem { public string Id; public object O; public byte[] D; public ulong H; }

    // Items with their network ids: the object's id; objects replaced by clones (entity undo / redo) take the id of a
    // shadow item with the same content, then of the shadow item at the same position; anything else is new.
    List<CoopItem> CoopItems(string kind)
    {
        var raw = CoopItemsRaw(kind);
        var sh = CoopShadow(kind);
        var res = new CoopItem[raw.Count];
        var claimed = new HashSet<string>(); var pending = new List<int>();
        for (int i = 0; i < raw.Count; i++)
        {
            var (o, d) = raw[i];
            res[i] = new CoopItem { O = o, D = d, H = CoopHash64(d) };
            string id = kind is "ocean" or "ch47" or "tpdoor" or "cargo" or "dig" or "boombox" or "tropic" or "loadout" or "spawnpop" or "skin37" ? kind : kind == "locks" ? CoopLockId(o) : kind == "bskin" ? CoopBskinId(o) : kind == "uwlab" ? CoopUwId(o) : _coopItemIds.TryGetValue(o, out var x) ? x : null;
            if (id != null && claimed.Add(id)) res[i].Id = id; else pending.Add(i);
        }
        if (pending.Count > 0)
        {
            var free = sh.Order.Where(id => !claimed.Contains(id) && sh.H.ContainsKey(id)).ToList();
            var rest = new List<int>();
            foreach (int i in pending)
            {
                int k = free.FindIndex(id => sh.H[id] == res[i].H);
                if (k >= 0) { res[i].Id = free[k]; free.RemoveAt(k); } else rest.Add(i);
            }
            foreach (int i in rest)
            {
                string id = i < sh.Order.Count && free.Contains(sh.Order[i]) ? sh.Order[i] : $"{_coopPeerId}:i{++_coopItemSerial}";
                free.Remove(id); res[i].Id = id;
            }
            foreach (int i in pending) { claimed.Add(res[i].Id); _coopItemIds.AddOrUpdate(res[i].O, res[i].Id); }
        }
        return res.ToList();
    }

    void CoopSetShadow(string kind, List<CoopItem> cur)
    {
        var sh = CoopShadow(kind);
        sh.Order = cur.Select(c => c.Id).ToList(); sh.H = cur.ToDictionary(c => c.Id, c => c.H);
    }

    void CoopInitItemShadows()
    {
        _coopItemShadow.Clear();
        foreach (var k in CoopItemKinds) CoopSetShadow(k, CoopItems(k));
        _coopCtShadow.Clear();
        foreach (var c in _customTopo) if (c.name != null) _coopCtShadow[c.name] = CoopCtSig(c);
    }

    ulong CoopItemsHash(string kind)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in CoopItems(kind).OrderBy(c => c.Id, System.StringComparer.Ordinal)) sb.Append(c.Id).Append('=').Append(c.H.ToString("x")).Append('\n');
        return CoopHashStr(sb.ToString());
    }

    // ---------------------------------------------------------------- local diff → message
    void CoopScanItems(string kind)
    {
        var cur = CoopItems(kind); var sh = CoopShadow(kind);
        var up = new List<(string id, byte[] d)>();
        foreach (var c in cur) if (!sh.H.TryGetValue(c.Id, out var h) || h != c.H) up.Add((c.Id, c.D));
        var ids = new HashSet<string>(cur.Select(c => c.Id));
        var rm = sh.H.Keys.Where(k => !ids.Contains(k)).ToList();
        CoopSetShadow(kind, cur);
        if (up.Count > 0 || rm.Count > 0) CoopBroadcastEdit(CoopIsPathKind(kind) ? CoopMsg.Paths : CoopMsg.Entity, CoopEncodeItems(kind, up, rm, false));
    }

    // Body: kind, flags (1 = full list: everything else goes), deflated [updates (id, bytes)][removed ids].
    static byte[] CoopEncodeItems(string kind, List<(string id, byte[] d)> up, List<string> rm, bool full)
    {
        var raw = Bytes(w => { w.Write(up.Count); foreach (var (id, d) in up) { w.Write(id); w.Write(d.Length); w.Write(d); } w.Write(rm.Count); foreach (var id in rm) w.Write(id); });
        var z = Deflate(raw);
        return Bytes(w => { w.Write(kind); w.Write((byte)(full ? 1 : 0)); w.Write(z.Length); w.Write(z); });
    }

    void CoopSendFullItems(CoopPeer p, string kind)
    {
        var cur = CoopItems(kind);
        CoopSend(p, CoopIsPathKind(kind) ? CoopMsg.Paths : CoopMsg.Entity, CoopEditFrame(0, 0, CoopEncodeItems(kind, cur.Select(c => (c.Id, c.D)).ToList(), new List<string>(), true)));
    }

    // ---------------------------------------------------------------- apply remote items
    sealed class CoopMerge { public string Id; public byte[] D; public object O; public bool Changed; }

    void CoopApplyItems(byte[] body)
    {
        string kind; bool full; var up = new List<(string id, byte[] d)>(); var rm = new List<string>();
        using (var r = new BinaryReader(new MemoryStream(body)))
        {
            kind = r.ReadString(); full = (r.ReadByte() & 1) != 0; int zl = r.ReadInt32();
            using var rr = new BinaryReader(new MemoryStream(Inflate(r.ReadBytes(zl))));
            int nu = rr.ReadInt32(); for (int i = 0; i < nu; i++) { string id = rr.ReadString(); up.Add((id, rr.ReadBytes(rr.ReadInt32()))); }
            int nr = rr.ReadInt32(); for (int i = 0; i < nr; i++) rm.Add(rr.ReadString());
        }
        if (!CoopItemKinds.Contains(kind) || _world == null) return;
        var cur = CoopItems(kind); var sh = CoopShadow(kind);
        var mine = full ? new HashSet<string>() : new HashSet<string>(cur.Where(c => !sh.H.TryGetValue(c.Id, out var h) || h != c.H).Select(c => c.Id));   // changed here, not sent yet
        var merged = cur.Select(c => new CoopMerge { Id = c.Id, D = c.D, O = c.O }).ToList();
        var byId = merged.ToDictionary(m => m.Id);
        int changed = 0, kept = 0;
        var upIds = new HashSet<string>();
        foreach (var (id, d) in up)
        {
            upIds.Add(id);
            sh.H[id] = CoopHash64(d);
            if (mine.Contains(id)) { kept++; continue; }
            if (byId.TryGetValue(id, out var m)) { if (!m.D.AsSpan().SequenceEqual(d)) { m.D = d; m.Changed = true; changed++; } }
            else { m = new CoopMerge { Id = id, D = d, Changed = true }; merged.Add(m); byId[id] = m; changed++; }
        }
        var gone = new HashSet<string>();
        foreach (var id in rm) { sh.H.Remove(id); if (mine.Contains(id)) kept++; else if (byId.ContainsKey(id)) gone.Add(id); }   // kept: goes back to the host as an add
        if (full)
        {
            foreach (var m in merged) if (!upIds.Contains(m.Id)) gone.Add(m.Id);
            foreach (var k in sh.H.Keys.Where(k => !upIds.Contains(k)).ToList()) sh.H.Remove(k);
        }
        var removed = merged.Where(m => gone.Contains(m.Id)).ToList();
        merged.RemoveAll(m => gone.Contains(m.Id));
        if (changed > 0 || removed.Count > 0)
        {
            try { CoopRebuildItems(kind, merged, removed); }
            catch (System.Exception ex) { GD.PrintErr($"[coop] apply {kind}: {ex}"); }
        }
        sh.Order = merged.Select(m => m.Id).ToList();
        _coopItemsKept += kept; _coopApplied += changed + removed.Count;
        if (changed + removed.Count > 0) GD.Print($"[coop] {kind}: {changed} item(s) updated, {removed.Count} removed{(full ? " (full list)" : "")}");
        if (kept > 0) GD.Print($"[coop] kept {kept} local {kind} change(s) over a remote update");
    }

    void CoopRebuildItems(string kind, List<CoopMerge> merged, List<CoopMerge> removed)
    {
        switch (kind)
        {
            case "paths": CoopRebuildPaths(merged, removed); break;
            case "ocean": CoopRebuildOcean(merged); break;
            case "apc": CoopRebuildApc(merged, removed); break;
            case "ch47": CoopRebuildCh(merged); break;
            case "tpdoor": CoopRebuildTpDoor(merged); break;   // TeleportDoors.cs
            case "dig": CoopRebuildDig(merged); break;   // DigLoot.cs
            case "locks": CoopRebuildLocks(merged, removed); break;   // DoorLocks.cs
            case "cargo": CoopRebuildCargoAdv(merged); break;   // CargoAdvanced.cs
            case "crate": CoopRebuildCrate(merged, removed); break;   // CrateEvent.cs
            case "bskin": CoopRebuildBskin(merged, removed); break;   // BuildingSkins.cs
            case "uwlab": CoopRebuildUw(merged, removed); break;   // UnderwaterLabsBuild.cs
            case "boombox": CoopRebuildBoombox(merged); break;   // BoomboxStations.cs
            case "tropic": CoopRebuildTropic(merged); break;   // TropicalMap.cs
            case "loadout": CoopRebuildLo(merged); break;   // SpawnLoadout.cs
            case "spawnpop": CoopRebuildSp(merged); break;   // SpawnPopulations.cs
            case "skin37": CoopRebuildSkin(merged); break;   // CustomImages.cs
            default: CoopRebuildEntities(kind, merged); break;
        }
    }

    void CoopDetachPath(PathViz pv)
    {
        if (pv == null) return;
        if (_selPath == pv) DeselectPath();
        _pathVizes.Remove(pv);
        if (pv.Mesh != null && GodotObject.IsInstanceValid(pv.Mesh) && pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh);   // kept alive: a local undo may bring it back
    }

    void CoopRefreshPathViz(PathViz pv)
    {
        if (pv.Mesh != null && GodotObject.IsInstanceValid(pv.Mesh) && !pv.Mesh.IsInsideTree() && _pathsRoot != null) _pathsRoot.AddChild(pv.Mesh);
        if (!_pathVizes.Contains(pv)) _pathVizes.Add(pv);
        if (pv.Mesh != null) pv.Mesh.Visible = true;
        RebuildPathViz(pv);
        if (_selPath == pv && !_nodeDragging) { int sn = _selNode; SelectPath(pv); if (sn >= 0 && sn < (pv.Data.nodes?.Length ?? 0)) _selNode = sn; }
    }

    // Roads / rivers / rails / powerlines: changed paths are updated in place (undo steps keep their PathData), new ones
    // appended, removed ones detached.
    void CoopRebuildPaths(List<CoopMerge> merged, List<CoopMerge> removed)
    {
        foreach (var m in removed)
            if (m.O is PathData pd) { _world.paths.Remove(pd); CoopDetachPath(_pathVizes.Find(v => v.BlobKind == 0 && v.Data == pd)); }
        foreach (var m in merged)
        {
            if (!m.Changed) continue;
            PathData nd; using (var ms = new MemoryStream(m.D)) nd = ProtoBuf.Serializer.Deserialize<PathData>(ms);
            if (m.O is PathData pd)
            {
                foreach (var f in typeof(PathData).GetFields()) f.SetValue(pd, f.GetValue(nd));
                var pv = _pathVizes.Find(v => v.BlobKind == 0 && v.Data == pd);
                if (pv != null) CoopRefreshPathViz(pv); else MakePathViz(pd, _world.paths.IndexOf(pd));
            }
            else
            {
                _world.paths.Add(nd); _coopItemIds.AddOrUpdate(nd, m.Id); m.O = nd;
                MakePathViz(nd, _world.paths.Count - 1);
            }
        }
        try { RefreshPathTools2(); } catch { }
    }

    void CoopRebuildOcean(List<CoopMerge> merged)
    {
        var m = merged.FirstOrDefault();
        if (m == null) { if (_oceanViz != null) { CoopDetachPath(_oceanViz); _oceanViz = null; _oceanDirty = true; } return; }
        var vd = XDocument.Parse(Utf8s(m.D)).Root?.Element("vectorData");
        var nodes = vd != null ? ParseVectorDataListToVD(vd).ToArray() : System.Array.Empty<VectorData>();
        if (_oceanViz != null) { _oceanViz.Data.nodes = nodes; CoopRefreshPathViz(_oceanViz); }
        else _oceanViz = AddBlobPathViz(new PathData { name = "Ocean path", spline = true, width = 6f, nodes = nodes }, 1, null, -1);
        _oceanDirty = true;
    }

    void CoopRebuildApc(List<CoopMerge> merged, List<CoopMerge> removed)
    {
        foreach (var m in removed) if (m.O is PathViz pv) { CoopDetachPath(pv); _apcVizes.Remove(pv); _pedInterestNodes.Remove(pv); }
        foreach (var m in merged)
        {
            if (!m.Changed) continue;
            var el = XElement.Parse(Utf8s(m.D));
            var nodes = el.Element("nodes") is XElement ne ? ParseVectorDataListToVD(ne).ToArray() : System.Array.Empty<VectorData>();
            var interest = el.Element("interestNodes") is XElement ie ? new XElement(ie) : null;
            if (m.O is PathViz pv)
            {
                pv.Data.nodes = nodes; pv.InterestNodesRaw = interest; _pedInterestNodes.Remove(pv);
                if (!_apcVizes.Contains(pv)) _apcVizes.Add(pv);
                CoopRefreshPathViz(pv);
                if (_selPath == pv) PedRefreshInterest(true);
            }
            else
            {
                var nv = AddBlobPathViz(new PathData { name = $"APC path {_apcVizes.Count}", spline = true, width = 3f, nodes = nodes }, 2, interest, _apcVizes.Count);
                _apcVizes.Add(nv); _coopItemIds.AddOrUpdate(nv, m.Id); m.O = nv;
            }
        }
        _apcDirty = true;
    }

    static readonly Dictionary<string, (string root, string list)> CoopEntityXmlShell = new()
    {
        ["npc"] = ("SerializedNPCData", "npcSpawners"), ["vehicle"] = ("SerializedVehicleData", "vehicles"),
        ["loot"] = ("SerializedLootableContainerData", "entities"), ["vending"] = ("SerializedVendingContainerData", "entities"),
        ["io"] = ("SerializedIOData", "entities"),
    };

    // Merged records → the kind's blob XML → the normal loader; the loaded objects take the merged ids in order.
    void CoopRebuildEntities(string kind, List<CoopMerge> merged)
    {
        byte[] xml = System.Array.Empty<byte>();
        if (merged.Count > 0)
        {
            var (rootName, listName) = CoopEntityXmlShell[kind];
            var root = new XElement(rootName,
                new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
                new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"),
                new XElement(listName, merged.Select(m => XElement.Parse(Utf8s(m.D)))));
            xml = XmlToBytes(new XDocument(new XDeclaration("1.0", null, null), root));
        }
        var keep = kind == "io" ? _io.Where(r => !RecLive(r)).ToList() : null;
        CoopApplyEntity(kind, xml, keep);
        var objs = CoopEntityObjects(kind);
        if (objs.Count != merged.Count) GD.PrintErr($"[coop] {kind}: {objs.Count} records loaded from {merged.Count}");
        for (int i = 0; i < objs.Count && i < merged.Count; i++) _coopItemIds.AddOrUpdate(objs[i], merged[i].Id);
    }

    // ---------------------------------------------------------------- snapshot ids
    void CoopWriteSnapshotItemIds(BinaryWriter w)
    {
        w.Write(CoopItemKinds.Length);
        foreach (var k in CoopItemKinds) { var ids = CoopItems(k).Select(c => c.Id).ToList(); w.Write(k); w.Write(ids.Count); foreach (var id in ids) w.Write(id); }
    }

    void CoopReadSnapshotItemIds(BinaryReader r)
    {
        _coopSnapItemIds = new();
        if (r.BaseStream.Position >= r.BaseStream.Length) return;
        int n = r.ReadInt32();
        for (int i = 0; i < n; i++)
        {
            string k = r.ReadString(); int c = r.ReadInt32(); var l = new List<string>(c);
            for (int j = 0; j < c; j++) l.Add(r.ReadString());
            _coopSnapItemIds.Add((k, l));
        }
    }

    // After loading the host's snapshot: its ids onto the loaded items (same save order). A kind whose count differs
    // (something the loader skips) is asked for again as a full list.
    List<string> CoopAssignSnapshotItemIds()
    {
        var resync = new List<string>();
        if (_coopSnapItemIds == null) return resync;
        foreach (var (k, ids) in _coopSnapItemIds)
        {
            if (!CoopItemKinds.Contains(k)) continue;
            var raw = CoopItemsRaw(k);
            if (raw.Count != ids.Count) { GD.Print($"[coop] snapshot {k}: {raw.Count} loaded vs {ids.Count} sent — asking for the host's list"); resync.Add("i:" + k); continue; }
            for (int i = 0; i < raw.Count; i++) _coopItemIds.AddOrUpdate(raw[i].o, ids[i]);
        }
        _coopSnapItemIds = null;
        return resync;
    }

    // ---------------------------------------------------------------- custom topology layers (one item per layer)
    string CoopCtSig(CustomTopoLayer c) => CoopCtSig(c.res, c.layers);
    // coopload22: + the colour of every named bit (Terrain Painter colours are per bit name), so a colour change is sent too
    string CoopCtSig(int res, string[] ls) => $"{res}|{string.Join(",", ls ?? System.Array.Empty<string>())}|" +
        string.Join(",", (ls ?? System.Array.Empty<string>()).Where(n => !CustopUnused(n)).Select(n => _custopColors.TryGetValue(n.Trim(), out var c) ? c.ToHtml(false) : "-"));
    string CoopCustomTopoSig() => string.Join(";", _customTopo.Where(c => c.name != null).OrderBy(c => c.name, System.StringComparer.Ordinal).Select(c => c.name + "|" + CoopCtSig(c)));

    static void CoopWriteCtLayer(BinaryWriter w, CustomTopoLayer c)
    {
        w.Write(c.name ?? ""); w.Write(c.res);
        var ls = c.layers ?? System.Array.Empty<string>(); w.Write(ls.Length); foreach (var l in ls) w.Write(l ?? "");
        var raw = c.grid != null ? MemoryMarshal.AsBytes(c.grid.AsSpan()).ToArray() : System.Array.Empty<byte>();
        var z = Deflate(raw); w.Write(raw.Length); w.Write(z.Length); w.Write(z);
    }

    // [flags: 1 full][layers added / changed (with cells)][removed names]
    // [colours: name, has colour, RGB of each named bit of the sent layers] (coopload22; older readers stop before it)
    byte[] CoopEncodeCustomTopo(List<CustomTopoLayer> up, List<string> rm, bool full) =>
        Bytes(w =>
        {
            w.Write((byte)(full ? 1 : 0)); w.Write(up.Count); foreach (var c in up) CoopWriteCtLayer(w, c); w.Write(rm.Count); foreach (var n in rm) w.Write(n);
            var names = up.SelectMany(c => c.layers ?? System.Array.Empty<string>()).Where(n => !CustopUnused(n)).Select(n => n.Trim()).Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();
            w.Write(names.Count);
            foreach (var n in names) { bool has = _custopColors.TryGetValue(n, out var c); w.Write(n); w.Write(has); w.Write(has ? c.ToRgba32() : 0u); }
        });
    byte[] CoopEncodeCustomTopoFull() => CoopEncodeCustomTopo(_customTopo.Where(c => c.name != null).ToList(), new List<string>(), true);

    void CoopScanCustomTopo()
    {
        var up = _customTopo.Where(c => c.name != null && (!_coopCtShadow.TryGetValue(c.name, out var s) || s != CoopCtSig(c))).ToList();
        var names = new HashSet<string>(_customTopo.Where(c => c.name != null).Select(c => c.name));
        var rm = _coopCtShadow.Keys.Where(n => !names.Contains(n)).ToList();
        if (up.Count == 0 && rm.Count == 0) return;
        foreach (var n in rm) _coopCtShadow.Remove(n);
        foreach (var c in up) { _coopCtShadow[c.name] = CoopCtSig(c); if (c.grid != null) _coopLayerShadow["c:" + c.name] = MemoryMarshal.AsBytes(c.grid.AsSpan()).ToArray(); CoopLayerTouched("c:" + c.name); }
        CoopBroadcastEdit(CoopMsg.CustomTopo, CoopEncodeCustomTopo(up, rm, false));
    }

    void CoopApplyCustomTopo(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        bool full = (r.ReadByte() & 1) != 0;
        string active = _activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count ? _customTopo[_activeCustomTopo].name : null;
        var mine = full ? new HashSet<string>() : new HashSet<string>(_customTopo.Where(c => c.name != null && (!_coopCtShadow.TryGetValue(c.name, out var s) || s != CoopCtSig(c))).Select(c => c.name)
            .Concat(_coopCtShadow.Keys.Where(k => !_customTopo.Any(c => c.name == k))));   // added / changed / deleted here, not sent yet
        var got = new HashSet<string>(); int applied = 0, kept = 0;
        int n = r.ReadInt32();
        var recs = new List<(string name, int res, string[] ls, int rawLen, byte[] z)>(n);
        for (int i = 0; i < n; i++)
        {
            string name = r.ReadString(); int res = r.ReadInt32();
            int nl = r.ReadInt32(); var ls = new string[nl]; for (int k = 0; k < nl; k++) ls[k] = r.ReadString();
            int rawLen = r.ReadInt32(), zl = r.ReadInt32(); recs.Add((name, res, ls, rawLen, r.ReadBytes(zl)));
        }
        int nr = r.ReadInt32(); var rm = new List<string>(nr);
        for (int i = 0; i < nr; i++) rm.Add(r.ReadString());
        // coopload22: bit colours (names of layers changed here and not sent yet keep ours)
        bool colours = false;
        if (r.BaseStream.Position < r.BaseStream.Length)
        {
            var myNames = new HashSet<string>(_customTopo.Where(c => mine.Contains(c.name)).SelectMany(c => c.layers ?? System.Array.Empty<string>()).Where(x => !CustopUnused(x)).Select(x => x.Trim()), System.StringComparer.OrdinalIgnoreCase);
            int nc = r.ReadInt32();
            for (int i = 0; i < nc; i++)
            {
                string cn = r.ReadString(); bool has = r.ReadBoolean(); uint rgba = r.ReadUInt32();
                if (myNames.Contains(cn)) continue;
                bool had = _custopColors.TryGetValue(cn, out var old);
                if (has) { var c = new Color(rgba); if (!had || c.ToRgba32() != old.ToRgba32()) { _custopColors[cn] = c; colours = true; } }
                else if (had) { _custopColors.Remove(cn); colours = true; }
            }
        }
        foreach (var (name, res, ls, rawLen, z) in recs)
        {
            got.Add(name);
            _coopCtShadow[name] = CoopCtSig(res, ls);
            if (mine.Contains(name)) { kept++; continue; }
            var L = _customTopo.Find(c => c.name == name);
            if (L != null && L.res == res && L.grid != null && L.grid.Length * 4 == rawLen) { if (!L.layers.SequenceEqual(ls)) { L.layers = ls; applied++; } continue; }   // cells keep coming as tiles
            var raw = Inflate(z); var grid = new int[rawLen / 4];
            System.Buffer.BlockCopy(raw, 0, grid, 0, System.Math.Min(raw.Length, grid.Length * 4));
            if (L != null) { L.layers = ls; L.res = res; L.grid = grid; } else _customTopo.Add(new CustomTopoLayer { name = name, layers = ls, grid = grid, res = res });
            _coopLayerShadow["c:" + name] = MemoryMarshal.AsBytes(grid.AsSpan()).ToArray(); CoopLayerTouched("c:" + name);
            applied++;
        }
        if (full) { rm.AddRange(_customTopo.Where(c => c.name != null && !got.Contains(c.name)).Select(c => c.name)); foreach (var k in _coopCtShadow.Keys.Where(k => !got.Contains(k)).ToList()) _coopCtShadow.Remove(k); }
        foreach (var name in rm)
        {
            _coopCtShadow.Remove(name);
            if (mine.Contains(name)) { kept++; continue; }
            if (_customTopo.RemoveAll(c => c.name == name) > 0) { _coopLayerShadow.Remove("c:" + name); applied++; }
        }
        if (colours)   // shadows of untouched layers that share a recoloured name follow (they are not "changed here")
            foreach (var c in _customTopo) if (c.name != null && !mine.Contains(c.name) && _coopCtShadow.ContainsKey(c.name)) _coopCtShadow[c.name] = CoopCtSig(c);
        int ai = active != null ? _customTopo.FindIndex(c => c.name == active) : -1;
        _activeCustomTopo = ai >= 0 ? ai : _customTopo.Count > 0 ? System.Math.Clamp(_activeCustomTopo, 0, _customTopo.Count - 1) : -1;
        if (applied > 0 || colours)
        {
            _customTopoDirty = true; try { RefreshCustomTopoPanel(); } catch { } _coopApplied += applied;
            if (colours) { MarkLayerOverlayDirty(); _ovCtSig = null; if (_layerViewOn && _layerViewMode == 5) SetLayerView(5); }
            GD.Print($"[coop] custom topology: {applied} layer change(s){(colours ? ", colours updated" : "")}");
        }
        _coopItemsKept += kept;
    }

    // ---------------------------------------------------------------- session end without resets
    // Host stop: finish any half-sent frame, send Bye, then read until each editor hangs up (≤ 1.5 s) and close.
    void CoopCloseGracefully(List<CoopPeer> peers, byte[] bye)
    {
        var open = new List<StreamPeerTcp>();
        foreach (var p in peers)
        {
            try
            {
                p.Tcp.Poll();
                if (p.Tcp.GetStatus() != StreamPeerTcp.Status.Connected) continue;
                if (p.OutOff > 0 && p.Out.Count > 0) p.Tcp.PutData(p.Out.Peek().AsSpan(p.OutOff).ToArray());   // a frame half on the wire must end first
                p.Out.Clear(); p.OutOff = 0;
                if (p.Authed) p.Tcp.PutData(bye);
                open.Add(p.Tcp);
            }
            catch { }
        }
        CoopDrainClose(open, 1.5);
    }

    // Closing a socket that still has unread data sends a reset, which can destroy the last message before the other
    // side reads it. So: read (and drop) until the other side hangs up or the time is up, then close.
    static void CoopDrainClose(List<StreamPeerTcp> socks, double seconds)
    {
        ulong end = Time.GetTicksMsec() + (ulong)(seconds * 1000);
        while (socks.Count > 0 && Time.GetTicksMsec() < end)
        {
            for (int i = socks.Count - 1; i >= 0; i--)
            {
                bool alive; try { alive = CoopDrainOnce(socks[i]); } catch { alive = false; }
                if (!alive) { try { socks[i].DisconnectFromHost(); } catch { } socks.RemoveAt(i); }
            }
            if (socks.Count > 0) System.Threading.Thread.Sleep(5);
        }
        foreach (var t in socks) try { t.DisconnectFromHost(); } catch { }
    }

    static bool CoopDrainOnce(StreamPeerTcp t)
    {
        t.Poll();
        if (t.GetStatus() != StreamPeerTcp.Status.Connected) return false;
        int n = t.GetAvailableBytes();
        if (n > 0) t.GetPartialData(n);
        return true;
    }

    // Kicked / rejected editors: their socket stays open (draining) until they hang up after reading the reason.
    readonly List<(StreamPeerTcp t, double until)> _coopLinger = new();
    void CoopLinger(StreamPeerTcp t) => _coopLinger.Add((t, Time.GetTicksMsec() / 1000.0 + 3.0));
    void CoopLingerTick()
    {
        if (_coopLinger.Count == 0) return;
        double now = Time.GetTicksMsec() / 1000.0;
        for (int i = _coopLinger.Count - 1; i >= 0; i--)
        {
            var (t, until) = _coopLinger[i];
            bool alive; try { alive = CoopDrainOnce(t); } catch { alive = false; }
            if (!alive || now > until) { try { t.DisconnectFromHost(); } catch { } _coopLinger.RemoveAt(i); }
        }
    }

    // Window closed / quit while in a session: the others get a proper Bye.
    public override void _ExitTree()
    {
        if (CoopActive) CoopStop(_coopHost ? "the host closed the editor" : "left");
        foreach (var (t, _) in _coopLinger) try { t.DisconnectFromHost(); } catch { }
        _coopLinger.Clear();
    }

    // ---------------------------------------------------------------- map password in co-op
    // The password belongs to the host: only the host saves the shared file and only the host can set / change / remove
    // it. A snapshot is the map file as saved, so the standard `mappassword` blob (ASCII ROT13) travels exactly as the .map
    // stores it and in no other form. A joining editor is not asked for it (the session password admits them), never sees
    // it in the UI, and its own copies (Save As, autosave, map uploads) keep the host's blob verbatim (_mapPasswordLocked).
    // A change by the host goes live only to editors (the same blob bytes, so their copies stay protected); view-only
    // editors get the new protection only with the next map snapshot. An editor's map upload never changes the host's
    // password (CoopHostReloadUpload restores it).
    (string pw, bool locked)? _coopPwSent;

    bool CoopTrustedLoad(string path) =>
        (_coopClient && !string.IsNullOrEmpty(_coopSnapPath) && SamePath(path, _coopSnapPath)) || (_coopHost && IsCoopTempMap(path));

    void CoopClientPasswordOnLoad()
    {
        _mapPassword = null; _mapPasswordLocked = CoopFindBlob(PasswordBlobId) != null;
        RefreshMapPasswordWindow();
    }

    byte[] CoopPasswordBlobBytes() => _mapPasswordLocked ? CoopFindBlob(PasswordBlobId)?.data : string.IsNullOrEmpty(_mapPassword) ? null : EncodeMapPassword(_mapPassword);

    void CoopSendMapPw(CoopPeer p)
    {
        if (!_coopHost || p == null || !p.Authed || p.Closing || CoopRoleOf(p.Id) == CoopRole.Viewer || _world == null) return;
        var b = CoopPasswordBlobBytes();
        CoopSend(p, CoopMsg.MapPw, Bytes(w => { w.Write(b != null); w.Write(b?.Length ?? 0); if (b != null) w.Write(b); }));
    }

    // Per frame (CoopSyncTick): host password changes → editors; client remembers its map file (rotate after Save As).
    void CoopPwTick()
    {
        if (_coopClient && _coopReady && !_coopLoading) _coopLastMapFile = MapFile;
        if (!_coopHost || !_coopReady) return;
        var cur = (_mapPassword, _mapPasswordLocked);
        if (_coopPwSent == null) { _coopPwSent = cur; return; }
        if (_coopPwSent.Value == cur) return;
        _coopPwSent = cur; _coopStateVer++;   // the password travels inside the map file: the cached snapshot is stale
        int n = 0;
        foreach (var p in _coopPeers) if (p.Authed && !p.Closing && CoopRoleOf(p.Id) != CoopRole.Viewer) { CoopSendMapPw(p); n++; }
        GD.Print($"[coop] map password {(cur.Item1 != null || cur.Item2 ? "set" : "removed")}: protection sent to {n} editor(s); view-only editors get it with the next map");
    }

    void CoopSetPasswordBlob(byte[] b)
    {
        var old = CoopFindBlob(PasswordBlobId);
        if (old != null) _world.maps.Remove(old);
        if (b != null && b.Length > 0) _world.maps.Add(new MapData { name = BlobCrypto.EncryptName(PasswordBlobId, _loadedPrefabCount), data = b });
    }

    void CoopClientMapPw(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        bool has = r.ReadBoolean(); var b = r.ReadBytes(r.ReadInt32());
        if (_world == null || _coopLoading) return;
        CoopSetPasswordBlob(has ? b : null);
        _mapPassword = null; _mapPasswordLocked = has && b.Length > 0;
        RefreshMapPasswordWindow();
        GD.Print($"[coop] the host's map password protection is {(_mapPasswordLocked ? "on" : "off")}");
    }

    void CoopRestoreHostPassword(string pw, bool locked, byte[] blob)
    {
        if (_world == null) return;
        CoopSetPasswordBlob(locked ? blob : null);
        _mapPassword = pw; _mapPasswordLocked = locked;
        RefreshMapPasswordWindow();
    }
}
