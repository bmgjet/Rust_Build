using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant tools (Mcp.cs): per-entity settings, as the Entity Data window and the IO panel keep them. entity_info /
// entity_set read and change the skin, sign images, code lock code and loot respawn minutes of an entity (ExtRec + ExtOp,
// MapExt.cs; ExtImportImage for a picture file as Choose Image does, SignImageUrlTexture for a link as SignImageUrl.cs does,
// the angle as SignRotation.cs) and the IO settings of an IO entity (IOEntityRec, the fields IOBuildSettings shows in
// IOEdit.cs, parsed as EditIOField does). Ids are the same as prefab_query (NetIdOf). Every edit is one undo step labelled "AI: …".
public partial class Main
{
    // One IO setting: MCP key, the IOEntityRec field (GetIOField / IoEditFields name), value kind, which IO classes show it.
    sealed record McpIoField(string Key, string Field, string Kind, Func<string, bool> Applies, string Desc);
    static readonly McpIoField[] McpIoFields =
    {
        new("access_level", "accessLevel", "int", c => IOIs(c, "CardReader"), "card reader: 0 green, 1 blue, 2 red"),
        new("timer_length", "timerLength", "float", c => IOIs(c, "TimerSwitch") || IOIs(c, "PressButton") || IOIs(c, "CardReader"), "seconds: timer switch run time, button press time, card reader access time"),
        new("door_effect", "doorEffect", "int", c => IOIs(c, "DoorManipulator"), "door controller power action: 0 close, 1 open, 2 toggle"),
        new("frequency", "frequency", "int", c => IOIs(c, "RFBroadcaster") || IOIs(c, "RFReceiver"), "RF channel"),
        new("branch_amount", "branchAmount", "int", c => IOIs(c, "ElectricalBranch"), "power branched off"),
        new("counter_target", "targetCounterNumber", "int", c => IOIs(c, "PowerCounter"), "count that lets power through"),
        new("counter_passthrough", "counterPassthrough", "bool", c => IOIs(c, "PowerCounter"), "display mode: true passthrough, false counter"),
        new("unlimited_ammo", "unlimitedAmmo", "bool", c => IOIs(c, "AutoTurret"), "auto turret never runs out of ammo"),
        new("peacekeeper", "peaceKeeper", "bool", c => IOIs(c, "AutoTurret"), "auto turret only targets hostile players"),
        new("turret_weapon", "autoTurretWeapon", "string", c => IOIs(c, "AutoTurret"), "weapon item shortname, e.g. rifle.ak"),
        new("rc_identifier", "rcIdentifier", "string", c => IOIs(c, "CCTV_RC") || (c ?? "").Contains("CCTV"), "camera name for computer stations (unique)"),
        new("floors", "floors", "int", c => IOIs(c, "Elevator"), "elevator floors (1 or more)"),
        new("phone_name", "phoneName", "string", c => IOIs(c, "Telephone"), "name in the phone directory"),
        new("power_time", "pressPowerTime", "float", c => IOIs(c, "PressButton"), "button: seconds of power after a press (0 = the game's)"),
        new("power_amount", "pressPowerAmount", "int", c => IOIs(c, "PressButton"), "button: power while pressed (0 = the game's)"),
        new("bookmarks", "bookmarks", "string", c => IOIs(c, "ComputerStation"), "computer station: camera rc identifiers, comma separated"),
        new("static", "static", "static", c => IOIs(c, "ComputerStation") || IOIs(c, "SamSite"), "SAM site / computer station: true, false, or null = as the prefab is"),
    };

    IOEntityRec McpIoRecOf(Inst ins) => _io.FirstOrDefault(r => r.Inst == ins && RecLive(r));

