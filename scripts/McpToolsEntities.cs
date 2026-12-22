using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant tools (Mcp.cs): building blocks (grade, DLC skin, container colour, wallpapers), the editor selection,
// groups, editor-only hide / lock, saving prefabs as a custom prefab, snap to ground / water / surface, surface heights and
// prefab sockets. Thin wrappers over the editor's own code: BuildingBlocks.cs (ApplyBlockGrade + BlockGradeOp), BuildingSkins.cs
// (BsRec + BsSetRaw + BsOp), SelectionTools.cs (SetHidden / SetLocked), CustomPrefabCopies.cs (groups),
// CustomPrefabCreate.cs (CustomPrefabCreateSave), SnapButtons.cs (SnapGroundXf / SnapWaterXf), PrefabSockets.cs (PfsLookup),
// BuildingRay.cs (the solids grid behind surface_height, prefab_place on_surface and prefab_snap to surface).
// Ids are the same as prefab_query (NetIdOf). Every edit is one undo step labelled "AI: …".
public partial class Main
{
    static JsonObject McpGradeSchema => new() { ["description"] = "Grade: twig, wood, stone, metal, toptier, or 0-4.", ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 4 }) };
    static JsonObject McpSkinSchema => new() { ["description"] = "Skin id or name from block_skins; 0 or \"default\" = the grade's own look.", ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject { ["type"] = "integer", ["minimum"] = 0 }) };
    static JsonObject McpWpSchema(string side) => new() { ["description"] = $"Wallpaper on the {side} side: \"none\", \"plain\", or a wallpaper id or name (block_skins with wallpapers true).", ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject { ["type"] = "integer" }) };
    static JsonObject McpColourSchema => McpS.Int("Shipping Container skin colour, 1-N (block_skins: container_colours); 0 = random, as in the game.", 0, 64);
    static JsonObject McpIdsSchema(string d = "Prefab ids. Default: the editor's selection.") => McpS.Arr(McpS.Str(null), d, null, 5000);

    static int McpGradeOf(JsonNode n)
    {
        if (n is JsonValue v && v.TryGetValue(out string s))
        {
            s = s.Trim().ToLowerInvariant().Replace(" ", "");
            for (int i = 0; i < GradeNames.Length; i++) { string g = GradeNames[i].ToLowerInvariant(); if (s == g || s == g.TrimEnd('s')) return i; }
            if (int.TryParse(s, out int gi) && gi >= 0 && gi <= 4) return gi;
            throw new McpArgException($"Unknown grade '{s}'. Use twig, wood, stone, metal or toptier (or 0-4).");
        }
        int r;
        try { r = (int)Math.Round(n.GetValue<double>()); } catch { throw new McpArgException("grade must be twig, wood, stone, metal, toptier or 0-4."); }
        if (r < 0 || r > 4) throw new McpArgException("grade must be 0-4 (twig, wood, stone, metal, toptier).");
        return r;
    }

    ulong McpSkinOf(JsonNode n, int grade)
    {
        if (n is JsonValue v && v.TryGetValue(out string s))
        {
            s = s.Trim();
            if (s.Length == 0 || s == "0" || s.Equals("default", StringComparison.OrdinalIgnoreCase)) return 0;
            if (ulong.TryParse(s, out ulong id)) return id;
            bool Is(BsSkin k) => k.Name.Equals(s, StringComparison.OrdinalIgnoreCase) || k.Key.Equals(s, StringComparison.OrdinalIgnoreCase);
            var hit = BsSkinsFor(grade).FirstOrDefault(Is) ?? BsSkins().Values.FirstOrDefault(Is);
            return hit?.Id ?? throw new McpArgException($"Unknown skin '{s}' (block_skins lists them).");
        }
        try { return Convert.ToUInt64(n.GetValue<double>()); } catch { throw new McpArgException("skin must be a skin id or name (block_skins lists them)."); }
    }

    long McpWallpaperOf(JsonNode n, int cat)
    {
        if (n is JsonValue v && v.TryGetValue(out string s))
        {
            s = s.Trim();
            if (s.Equals("none", StringComparison.OrdinalIgnoreCase)) return -1;
            if (s.Equals("plain", StringComparison.OrdinalIgnoreCase)) return 0;
            if (long.TryParse(s, out long id)) return id;
            var w = BsWallpapers(cat).FirstOrDefault(x => x.Name.Equals(s, StringComparison.OrdinalIgnoreCase));
            return w != null ? (long)w.Id : throw new McpArgException($"Unknown {BsCatNames[cat].ToLowerInvariant()} wallpaper '{s}' (block_skins with wallpapers true lists them).");
        }
        try { return (long)Math.Round(n.GetValue<double>()); } catch { throw new McpArgException("wallpaper must be \"none\", \"plain\", or a wallpaper id or name."); }
    }

    // ids from the arguments (unknown ones go to errs), or the editor's selection when there are none
    List<Inst> McpIdsOrSelection(McpArgs a, out JsonArray errs, string key = "ids")
    {
        errs = new JsonArray();
        if (!a.Has(key)) return ActiveSelection().Where(InstAlive).ToList();
        var byId = McpInstById();
        var res = new List<Inst>();
        foreach (var n in a.Arr(key)) { string id = (string)n; if (byId.TryGetValue(id, out var ins)) res.Add(ins); else errs.Add((JsonNode)$"{id}: no such prefab"); }
        return res;
    }

    // A locked prefab (Edit ▸ Hide / Lock) refuses id-based edits, as the UI refuses to pick it (SelBlocked). true = refused (reason in errs).
    bool McpLockedRefuse(Inst ins, JsonArray errs)
    {
        if (ins == null || !_selLocked.Contains(ins)) return false;
        errs.Add((JsonNode)$"{NetIdOf(ins)}: locked (unlock it with prefab_hide_lock)");
        return true;
    }
    List<Inst> McpDropLocked(List<Inst> list, JsonArray errs) => list.Where(i => !McpLockedRefuse(i, errs)).ToList();

    JsonObject McpBlockJson(Inst ins)
    {
        string path = InstPath(ins);
        int g = Math.Clamp(BlockGrade(ins), 0, 4);
        var o = new JsonObject { ["id"] = NetIdOf(ins), ["path"] = path, ["grade"] = GradeNames[g].ToLowerInvariant() };
        if (BsBlock(ins))
        {
            var r = BsOf(ins);
            o["skin"] = r?.Skin ?? 0UL;
            o["skin_name"] = BsSkinName(r?.Skin ?? 0UL);
            if (r != null && BsColourApplies(ins, r)) o["colour"] = r.Colour;
            for (int side = 0; side < 2; side++)
            {
                int cat = BsCategory(path, side);
                if (cat > 0) o[side == 0 ? "wallpaper_soft" : "wallpaper_hard"] = BsWpName(cat, r?.W(side) ?? -1);
            }
        }
        var bi = BlockInfoFor(null, path);
        if (bi != null) o["skins_at_grade"] = McpJArr(bi.Grades.Where(x => x.type == g).Select(x => x.skin == 0 ? "default = 0" : $"{BsSkinName(x.skin)} = {x.skin}"));
        return o;
    }

    // Grade / skin / colour / wallpaper of one block from an item's fields. Parses everything first (an McpArgException
    // leaves the block unchanged), then applies; the undo ops go to `ops`. false = not a block (reason in errs).
    bool McpBlockEdit(Inst ins, McpArgs it, List<IUndoable> ops, JsonArray errs, string who)
    {
        string path = InstPath(ins);
        if (!IsBlockInst(ins)) { errs.Add((JsonNode)$"{who}: {path} is not a building block"); return false; }
        int before = BlockGrade(ins);
        int grade = it.Has("grade") ? McpGradeOf(it.O["grade"]) : before;
        bool skinFields = it.Has("skin") || it.Has("colour") || it.Has("wallpaper_soft") || it.Has("wallpaper_hard");
        if (skinFields && !BsBlock(ins)) { errs.Add((JsonNode)$"{who}: {Path.GetFileName(path)} takes no skins or wallpapers"); skinFields = false; }
        BsRec rb = null, ra = null;
        if (skinFields)
        {
            rb = BsOf(ins)?.Clone(); ra = rb?.Clone() ?? new BsRec();
            if (it.Has("skin"))
            {
                ulong s = McpSkinOf(it.O["skin"], grade);
                if (s != 0 && !(BlockInfoFor(null, path)?.Grades.Any(x => x.type == grade && x.skin == s) ?? false))
                    throw new McpArgException($"{BsSkinName(s)} is not a {GradeNames[grade]} skin of {Path.GetFileName(path)} (block_info lists the skins it can take).");
                ra.Skin = s;
            }
            if (it.Has("colour"))
            {
                BsSkins();
                int c = it.Int("colour"), max = _bsColours?.Count ?? 0;
                if (c < 0 || c > max) throw new McpArgException($"colour must be 0-{max} (0 = random).");
                if (ra.Skin == 0 || !BsSkins().TryGetValue(ra.Skin, out var sk) || !sk.Colour) errs.Add((JsonNode)$"{who}: colour only applies to a colour skin (Shipping Container); ignored");
                else ra.Colour = (uint)c;
            }
            for (int side = 0; side < 2; side++)
            {
                string k = side == 0 ? "wallpaper_soft" : "wallpaper_hard";
                if (!it.Has(k)) continue;
                int cat = BsCategory(path, side);
                if (cat == 0) { errs.Add((JsonNode)$"{who}: {Path.GetFileName(path)} has no wallpaper on its {(side == 0 ? "soft" : "hard")} side"); continue; }
                ra.SetW(side, McpWallpaperOf(it.O[k], cat));
            }
        }
        if (grade != before) { ApplyBlockGrade(ins, grade); ins.Modified = true; ops.Add(new BlockGradeOp(this, ins, before, grade)); }
        if (skinFields && !ra.Same(rb ?? new BsRec())) { BsSetRaw(ins, ra); ops.Add(new BsOp(this, ins, rb, ra)); }
        return true;
    }

    void McpToolsEntities()
    {
        // ---------------------------------------------------------------- building blocks
        McpRegSync("block_skins", "buildings", "Building skins",
            "Building block grades and the DLC skins of each grade (id, name, whether it takes a Shipping Container colour), the number of container colours, " +
            "and with wallpapers true the wallpaper skins per kind (wall, flooring, ceiling). Use the ids or names in block_set and prefab_place. " +
            "Skins and wallpapers are saved in the map's RustBuild data and applied on a server by the RustBuildHelper plugin; the grade is saved with the block. Example: {}.",
            McpS.Obj(("wallpapers", McpS.Bool("Also list the wallpapers (long list).", false))), "", a =>
            {
                var skins = BsSkins();
                var grades = new JsonArray();
                for (int g = 0; g < GradeNames.Length; g++)
                    grades.Add((JsonNode)new JsonObject { ["grade"] = GradeNames[g].ToLowerInvariant(), ["index"] = g, ["skins"] = McpJArr(BsSkinsFor(g).Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["name"] = s.Name, ["colour"] = s.Colour })) });
                var o = new JsonObject { ["grades"] = grades, ["container_colours"] = _bsColours?.Count ?? 0, ["skins_total"] = skins.Count };
                if (a.Bool("wallpapers", false))
                    for (int cat = 1; cat <= 3; cat++) o["wallpapers_" + BsCatNames[cat].ToLowerInvariant()] = McpJArr(BsWallpapers(cat).Select(w => (JsonNode)new JsonObject { ["id"] = w.Id, ["name"] = w.Name }));
                return McpResult.Of(o);
            });

        McpRegSync("block_info", "buildings", "Building blocks",
            "Grade, skin, container colour and wallpapers of building blocks, and the skins each block can take at its grade. ids from prefab_query (category Building) or prefab_place; " +
            "without ids: the editor's selection. Example: {\"ids\": [\"0:12\", \"0:13\"]}.",
            McpS.Obj(("ids", McpIdsSchema("Block ids. Default: the editor's selection."))), "map", a =>
            {
                var list = McpIdsOrSelection(a, out var errs);
                var o = new JsonObject { ["blocks"] = McpJArr(list.Where(IsBlockInst).Select(i => (JsonNode)McpBlockJson(i))) };
                int other = list.Count(i => !IsBlockInst(i));
                if (other > 0) o["not_blocks"] = other;
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpRegSync("block_set", "buildings", "Set block grade / skin",
            "Change building blocks, one undo step: grade (twig, wood, stone, metal, toptier or 0-4), skin (id or name from block_skins; 0 or \"default\" = the grade's own look), " +
            "colour (Shipping Container skin only: 1-N, 0 = random as in the game), wallpaper_soft / wallpaper_hard (\"none\", \"plain\", or a wallpaper id or name). " +
            "Either items (each with its own id and fields) or ids + the fields for all of them (default ids: the selection). A skin must belong to the block's grade (set both together). " +
            "Example: {\"ids\": [\"0:12\", \"0:13\"], \"grade\": \"stone\", \"skin\": \"brutalist\"}.",
            McpS.Obj(("items", McpS.Arr(McpS.Obj(new[] { "id" }, ("id", McpS.Str("Block id.")), ("grade", McpGradeSchema), ("skin", McpSkinSchema), ("colour", McpColourSchema),
                    ("wallpaper_soft", McpWpSchema("soft (inner)")), ("wallpaper_hard", McpWpSchema("hard (outer)"))), "Per-block changes.", 1, 5000)),
                ("ids", McpIdsSchema("Blocks to change with the fields below. Default: the editor's selection.")), ("grade", McpGradeSchema), ("skin", McpSkinSchema), ("colour", McpColourSchema),
                ("wallpaper_soft", McpWpSchema("soft (inner)")), ("wallpaper_hard", McpWpSchema("hard (outer)"))), "edit map", a =>
            {
                var ops = new List<IUndoable>(); var changed = new List<Inst>();
                JsonArray errs;
                void One(Inst ins, McpArgs it, string who)
                {
                    int c = ops.Count;
                    if (McpLockedRefuse(ins, errs)) return;
                    try { if (McpBlockEdit(ins, it, ops, errs, who) && ops.Count > c) changed.Add(ins); }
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
                    if (!a.Has("grade") && !a.Has("skin") && !a.Has("colour") && !a.Has("wallpaper_soft") && !a.Has("wallpaper_hard"))
                        throw new McpArgException("Give grade, skin, colour or a wallpaper (or items).");
                    foreach (var ins in McpIdsOrSelection(a, out errs)) One(ins, a, NetIdOf(ins));
                }
                if (ops.Count > 0) Push(new CompositeOp("AI: block grade / skin", ops));
                var o = new JsonObject { ["changed"] = changed.Count, ["blocks"] = McpJArr(changed.Distinct().Select(i => (JsonNode)McpBlockJson(i))) };
                if (errs.Count > 0) o["errors"] = errs;
                var r = McpResult.Of(o); if (changed.Count == 0 && errs.Count > 0) r.IsError = true;
                return r;
            });

        // ---------------------------------------------------------------- selection
        McpRegSync("selection_get", "selection", "Selection",
            "The prefabs selected in the editor (what the user clicked or box-selected), primary (gizmo) one first: id, path, position, rotation, scale, group. " +
            "Use it when the user says \"these\" or \"the selected ones\". Example: {}.",
            McpS.Obj(("full", McpS.Bool("Include rotation, scale, grid cell and group (default true).", true)), ("limit", McpS.Int("Max prefabs listed (1-5000, default 500).", 1, 5000, 500))), "map", a =>
            {
                var sel = ActiveSelection().Where(InstAlive).Distinct().ToList();
                if (_selected != null && sel.Remove(_selected)) sel.Insert(0, _selected);
                bool full = a.Bool("full", true); int lim = Math.Clamp(a.Int("limit", 500), 1, 5000);
                return McpResult.Of(new JsonObject { ["count"] = sel.Count, ["primary"] = sel.Count > 0 ? NetIdOf(sel[0]) : null, ["prefabs"] = McpJArr(sel.Take(lim).Select(i => (JsonNode)McpInstJson(i, full))) });
            });

        McpRegSync("selection_set", "selection", "Select prefabs",
            "Select prefabs in the editor so the user sees them (the gizmo goes to the first). mode replace (default), add or remove; ids [] with replace clears the selection. " +
            "Hidden and locked prefabs can't be selected. Not an undo step (the selection is not part of the map). Example: {\"ids\": [\"0:12\", \"0:13\"]}.",
            McpS.Obj(new[] { "ids" }, ("ids", McpS.Arr(McpS.Str(null), "Prefab ids.")), ("mode", McpS.Str("replace, add or remove (default replace).", "replace", "replace", "add", "remove"))), "map", a =>
            {
                var list = McpIdsOrSelection(a, out var errs);
                foreach (var b in list.Where(SelBlocked).ToList()) { list.Remove(b); errs.Add((JsonNode)$"{NetIdOf(b)}: hidden or locked"); }
                string mode = a.Str("mode", "replace");
                var cur = ActiveSelection().Where(InstAlive).ToList();
                var next = (mode == "add" ? cur.Concat(list) : mode == "remove" ? cur.Except(list) : list).Distinct().ToList();
                if (next.Count == 0) Select(null);
                else { _selection.Clear(); foreach (var i in next) _selection.Add(i); SetPrimaryBox(next[0]); }
                var o = new JsonObject { ["selected"] = next.Count, ["primary"] = next.Count > 0 ? NetIdOf(next[0]) : null };
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpRegSync("prefab_hide_lock", "selection", "Hide / lock prefabs",
            "Hide prefabs (invisible, can't be clicked) or lock them (visible, can't be selected, moved or deleted), like Edit ▸ Hide / Lock. Editor-only: not saved in the map and not an undo step. " +
            "ids (default: the selection) with hidden and/or locked true or false; all true with false unhides / unlocks everything. prefab_query shows hidden / locked. " +
            "Example: {\"ids\": [\"0:12\"], \"locked\": true}.",
            McpS.Obj(("ids", McpIdsSchema()), ("all", McpS.Bool("Every hidden / locked prefab (use with false).", false)), ("hidden", McpS.Bool("Hide (true) or show (false).")), ("locked", McpS.Bool("Lock (true) or unlock (false)."))), "map", a =>
            {
                if (!a.Has("hidden") && !a.Has("locked")) throw new McpArgException("Give hidden and/or locked.");
                JsonArray errs = new JsonArray();
                var list = a.Bool("all", false) ? _selHidden.Concat(_selLocked).Distinct().ToList() : McpIdsOrSelection(a, out errs);
                int h = a.Has("hidden") ? SetHidden(list, a.Bool("hidden", false)) : 0;
                int l = a.Has("locked") ? SetLocked(list, a.Bool("locked", false)) : 0;
                if ((a.Bool("hidden", false) || a.Bool("locked", false)) && list.Any(i => i == _selected || _selection.Contains(i))) Select(null);
                SelectionToolsChanged();
                var o = new JsonObject { ["hidden_changed"] = h, ["locked_changed"] = l, ["hidden_total"] = _selHidden.Count, ["locked_total"] = _selLocked.Count };
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        // ---------------------------------------------------------------- groups
        McpRegSync("group_create", "groups", "Group prefabs",
            "Make prefabs one named group (as Save Selection ▸ Group them together): clicking any member selects all of them, so they move, turn and scale as one. " +
            "2 or more prefabs, one undo step; groups and their names are saved in the map. ids default: the selection. Example: {\"ids\": [\"0:12\", \"0:13\", \"0:14\"], \"name\": \"armoury\"}.",
            McpS.Obj(new[] { "name" }, ("ids", McpIdsSchema()), ("name", McpS.Str("Group name."))), "edit map", a =>
            {
                var list = McpIdsOrSelection(a, out var errs);
                list = McpDropLocked(list, errs);
                int gid = CustomPrefabCopiesGroupAs(list, a.Str("name"), "AI: group");
                if (gid == 0) return McpResult.Err("Nothing grouped: give 2 or more prefabs that aren't locked (boat blocks can't be grouped)." + (errs.Count > 0 ? " " + string.Join("; ", errs.Select(e => (string)e)) : ""));
                var o = new JsonObject { ["group"] = gid, ["name"] = _customGroupNames.TryGetValue(gid, out var nm) ? nm : "", ["members"] = GroupSize(gid) };
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpRegSync("group_list", "groups", "Groups",
            "Groups on the map (made with group_create, Group them together, or by placing a custom prefab): group number, name, member count and, with members true, the member ids. Example: {\"members\": true}.",
            McpS.Obj(("members", McpS.Bool("List member ids (max 200 per group).", false))), "map", a =>
            {
                bool mem = a.Bool("members", false);
                var groups = instances.Where(i => i.GroupId != 0 && InstAlive(i) && i.Node.IsInsideTree()).GroupBy(i => i.GroupId).OrderBy(g => g.Key);
                return McpResult.Of(new JsonObject
                {
                    ["groups"] = McpJArr(groups.Select(g =>
                    {
                        var j = new JsonObject { ["group"] = g.Key, ["name"] = _customGroupNames.TryGetValue(g.Key, out var nm) ? nm : "", ["members"] = g.Count() };
                        if (mem) j["ids"] = McpJArr(g.Take(200).Select(NetIdOf));
                        return (JsonNode)j;
                    }))
                });
            });

        McpRegSync("group_ungroup", "groups", "Ungroup",
            "Split a group back into separate prefabs (Ctrl+Shift+G), one undo step. Example: {\"group\": 3}.",
            McpS.Obj(new[] { "group" }, ("group", McpS.Int("Group number from group_list."))), "edit map", a =>
            {
                int gid = a.Int("group");
                var mem = instances.Where(i => i.GroupId == gid && InstAlive(i) && i.Node.IsInsideTree()).ToList();
                if (mem.Count == 0) throw new McpArgException($"No group {gid} (group_list lists them).");
                int locked = mem.Count(i => _selLocked.Contains(i));
                if (locked > 0) throw new McpArgException($"Group {gid} has {locked} locked member(s) (unlock them with prefab_hide_lock).");
                _selection.Clear(); foreach (var i in mem) _selection.Add(i); SetPrimaryBox(mem[0]);
                UngroupSelectionAs("AI: ungroup");
                return McpResult.Of(new JsonObject { ["group"] = gid, ["ungrouped"] = mem.Count - GroupSize(gid) });
            });

        McpRegSync("group_rename", "groups", "Rename a group",
            "Give a group a new name (saved in the map). Not an undo step. Example: {\"group\": 3, \"name\": \"barracks\"}.",
            McpS.Obj(new[] { "group", "name" }, ("group", McpS.Int("Group number from group_list.")), ("name", McpS.Str("New name."))), "edit map", a =>
            {
                int gid = a.Int("group");
                if (GroupSize(gid) == 0) throw new McpArgException($"No group {gid} (group_list lists them).");
                string nm = Path.GetFileName(a.Str("name").Replace('\\', '/')).Trim();
                if (nm.Length == 0) throw new McpArgException("Give a name.");
                _customGroupNames[gid] = nm;
                foreach (var i in instances.Where(i => i.GroupId == gid && InstAlive(i))) i.Modified = true;
                return McpResult.Of(new JsonObject { ["group"] = gid, ["name"] = nm });
            });

        // ---------------------------------------------------------------- custom prefab save
        McpRegSync("custom_prefab_save", "prefabs", "Save a custom prefab",
            "Save prefabs as a custom prefab file in the custom prefabs folder (Save Selection as Custom Prefab / Create Custom Prefab), so custom_prefab_place can place copies. " +
            "ids (default: the selection) saves those prefabs (with their IO); region [{x, z}, …] (3+ points) saves everything inside it plus the terrain layers chosen in copy. " +
            "group true also makes the saved prefabs one named group on this map (ids only). name may include a sub-folder (\"dungeons/armoury\"); overwrite replaces a file of that name. " +
            "Example: {\"name\": \"dungeons/armoury\", \"ids\": [\"0:12\", \"0:13\"], \"group\": true}.",
            McpS.Obj(new[] { "name" }, ("name", McpS.Str("File name (folder/name saves into a sub-folder).")), ("ids", McpIdsSchema()),
                ("region", McpS.Arr(McpS.Obj(new[] { "x", "z" }, ("x", McpS.Num(null)), ("z", McpS.Num(null))), "Polygon (m) to save instead of ids.", 3, 512)),
                ("copy", McpS.Obj(("prefabs", McpS.Bool(null, true)), ("height", McpS.Bool(null, true)), ("splat", McpS.Bool(null, true)), ("biome", McpS.Bool(null, true)), ("alpha", McpS.Bool(null, true)), ("topology", McpS.Bool(null, true)), ("paths", McpS.Bool(null, true))).Desc("Region only: what to copy.")),
                ("group", McpS.Bool("Group the saved prefabs on this map (ids only, default false).", false)), ("overwrite", McpS.Bool("Replace an existing file (default false).", false))), "edit map", a =>
            {
                string safe = CustomPrefabCreateSafeName(a.Str("name"));
                if (safe.Length == 0) throw new McpArgException("Give a name for the custom prefab.");
                if (File.Exists(CustomPrefabCreatePathFor(safe)) && !a.Bool("overwrite", false)) throw new McpArgException($"A custom prefab named '{safe}' already exists (overwrite true replaces it).");
                var opts = new CustomPrefabCopyOptions();
                List<Vector2> poly = null; List<Inst> sel = null; JsonArray errs = new JsonArray();
                if (a.Has("region"))
                {
                    poly = a.Arr("region").Select(n => { var p = a.Sub(n); return new Vector2(p.F("x"), -p.F("z")); }).ToList();
                    if (poly.Count < 3) throw new McpArgException("region needs 3 or more points.");
                    var cp = new McpArgs(a.Obj("copy") ?? new JsonObject());
                    opts.Prefabs = cp.Bool("prefabs", true); opts.Height = cp.Bool("height", true); opts.Splat = cp.Bool("splat", true); opts.Biome = cp.Bool("biome", true);
                    opts.Alpha = cp.Bool("alpha", true); opts.Topo = cp.Bool("topology", true); opts.Paths = cp.Bool("paths", true);
                }
                else sel = McpIdsOrSelection(a, out errs);
                string file = CustomPrefabCreateSave(safe, poly, sel, opts, out string msg);
                if (file == null) return McpResult.Err(msg ?? "Nothing was saved (see get_log).");
                RebuildPrefabTree(_search?.Text ?? "");
                int gid = sel != null && a.Bool("group", false) ? CustomPrefabCopiesGroupAs(sel, safe, "AI: group") : 0;
                var o = new JsonObject { ["file"] = Path.GetRelativePath(CustomPrefabDir, file).Replace('\\', '/') };
                if (gid != 0) o["group"] = gid;
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        // ---------------------------------------------------------------- snapping
        McpRegSync("prefab_snap", "prefabs", "Snap to ground / water / surface",
            "Put prefabs' origins on the ground (terrain or sea bed), on the water surface (sea, lakes, rivers, prefab pools), like the Inspector's snap buttons, " +
            "or on the surface below them (to surface: the first prefab top or terrain under the origin, as surface_height; the prefab itself and the other members of its group " +
            "are ignored, and the ray starts 1 m above the origin unless from_y is given); one undo step. " +
            "With to water, prefabs that are not over water are left alone. ids default: the selection. Example: {\"ids\": [\"0:12\"], \"to\": \"surface\"}.",
            McpS.Obj(("ids", McpIdsSchema()), ("to", McpS.Str("ground (default), water or surface.", "ground", "ground", "water", "surface")),
                ("from_y", McpS.Num("to surface: height (m) the downward ray starts at. Default: 1 m above each prefab's origin.")),
                ("height_offset", McpS.Num("to surface: added to the surface height (m).", null, null, 0))), "edit map", a =>
            {
                string to = a.Str("to", "ground");
                bool water = to == "water", surf = to == "surface";
                var list = McpIdsOrSelection(a, out var errs);
                list = McpDropLocked(list, errs);
                var ops = new List<IUndoable>(); var moved = new List<Inst>();
                foreach (var ins in list)
                {
                    var after = water ? SnapWaterXf(ins) : surf ? McpSnapSurfaceXf(ins, a, errs) : SnapGroundXf(ins);
                    if (after == null) continue;
                    var before = ins.Node.GlobalTransform;
                    ins.Node.GlobalTransform = after.Value; ins.Modified = true;
                    ops.Add(new TransformOp(this, ins, before, after.Value)); moved.Add(ins);
                }
                if (ops.Count > 0) Push(new CompositeOp($"AI: snap to {to} ({ops.Count})", ops));
                var o = new JsonObject { ["moved"] = moved.Count, ["of"] = list.Count, ["prefabs"] = McpJArr(moved.Select(i => (JsonNode)McpInstJson(i, false))) };
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpRegSync("surface_height", "prefabs", "Surface heights",
            "Height of the first solid surface straight down at each point: the top of a prefab (foundation, floor, rock, cliff, deployable…) or the terrain, whichever is " +
            "higher (up to 500 points). DC dungeons and arenas stand on admin rocks and building blocks above the terrain, so use this instead of terrain_sample there. " +
            "Hits the drawn triangles of prefabs that have colliders on the layers players walk on (trigger colliders don't count); hidden prefabs, trigger volumes and " +
            "invisible collider shapes are skipped. from_y starts the ray lower (the floor under a roof); ignore_ids skips prefabs. Returns y, slope_deg, normal, " +
            "and hit (\"prefab\" with its id and path, or \"terrain\"); y is null when nothing is below from_y. " +
            "Example: {\"points\": [{\"x\": 100, \"z\": 100}], \"from_y\": 60}.",
            McpS.Obj(new[] { "points" }, ("points", McpS.Arr(McpS.Obj(new[] { "x", "z" }, ("x", McpS.Num("x (m, east +)")), ("z", McpS.Num("z (m, north +)"))), "Points to test.", 1, 500)),
                ("from_y", McpS.Num("Height (m) the downward ray starts at. Default: above everything.")), ("ignore_ids", McpS.Arr(McpS.Str(null), "Prefab ids to ignore.", null, 5000))), "map", a =>
            {
                var pts = a.Arr("points");
                if (pts.Count > 500) throw new McpArgException("at most 500 points per call");
                float from = a.F("from_y", McpSurfaceTop);
                HashSet<Inst> ign = null; var errs = new JsonArray();
                if (a.Has("ignore_ids"))
                {
                    var byId = McpInstById(); ign = new HashSet<Inst>();
                    foreach (var n in a.Arr("ignore_ids")) { string id = (string)n; if (byId.TryGetValue(id, out var ins)) ign.Add(ins); else errs.Add((JsonNode)$"{id}: no such prefab"); }
                }
                var outp = new JsonArray();
                foreach (var pn in pts)
                {
                    var p = a.Sub(pn); float x = p.F("x"), z = p.F("z"); McpInMap(x, z);
                    var o = new JsonObject { ["x"] = x, ["z"] = z };
                    if (!McpSurfaceAt(x, z, from, ign, out float y, out var nrm, out var hit)) { o["y"] = null; o["hit"] = "none"; outp.Add(o); continue; }
                    o["y"] = R2(y); o["slope_deg"] = Math.Round(Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(nrm.Y, -1f, 1f))), 1);
                    o["normal"] = new JsonObject { ["x"] = Math.Round(nrm.X, 3), ["y"] = Math.Round(nrm.Y, 3), ["z"] = Math.Round(-nrm.Z, 3) };
                    if (hit != null) { o["hit"] = "prefab"; o["id"] = NetIdOf(hit); o["path"] = InstPath(hit); } else o["hit"] = "terrain";
                    outp.Add(o);
                }
                var r = new JsonObject { ["points"] = outp };
                if (errs.Count > 0) r["errors"] = errs;
                return McpResult.Of(r);
            });

        McpRegSync("prefab_sockets", "prefabs", "Prefab sockets",
            "Join points of modular prefabs (rail pieces, sewer tunnels, underwater lab modules, train tunnel cells and stairs), as View ▸ Show Sockets draws them: name, type, male / female, " +
            "position and forward direction. With id: world metres for that placed prefab; with path: the prefab's own space. A piece joins another when one socket sits on the other with " +
            "opposite forward directions. Example: {\"id\": \"0:12\"}.",
            McpS.Obj(("id", McpS.Str("Placed prefab id.")), ("path", McpS.Str("Prefab path (from prefab_search)."))), "", a =>
            {
                Inst ins = null;
                string path = a.Opt("path")?.Trim().ToLowerInvariant();
                if (a.Has("id")) { string id = a.Str("id"); if (!McpInstById().TryGetValue(id, out ins)) throw new McpArgException($"{id}: no such prefab"); path = InstPath(ins); }
                if (string.IsNullOrEmpty(path)) throw new McpArgException("Give id or path.");
                var defs = PfsLookup(path, false) ?? PfsScan(path) ?? new List<PfsDef>();
                var xf = ins != null ? ins.Node.GlobalTransform : Transform3D.Identity;
                return McpResult.Of(new JsonObject
                {
                    ["path"] = path, ["space"] = ins != null ? "world" : "prefab",
                    ["sockets"] = McpJArr(defs.Select(d =>
                    {
                        var p = xf * d.Pos; var f = (xf.Basis * d.Fwd).Normalized();
                        return (JsonNode)new JsonObject { ["name"] = d.Name, ["type"] = d.Type, ["male"] = d.Male, ["female"] = d.Female, ["x"] = R2(p.X), ["y"] = R2(p.Y), ["z"] = R2(-p.Z),
                            ["forward"] = new JsonObject { ["x"] = R2(f.X), ["y"] = R2(f.Y), ["z"] = R2(-f.Z) } };
                    }))
                });
            });
    }

    // ---------------------------------------------------------------- surfaces
    // A straight-down ray on BuildingRay.cs's solids grid: prefabs that have colliders on the layers players walk on
    // (PlayMoveMask, so trigger-layer colliders don't count; building blocks count as Construction), hit on their drawn
    // triangles as the building planner's aim does, or the terrain. Hidden prefabs, trigger volumes and the see-through
    // collider shapes of prefabs that draw nothing (InvisiblePrefabs.cs) are skipped, so the answer doesn't change with
    // View ▸ Show Gizmos / Show Volumes. Godot space inside; normal is a Godot unit vector pointing up.
    const float McpSurfaceTop = 4000f;

    bool McpSurfaceAt(float ux, float uz, float fromY, ICollection<Inst> ignore, out float y, out Vector3 normal, out Inst hit)
    {
        float gx = ux, gz = -uz;
        hit = null; normal = Vector3.Up;
        y = HeightBilinear(gx, gz);
        bool any = y <= fromY;
        if (any) normal = TerrainNormal(new Vector3(gx, y, gz));
        else y = float.NegativeInfinity;
        BpGridEnsure();
        if (!_bpGrid.TryGetValue(((int)Mathf.Floor(gx / BpCell), (int)Mathf.Floor(gz / BpCell)), out var cell)) return any;
        var o = new Vector3(gx, fromY, gz);
        foreach (var so in cell)
        {
            var b = so.Box;
            if ((so.Mask & PlayMoveMask) == 0 || b.End.Y <= y || b.Position.Y > fromY) continue;
            if (gx < b.Position.X - 0.01f || gx > b.End.X + 0.01f || gz < b.Position.Z - 0.01f || gz > b.End.Z + 0.01f) continue;
            var ins = so.Ins;
            if (!InstAlive(ins) || (ignore != null && ignore.Contains(ins)) || _selHidden.Contains(ins) || _hiddenByFilter.Contains(ins) || IsTriggerVolume(InstPath(ins))) continue;
            if (!McpRayDownMesh(ins, o, out float t, out var n)) continue;
            float hy = fromY - t;
            if (hy > y) { y = hy; normal = n; hit = ins; any = true; }
        }
        return any;
    }

    // Nearest drawn triangle of one prefab straight down from o (PickRefineFast with the triangle's normal).
    bool McpRayDownMesh(Inst ins, Vector3 o, out float t, out Vector3 normal)
    {
        t = 0f; normal = Vector3.Up;
        var g = InstGeoOf(ins, true);
        if (g == null) { float tf = 0f; if (!PickRefineFast(ins, o, Vector3.Down, ref tf)) return false; t = tf; return true; }
        float best = float.MaxValue;
        for (int i = 0; i < g.Meshes.Length; i++)
        {
            var bx = g.Box[i];
            if (g.Overlay[i] || g.NoPick[i] || o.X < bx.Position.X - 0.01f || o.X > bx.End.X + 0.01f || o.Z < bx.Position.Z - 0.01f || o.Z > bx.End.Z + 0.01f) continue;
            if (bx.Position.Y > o.Y || o.Y - bx.End.Y >= best) continue;
            var mi = g.Meshes[i];
            if (mi.Mesh == null || !mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly || InvisiblePrefabsNode(mi)) continue;
            string nm = mi.Name.ToString();
            if (nm == "Gizmo" || nm == "VolumeGizmo" || nm.StartsWith("VolView") || nm.StartsWith("RadiationSphere")) continue;
            var tm = PickTriMesh(mi.Mesh);
            if (tm == null) continue;   // lines / points: not a surface
            var xf = g.Xf * g.Local[i];
            var inv = xf.AffineInverse();
            var r = tm.IntersectRay(inv * o, inv.Basis * Vector3.Down);
            if (r.Count == 0) continue;
            var wp = xf * r["position"].AsVector3();
            float th = o.Y - wp.Y;
            if (th < 0f || th >= best) continue;
            best = th;
            var ln = r.ContainsKey("normal") ? r["normal"].AsVector3() : Vector3.Up;
            var wn = (inv.Basis.Transposed() * ln).Normalized();
            normal = wn.Y < 0f ? -wn : wn;
        }
        if (best == float.MaxValue) return false;
        t = best;
        return true;
    }

    // prefab_snap to surface: the origin onto the first surface below it, ignoring the prefab and its group.
    Transform3D? McpSnapSurfaceXf(Inst ins, McpArgs a, JsonArray errs)
    {
        var xf = ins.Node.GlobalTransform;
        var ign = new HashSet<Inst> { ins };
        if (ins.GroupId != 0) foreach (var i in instances) if (i.GroupId == ins.GroupId) ign.Add(i);
        float from = a.Has("from_y") ? a.F("from_y") : xf.Origin.Y + 1f;
        if (!McpSurfaceAt(xf.Origin.X, -xf.Origin.Z, from, ign, out float y, out _, out _)) { errs.Add((JsonNode)$"{NetIdOf(ins)}: no surface below y {from:F1}"); return null; }
        float dy = y + a.F("height_offset", 0) - xf.Origin.Y;
        if (!float.IsFinite(dy) || Mathf.Abs(dy) < 0.001f) return null;
        xf.Origin += new Vector3(0, dy, 0);
        return xf;
    }
}
