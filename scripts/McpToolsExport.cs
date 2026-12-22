using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant tool (Mcp.cs): prefab_export writes placed prefabs as JSON, so tools outside the editor (a plugin's layout
// converter) can read a layout without parsing the .map: transform in Unity space, prefab id, entity flag, group, building
// block grade / skin / colour / wallpapers (BuildingSkins.cs, as McpBlockJson), entity settings (McpEntityJson,
// McpToolsEntityData.cs; sign images as their URL or byte count, never the picture) and IO wires (IOEntityRec outputs, the
// target by id). Read-only; with a path it writes that file.
public partial class Main
{
    const int McpExportInlineMax = 2000;

    static double McpR4(double v) => Math.Round(v, 4);
    static double McpDeg(double v) { v = Math.Round(v, 3); return v >= 360 ? v - 360 : v; }

    JsonObject McpExportJson(Inst ins, Dictionary<Inst, IOEntityRec> ioOf)
    {
        var g = ins.Node.GlobalTransform; var b = g.Basis;
        var e = GodotQuatToUnityEuler(b.GetRotationQuaternion());
        string p = InstPath(ins);
        uint pid = ins.Id != 0 ? ins.Id : (pool.TryGetId(p) ?? 0u);
        var o = new JsonObject
        {
            ["id"] = NetIdOf(ins), ["path"] = p, ["prefab_id"] = pid,
            ["position"] = new JsonObject { ["x"] = McpR4(g.Origin.X), ["y"] = McpR4(g.Origin.Y), ["z"] = McpR4(-g.Origin.Z) },
            ["rotation"] = new JsonObject { ["x"] = McpDeg(e.X), ["y"] = McpDeg(e.Y), ["z"] = McpDeg(e.Z) },
            ["scale"] = new JsonObject { ["x"] = McpR4(b.X.Length()), ["y"] = McpR4(b.Y.Length()), ["z"] = McpR4(b.Z.Length()) },
            ["entity"] = McpIsEntity(p),
        };
        if (ins.GroupId != 0) { o["group"] = ins.GroupId; o["group_name"] = _customGroupNames.TryGetValue(ins.GroupId, out var gn) ? gn : ""; }
        if (PrefabName(ins) is string pn) o["name"] = pn;   // Markers.cs: prefab_name
        if (IsBlockInst(ins))
        {
            o["grade"] = GradeNames[Math.Clamp(BlockGrade(ins), 0, 4)].ToLowerInvariant();
            if (BsBlock(ins) && BsOf(ins) is BsRec r)
            {
                if (r.Skin != 0) o["skin"] = r.Skin;
                if (BsColourApplies(ins, r)) o["colour"] = r.Colour;
                var wp = new JsonObject();
                for (int side = 0; side < 2; side++)
                {
                    int cat = BsCategory(p, side);
                    if (cat > 0 && r.W(side) >= 0) wp[side == 0 ? "soft" : "hard"] = new JsonObject { ["id"] = r.W(side), ["name"] = BsWpName(cat, r.W(side)) };
                }
                if (wp.Count > 0) o["wallpapers"] = wp;
            }
        }
        else if (_ext.TryGetValue(ins, out var xr) && xr.Skin != 0) o["skin"] = xr.Skin;
        if (_ext.TryGetValue(ins, out var rec) && !rec.Empty && IsExtInst(ins))
        {
            var ext = McpEntityJson(ins, false);
            ext.Remove("io");
            if (ext.Count > 0) o["ext"] = ext;
        }
        if (ioOf.TryGetValue(ins, out var io))
        {
            var outs = new JsonArray();
            for (int s = 0; s < io.outputs.Count; s++)
            {
                var c = io.outputs[s]; if (c == null) continue;
                int k = FindRecAt(c.fullPath, c.x, c.y, c.z);
                var tgt = k >= 0 ? _io[k].Inst : null;
                var w = new JsonObject { ["slot"] = s, ["target_id"] = tgt != null && InstAlive(tgt) ? NetIdOf(tgt) : null, ["target_slot"] = c.connectedTo };
                if (tgt == null) w["target_path"] = c.fullPath;
                outs.Add(w);
            }
            var def = GetIODef(p);
            var j = new JsonObject { ["class"] = def?.Class ?? "", ["outputs"] = outs };
            if (def != null && McpIoFields.Any(f => f.Applies(def.Class))) j["settings"] = McpIoSettingsJson(ins, def, io);
            o["io"] = j;
        }
        return o;
    }

    void McpToolsExport()
    {
        McpRegSync("prefab_export", "prefabs", "Export prefabs to JSON",
            "Export placed prefabs as JSON for tools outside the editor (a layout converter): by ids, by area (shape circle / rect, as prefab_query) or the whole map " +
            "(default), optionally filtered by query words / category. Per prefab: id, path, prefab_id, position, rotation (Unity euler degrees, as prefab_query), scale {x,y,z}, " +
            "entity, group and group_name, grade / skin / colour / wallpapers (building blocks), skin (entities), ext (entity settings that are set: skin, code, " +
            "respawn_min / respawn_max, sign images as url or bytes), io (class, settings, outputs [{slot, target_id, target_slot}]) and name (prefab_name). " +
            "Top level: map_size, exported_at (UTC), count, and markers (marker_add: id, name, tag, x, y, z, rotation; those in the area, or all for ids / the whole map). " +
            $"With path (must end in .json; its folder is made if missing; an existing file is only replaced with overwrite true) the file is written and the reply says where; without it the JSON is the reply (at most {McpExportInlineMax} prefabs). " +
            "Example: {\"shape\": \"circle\", \"x\": 100, \"z\": 100, \"radius\": 60, \"path\": \"C:/exports/dungeon.json\"}.",
            McpS.Obj(("ids", McpS.Arr(McpS.Str(null), "Prefab ids (instead of an area).", null, 200000)), ("query", McpS.Str("Words that must appear in the path.")), ("category", McpS.Str("Library category (as in prefab_search).")),
                ("shape", McpS.Str("map (default), circle or rect.", "map", "map", "circle", "rect")), ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius")),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z")),
                ("path", McpS.Str("File to write (.json). Without it the JSON comes back inline.")), ("overwrite", McpS.Bool("Replace an existing file at path (default false).", false))), "map", a =>
            {
                string file = a.Opt("path")?.Trim();
                if (file != null && !file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new McpArgException("path must end in .json");
                if (file != null && File.Exists(file) && !a.Bool("overwrite", false)) throw new McpArgException($"{file} already exists (overwrite true replaces it).");
                var errs = new JsonArray();
                List<Inst> list;
                if (a.Has("ids"))
                {
                    var byId = McpInstById(); list = new List<Inst>();
                    foreach (var n in a.Arr("ids")) { string id = (string)n; if (byId.TryGetValue(id, out var ins)) list.Add(ins); else errs.Add((JsonNode)$"{id}: no such prefab"); }
                    list = list.Distinct().ToList();
                }
                else
                {
                    var ar = McpAreaOf(a, true); ar.Fall = 0;
                    var tok = SearchTokens(a.Str("query", "")); int cat = McpTypeIndex(a.Opt("category"));
                    list = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree()).Where(i =>
                    {
                        var p = i.Node.GlobalPosition; if (ar.W(p.X, -p.Z) <= 0) return false;
                        string path = InstPath(i) ?? "";
                        return (tok.Length == 0 || SearchMatch(path, tok)) && (cat < 0 || (LibTypeBits(path) & (1 << cat)) != 0);
                    }).ToList();
                }
                if (file == null && list.Count > McpExportInlineMax)
                    throw new McpArgException($"{list.Count} prefabs is more than {McpExportInlineMax} for an inline reply: give a path (.json) to write them to a file.");
                var ioOf = new Dictionary<Inst, IOEntityRec>();
                foreach (var r in _io) if (r.Inst != null && RecLive(r) && !ioOf.ContainsKey(r.Inst)) ioOf[r.Inst] = r;
                var arr = new JsonArray();
                foreach (var ins in list) arr.Add((JsonNode)McpExportJson(ins, ioOf));
                var root = new JsonObject { ["map_size"] = _heightSize, ["exported_at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture), ["count"] = arr.Count, ["prefabs"] = arr };
                // Markers.cs: the markers go with the layout, so a converter gets prefabs, names and points from one file.
                var mar = a.Has("ids") ? null : McpAreaOf(a, true); if (mar != null) mar.Fall = 0;
                root["markers"] = McpJArr(_markers.Where(m => mar == null || mar.W(m.X, m.Z) > 0).Select(m => (JsonNode)MarkerJson(m)));
                if (errs.Count > 0) root["errors"] = errs.DeepClone();
                if (file == null) return McpResult.Of(root);
                string full;
                try
                {
                    full = Path.GetFullPath(file);
                    var dir = Path.GetDirectoryName(full);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(full, root.ToJsonString(McpJsonPretty), new System.Text.UTF8Encoding(false));
                }
                catch (Exception e) when (e is not McpArgException) { return McpResult.Err($"Could not write {file}: {e.Message}"); }
                var o = new JsonObject { ["path"] = full, ["count"] = arr.Count, ["bytes"] = new FileInfo(full).Length };
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });
    }
}