    // IO settings of a placed IO entity: its record, or the prefab's defaults when it has no record yet.
    JsonObject McpIoSettingsJson(Inst ins, IODef def, IOEntityRec rec)
    {
        if (rec == null) { rec = new IOEntityRec(); IOApplyDefaults(rec, def); }
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var o = new JsonObject();
        foreach (var f in McpIoFields.Where(f => f.Applies(def.Class)))
        {
            string v = GetIOField(rec, f.Field);
            o[f.Key] = f.Kind switch
            {
                "int" => int.TryParse(v, System.Globalization.NumberStyles.Integer, ci, out int i) ? i : 0,
                "float" => double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out double d) ? Math.Round(d, 3) : 0,
                "bool" => v == "true",
                "static" => v == "" ? null : (JsonNode)(v == "true"),
                _ => v,
            };
        }
        return o;
    }

    // Skin, code, respawn, sign images and IO settings of one prefab. all false: only what is set (prefab_export's ext).
    JsonObject McpEntityJson(Inst ins, bool all = true)
    {
        string path = InstPath(ins);
        var o = new JsonObject();
        _ext.TryGetValue(ins, out var rec);
        bool ext = IsExtInst(ins);
        var settable = new List<string>();
        if (ext)
        {
            if (all || (rec?.Skin ?? 0) != 0) o["skin"] = rec?.Skin ?? 0UL;
            settable.Add("skin");
            if (LockKind(path) == 2)
            {
                string code = LockCodeOk(rec?.Code) ? rec.Code : "";
                if (all || code != "") o["code"] = code;
                settable.Add("code");
            }
            if (LootRespawnRespOk(ins))
            {
                int mn = rec?.RespMin ?? 0, mx = Math.Max(mn, rec?.RespMax ?? 0);
                if (all || mn > 0 || mx > 0) { o["respawn_min"] = mn; o["respawn_max"] = mx; }
                settable.Add("respawn_min"); settable.Add("respawn_max");
            }
            var pi = PaintableInfo(path);
            if (pi != null && (all || (rec?.Textures.Count ?? 0) > 0))
            {
                var imgs = new JsonArray();
                foreach (var t in rec?.Textures.OrderBy(t => t.Slot) ?? Enumerable.Empty<ExtTexture>())
                {
                    var j = new JsonObject { ["slot"] = t.Slot, ["fit"] = t.Fit, ["rotation"] = Math.Round(t.Rot, 2), ["frames"] = t.Pending ? 0 : t.Frames.Count };
                    if (!string.IsNullOrEmpty(t.Url)) j["url"] = t.Url;
                    else if (!string.IsNullOrEmpty(t.Source)) j["source"] = t.Source;
                    if (t.Pending) j["pending"] = true; else j["bytes"] = t.Bytes;
                    imgs.Add(j);
                }
                o["sign"] = new JsonObject { ["kind"] = ExtKind(pi), ["width"] = pi.W, ["height"] = pi.H, ["slots"] = pi.Sources.Count, ["images"] = imgs };
            }
            if (pi != null) settable.Add("images");
        }
        var def = bundles == null ? null : GetIODef(path);
        if (def != null && !SavProxySet.Contains(ins))
        {
            var ir = McpIoRecOf(ins);
            var keys = McpIoFields.Where(f => f.Applies(def.Class)).ToList();
            if (keys.Count > 0 && (all || ir != null)) o["io"] = McpIoSettingsJson(ins, def, ir);
            if (keys.Count > 0) settable.Add("io: " + string.Join(", ", keys.Select(f => f.Key)));
            if (all) o["io_class"] = def.Class;
        }
        if (all) { o["entity"] = ext; o["settable"] = McpJArr(settable); }
        return o;
    }

    JsonObject McpEntityOut(Inst ins)
    {
        var o = new JsonObject { ["id"] = NetIdOf(ins), ["path"] = InstPath(ins) };
        var ej = McpEntityJson(ins);
        foreach (var k in ej.Select(kv => kv.Key).ToList()) { var v = ej[k]; ej.Remove(k); o[k] = v; }
        if (IsBlockInst(ins)) o["note"] = "building block: block_info / block_set";
        return o;
    }

    static ulong McpEntSkinOf(JsonNode n)
    {
        if (n is JsonValue v && v.TryGetValue(out string s))
        {
            s = s.Trim();
            if (s.Length == 0 || s.Equals("default", StringComparison.OrdinalIgnoreCase)) return 0;
            var m = System.Text.RegularExpressions.Regex.Match(s, @"(\d{1,20})\s*$");   // a pasted workshop link (…?id=123), as ExtApplySkinText
            if (m.Success && ulong.TryParse(m.Groups[1].Value, out ulong id)) return id;
            throw new McpArgException("skin must be a workshop skin id (a number, or the workshop link); 0 = default.");
        }
        try { double d = n.GetValue<double>(); if (d < 0) throw new Exception(); return Convert.ToUInt64(d); } catch { throw new McpArgException("skin must be a workshop skin id (a number); 0 = default."); }
    }

    static string McpIoValue(McpIoField f, JsonNode n)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        string Raw() => n is JsonValue v && v.TryGetValue(out string s) ? s.Trim() : n?.ToJsonString() ?? "";
        switch (f.Kind)
        {
            case "int":
            {
                if (!double.TryParse(Raw(), System.Globalization.NumberStyles.Float, ci, out double d) || Math.Abs(d - Math.Round(d)) > 1e-9) throw new McpArgException($"io.{f.Key} must be a whole number");
                int i = (int)Math.Round(d);
                if ((f.Key == "access_level" || f.Key == "door_effect") && (i < 0 || i > 2)) throw new McpArgException($"io.{f.Key} must be 0, 1 or 2 ({f.Desc})");
                if (f.Key == "floors" && i < 1) throw new McpArgException("io.floors must be 1 or more");
                if ((f.Key == "power_amount" || f.Key == "branch_amount" || f.Key == "counter_target") && i < 0) throw new McpArgException($"io.{f.Key} must be 0 or more");
                return i.ToString(ci);
            }
            case "float":
            {
                if (!double.TryParse(Raw(), System.Globalization.NumberStyles.Float, ci, out double d) || !double.IsFinite(d)) throw new McpArgException($"io.{f.Key} must be a number");
                if (d < 0) throw new McpArgException($"io.{f.Key} must be 0 or more");
                return d.ToString(ci);
            }
            case "bool":
            {
                string s = Raw().ToLowerInvariant();
                if (s is "true" or "1" or "yes") return "true";
                if (s is "false" or "0" or "no") return "false";
                throw new McpArgException($"io.{f.Key} must be true or false");
            }
            case "static":
            {
                if (n == null) return "";
                string s = Raw().ToLowerInvariant();
                if (s is "" or "null" or "default") return "";
                if (s is "true" or "1" or "yes") return "true";
                if (s is "false" or "0" or "no") return "false";
                throw new McpArgException("io.static must be true, false or null (as the prefab is)");
            }
            default: return Raw();
        }
    }

    // The IOEntityRec write of EditIOField (IOEdit.cs / Main.cs) for one already-checked value.
    static void McpIoSet(IOEntityRec e, string field, string val)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        int I() => int.Parse(val, ci); float Fl() => float.Parse(val, ci); bool B() => val == "true";
        switch (field)
        {
            case "rcIdentifier": e.rcIdentifier = val; break;
            case "timerLength": e.timerLength = Fl(); break;
            case "frequency": e.frequency = I(); break;
            case "accessLevel": e.accessLevel = I(); break;
            case "doorEffect": e.doorEffect = I(); break;
            case "branchAmount": e.branchAmount = I(); break;
            case "targetCounterNumber": e.targetCounterNumber = I(); break;
            case "floors": e.floors = I(); break;
            case "counterPassthrough": e.counterPassthrough = B(); break;
            case "unlimitedAmmo": e.unlimitedAmmo = B(); break;
            case "peaceKeeper": e.peaceKeeper = B(); break;
            case "phoneName": e.phoneName = val; break;
            case "autoTurretWeapon": e.autoTurretWeapon = val; break;
            case "pressPowerTime": e.pressPowerTime = Mathf.Max(0f, Fl()); break;
            case "pressPowerAmount": e.pressPowerAmount = Math.Max(0, I()); break;
            case "bookmarks": e.bookmarks = IoBookmarksClean(val); break;
            case "static": e.isStatic = val == "" ? -1 : val == "true" ? 1 : 0; break;
        }
    }

    static readonly string[] McpEntFields = { "skin", "code", "respawn_min", "respawn_max", "images", "io" };

    // Checks every field of one prefab, then applies them: ext changes become one ExtOp in ops, IO changes go straight into
    // the record (the caller adds one EntityOp for the IO list). An McpArgException leaves the prefab unchanged.
    bool McpEntityEdit(Inst ins, McpArgs it, List<IUndoable> ops, ref List<IOEntityRec> ioBefore, Dictionary<string, byte[]> files, JsonArray notes, string who)
    {
        string path = InstPath(ins);
        bool ext = IsExtInst(ins);
        var changes = new List<Action<ExtRec>>();
        bool any = McpEntFields.Any(it.Has);
        if (!any) throw new McpArgException("give skin, code, respawn_min / respawn_max, images or io");
        bool extFields = it.Has("skin") || it.Has("code") || it.Has("respawn_min") || it.Has("respawn_max") || it.Has("images");
        if (extFields && !ext)
            throw new McpArgException(IsBlockInst(ins) ? $"{Path.GetFileName(path)} is a building block: use block_set for its grade and skin" : $"{Path.GetFileName(path)} is not an entity (only entities take skins, images, codes and respawn times)");
        _ext.TryGetValue(ins, out var cur);
        if (it.Has("skin")) { ulong s = McpEntSkinOf(it.O["skin"]); changes.Add(r => r.Skin = s); }
        if (it.Has("code"))
        {
            if (LockKind(path) != 2) throw new McpArgException($"{Path.GetFileName(path)} is not a code lock (code is for {Path.GetFileName(LockCodePath)})");
            string c = it.Str("code").Trim();
            if (c != "" && !LockCodeOk(c)) throw new McpArgException("code must be 4 digits, or \"\" to remove it (unlocked)");
            changes.Add(r => r.Code = c);
        }
        if (it.Has("respawn_min") || it.Has("respawn_max"))
        {
            if (!LootRespawnRespOk(ins)) throw new McpArgException($"{Path.GetFileName(path)} takes no respawn time (loot containers and vending machines do)");
            int mn = it.Has("respawn_min") ? it.Int("respawn_min") : cur?.RespMin ?? 0;
            int mx = it.Has("respawn_max") ? it.Int("respawn_max") : Math.Max(mn, cur?.RespMax ?? 0);
            if (mn < 0 || mx < 0) throw new McpArgException("respawn minutes must be 0 or more (0 = the game's time)");
            if (mx < mn) throw new McpArgException("respawn_max must be at least respawn_min");
            changes.Add(r => { r.RespMin = mn; r.RespMax = mx; });
        }
        bool urls = false;
        if (it.Has("images"))
        {
            var pi = PaintableInfo(path) ?? throw new McpArgException($"{Path.GetFileName(path)} is not a sign (nothing to paint)");
            var seen = new HashSet<int>();
            foreach (var n in it.Arr("images"))
            {
                var im = it.Sub(n);
                int slot = im.Int("slot", 0);
                if (slot < 0 || slot >= pi.Sources.Count) throw new McpArgException($"slot {slot} does not exist ({Path.GetFileName(path)} has {pi.Sources.Count} slot(s): 0-{pi.Sources.Count - 1})");
                if (!seen.Add(slot)) throw new McpArgException($"slot {slot} is given twice");
                int src = (im.Has("image_path") ? 1 : 0) + (im.Has("image_url") ? 1 : 0) + (im.Bool("remove", false) ? 1 : 0);
                if (src != 1) throw new McpArgException($"slot {slot}: give exactly one of image_path, image_url or remove true");
                if (im.Bool("remove", false)) { changes.Add(r => r.Textures.RemoveAll(x => x.Slot == slot)); continue; }
                string fit = (im.Str("fit", "crop") ?? "crop").Trim().ToLowerInvariant();
                if (Array.IndexOf(ExtFits, fit) < 0) throw new McpArgException("fit must be crop, fit or stretch");
                float rot = im.F("rotation", 0);
                if (!float.IsFinite(rot)) throw new McpArgException("rotation must be a number (degrees clockwise)");
                ExtTexture t;
                if (im.Has("image_path"))
                {
                    string file = im.Str("image_path");
                    if (!files.TryGetValue(file, out var bytes))
                    {
                        if (!File.Exists(file)) throw new McpArgException($"slot {slot}: no file {file}");
                        try { bytes = File.ReadAllBytes(file); } catch (Exception e) { throw new McpArgException($"slot {slot}: could not read {file}: {e.Message}"); }
                        files[file] = bytes;
                    }
                    t = ExtImportImage(bytes, file, pi.W, pi.H, fit, out string err, rot) ?? throw new McpArgException($"slot {slot}: {err}");
                }
                else
                {
                    string url = im.Str("image_url").Trim();
                    if (!SignImageUrlValidUrl(url)) throw new McpArgException($"slot {slot}: image_url must be a web link (http:// or https://)");
                    _signImageUrlErr.TryRemove(url, out _);
                    t = SignImageUrlTexture(url, pi.W, pi.H, fit, rot, out string err) ?? throw new McpArgException($"slot {slot}: could not use this picture: {err}");
                    urls = true;
                    if (t.Pending) notes.Add((JsonNode)$"{who}: slot {slot} downloads {url} in the background (the URL is saved now; the picture shows when the download is done)");
                }
                t.Slot = slot;
                changes.Add(r => { r.Textures.RemoveAll(x => x.Slot == slot); r.Textures.Add(t); });
            }
        }
        var ioVals = new List<(McpIoField f, string v)>();
        if (it.Obj("io") is JsonObject io)
        {
            var def = (bundles == null ? null : GetIODef(path)) ?? throw new McpArgException($"{Path.GetFileName(path)} is not an IO entity");
            if (SavProxySet.Contains(ins)) throw new McpArgException("server save entities have no map IO settings");
            var ok = McpIoFields.Where(f => f.Applies(def.Class)).ToList();
            foreach (var (k, v) in io)
            {
                var f = ok.FirstOrDefault(x => x.Key == k);
                if (f == null) throw new McpArgException($"io.{k} does not apply to {(string.IsNullOrEmpty(def.Class) ? "this IO entity" : def.Class)}" + (ok.Count > 0 ? $" (it takes: {string.Join(", ", ok.Select(x => x.Key))})" : " (it has no settings)"));
                string val = McpIoValue(f, v);
                if (f.Key == "rc_identifier" && val != "" && _io.Any(x => x.Inst != ins && RecLive(x) && x.rcIdentifier == val)) throw new McpArgException($"rc_identifier '{val}' is already used by another camera");
                ioVals.Add((f, val));
            }
        }
        if (changes.Count > 0)
        {
            var before = cur?.Clone(); var after = cur?.Clone() ?? new ExtRec();
            foreach (var c in changes) c(after);
            ExtSet(ins, after.Clone());
            ops.Add(new ExtOp(this, ins, before, after, "AI: entity settings"));
            if (it.Has("code")) _dcT = 0;
            if (urls) SignImageUrlEnsureTick();
        }
        if (ioVals.Count > 0)
        {
            ioBefore ??= _io.Select(x => x.Clone()).ToList();
            int ri = EnsureRec(ins);
            if (ri < 0) throw new McpArgException("no IO record could be made for this prefab");
            foreach (var (f, v) in ioVals) McpIoSet(_io[ri], f.Field, v);
            _ioDirty = true;
        }
        return changes.Count > 0 || ioVals.Count > 0;
    }

    static JsonObject McpImageSchema => McpS.Obj(("slot", McpS.Int("Texture slot (0 = first; entity_info sign.slots says how many).", 0, null, 0)),
        ("image_path", McpS.Str("Local PNG, JPG, GIF, WebP or BMP file: fitted to the sign's texture size and stored in the map.")),
        ("image_url", McpS.Str("http(s) link to a picture: saved with the map and downloaded by the editor (and by the server plugin).")),
        ("remove", McpS.Bool("Remove the picture from this slot.", false)),
        ("fit", McpS.Str("crop (fill, default), fit (letterbox, transparent bars) or stretch.", "crop", "crop", "fit", "stretch")),
        ("rotation", McpS.Num("Turn the picture clockwise by this many degrees before fitting (90 puts a tall picture on a wide sign).", null, null, 0)));
    static JsonObject McpIoSchema => McpS.Obj(McpIoFields.Select(f => (f.Key, f.Kind switch
    {
        "int" => McpS.Int(f.Desc), "float" => McpS.Num(f.Desc), "bool" => McpS.Bool(f.Desc),
        "static" => new JsonObject { ["description"] = f.Desc, ["type"] = new JsonArray((JsonNode)"boolean", (JsonNode)"null") },
        _ => McpS.Str(f.Desc),
    })).ToArray()).Desc("IO settings (only the ones the IO entity's class takes; entity_info lists them).");

    void McpToolsEntityData()
    {
        McpRegSync("entity_info", "entities", "Entity settings",
            "Per-entity settings of placed prefabs, as the Entity Data window and the IO panel show them: skin (workshop skin id), code (code locks), " +
            "respawn_min / respawn_max (minutes; loot containers and vending machines; 0 = the game's time), sign (paintable signs: kind, texture size, slots, and the " +
            "images per slot with fit, rotation and url or bytes), io (IO entities: timer length, RF frequency, branch amount, door controller action… for its class), " +
            "and settable (the entity_set fields that apply). ids default: the selection. Building blocks: use block_info. Example: {\"ids\": [\"0:12\"]}.",
            McpS.Obj(("ids", McpIdsSchema())), "map", a =>
            {
                var list = McpIdsOrSelection(a, out var errs);
                var arr = new JsonArray();
                foreach (var ins in list) arr.Add((JsonNode)McpEntityOut(ins));
                var r = new JsonObject { ["entities"] = arr };
                if (errs.Count > 0) r["errors"] = errs;
                return McpResult.Of(r);
            });

        McpRegSync("entity_set", "entities", "Set entity settings",
            "Change per-entity settings (one undo step), as the Entity Data window and the IO panel do: skin (workshop skin id or link; 0 = default), " +
            "code (code locks: 4 digits, \"\" = no code, unlocked), respawn_min / respawn_max (minutes, loot containers and vending machines; 0 = the game's time), " +
            "images (signs: per slot an image_path to a local picture or an image_url, with fit and rotation, or remove true), io {…} (IO entities: timer_length, " +
            "frequency, branch_amount, door_effect, access_level, counter_target, … — entity_info lists the ones a prefab takes). " +
            "Either items (each with its own id and fields) or ids + the fields for all of them (default ids: the selection). Locked prefabs refuse. " +
            "Saved in the map (RustBuild data and IO data) and applied on the server by the RustBuildHelper plugin. " +
            "Example: {\"items\": [{\"id\": \"0:12\", \"images\": [{\"slot\": 0, \"image_path\": \"C:/pics/welcome.png\", \"fit\": \"fit\"}]}, {\"id\": \"0:13\", \"io\": {\"timer_length\": 30}}]}.",
            McpS.Obj(("items", McpS.Arr(McpS.Obj(new[] { "id" }, ("id", McpS.Str("Prefab id.")), ("skin", McpSkinIdSchema), ("code", McpS.Str("Code lock code: 4 digits, \"\" = none.")),
                    ("respawn_min", McpS.Int("Respawn minutes, shortest (0 = the game's).", 0)), ("respawn_max", McpS.Int("Respawn minutes, longest.", 0)),
                    ("images", McpS.Arr(McpImageSchema, "Sign pictures per slot.", 1, 64)), ("io", McpIoSchema)), "Per-prefab changes.", 1, 5000)),
                ("ids", McpIdsSchema("Prefabs to change with the fields below. Default: the editor's selection.")), ("skin", McpSkinIdSchema), ("code", McpS.Str("Code lock code: 4 digits, \"\" = none.")),
                ("respawn_min", McpS.Int("Respawn minutes, shortest (0 = the game's).", 0)), ("respawn_max", McpS.Int("Respawn minutes, longest.", 0)),
                ("images", McpS.Arr(McpImageSchema, "Sign pictures per slot.", 1, 64)), ("io", McpIoSchema)), "edit map", a =>
            {
                var ops = new List<IUndoable>(); var changed = new List<Inst>(); var notes = new JsonArray();
                var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                List<IOEntityRec> ioBefore = null;
                JsonArray errs;
                void One(Inst ins, McpArgs it, string who)
                {
                    if (McpLockedRefuse(ins, errs)) return;
                    try { if (McpEntityEdit(ins, it, ops, ref ioBefore, files, notes, who)) changed.Add(ins); }
                    catch (McpArgException e) { errs.Add((JsonNode)$"{who}: {e.Message}"); }
                }
                if (a.Has("items"))
                {
                    errs = new JsonArray(); var byId = McpInstById();
                    foreach (var n in a.Arr("items"))
                    {
                        var it = a.Sub(n); string id = it.Str("id");
                        if (byId.TryGetValue(id, out var ins)) One(ins, it, id); else errs.Add((JsonNode)$"{id}: no such prefab");
                    }
                }
                else
                {
                    if (!McpEntFields.Any(a.Has)) throw new McpArgException("Give skin, code, respawn_min / respawn_max, images or io (or items).");
                    foreach (var ins in McpIdsOrSelection(a, out errs)) One(ins, a, NetIdOf(ins));
                }
                if (ioBefore != null)
                {
                    RebuildIOVisuals(); RefreshIOPanel();
                    ops.Add(new EntityOp<IOEntityRec>("AI: io settings", _io, ioBefore, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
                }
                if (ops.Count > 0) Push(new CompositeOp("AI: entity settings", ops));
                var o = new JsonObject { ["changed"] = changed.Distinct().Count(), ["entities"] = McpJArr(changed.Distinct().Select(i => (JsonNode)McpEntityOut(i))) };
                if (notes.Count > 0) o["notes"] = notes;
                if (errs.Count > 0) o["errors"] = errs;
                var r = McpResult.Of(o); if (changed.Count == 0 && errs.Count > 0) r.IsError = true;
                return r;
            });
    }

    static JsonObject McpSkinIdSchema => new() { ["description"] = "Workshop skin id (or the workshop link); 0 = the default skin.", ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject { ["type"] = "integer", ["minimum"] = 0 }) };
}
