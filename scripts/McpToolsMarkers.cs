using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant tools (Mcp.cs) for named prefabs and markers (Markers.cs): prefab_name, marker_add, marker_list, marker_move
// and marker_delete. Each edit is one undo step. Names show in prefab_query and prefab_export, and prefab_export also lists
// the markers, so a layout converter gets both from one file.
public partial class Main
{
    JsonObject MarkerJson(MarkerRec m) => new()
    {
        ["id"] = "mk:" + m.Id, ["name"] = m.Name, ["tag"] = m.Tag, ["x"] = R2(m.X), ["y"] = R2(m.Y), ["z"] = R2(m.Z),
        ["rotation"] = new JsonObject { ["x"] = R2(m.Rx), ["y"] = R2(m.Ry), ["z"] = R2(m.Rz) },
    };

    MarkerRec MarkerById(string id)
    {
        if (id == null) return null;
        string s = id.StartsWith("mk:", StringComparison.OrdinalIgnoreCase) ? id[3..] : id;
        return int.TryParse(s, out int k) ? _markers.FirstOrDefault(m => m.Id == k) : null;
    }

    // Markers an item names: id, else every marker with this exact name.
    List<MarkerRec> MarkersOf(McpArgs it)
    {
        if (it.Has("id")) { var m = MarkerById(it.Str("id")); return m == null ? new List<MarkerRec>() : new List<MarkerRec> { m }; }
        if (it.Has("name")) { string n = it.Str("name"); return _markers.Where(m => string.Equals(m.Name, n, StringComparison.OrdinalIgnoreCase)).ToList(); }
        throw new McpArgException("each item needs id or name");
    }

    // Height for a marker at (ux, uz): y, else on the first prefab top or terrain below (on_surface), else on the ground.
    float MarkerY(McpArgs it, float ux, float uz, out string err)
    {
        err = null;
        if (it.Has("y")) return it.F("y");
        if (it.Bool("on_surface", false))
        {
            if (McpSurfaceAt(ux, uz, it.F("from_y", McpSurfaceTop), null, out float sy, out _, out _)) return sy + it.F("height_offset", 0);
            err = "no surface below";
        }
        return McpGroundY(ux, uz) + it.F("height_offset", 0);
    }

    JsonArray MarkerNameWarnings(IEnumerable<string> names)
    {
        var w = new JsonArray();
        foreach (var n in names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            int c = _markers.Count(m => string.Equals(m.Name, n, StringComparison.OrdinalIgnoreCase)) + _prefabNames.Values.Count(v => string.Equals(v, n, StringComparison.OrdinalIgnoreCase));
            if (c > 1) w.Add((JsonNode)$"the name '{n}' is used {c} times (allowed; markers and prefabs are found by id when names repeat)");
        }
        return w;
    }

    void McpToolsMarkers()
    {
        McpRegSync("prefab_name", "prefabs", "Name prefabs",
            "Give placed prefabs a name that is saved with the map (the RustBuild data, not the game's prefab list) and shows in prefab_query and prefab_export, " +
            "for example the door a layout converter should lock (\"boss_door\"). \"\" clears a name. Names may repeat (a warning says so). One undo step. " +
            "Example: {\"items\": [{\"id\": \"0:12\", \"name\": \"boss_door\"}]}.",
            McpS.Obj(new[] { "items" }, ("items", McpS.Arr(McpS.Obj(new[] { "id", "name" }, ("id", McpS.Str("Prefab id.")), ("name", McpS.Str("Name (\"\" clears it)."))), "Names to set.", 1, 5000))), "edit map", a =>
            {
                var byId = McpInstById(); var edits = new List<(Inst, string, string)>(); var errs = new JsonArray();
                foreach (var n in a.Arr("items"))
                {
                    var it = a.Sub(n); string id = it.Str("id");
                    if (!byId.TryGetValue(id, out var ins)) { errs.Add((JsonNode)$"{id}: no such prefab"); continue; }
                    if (_selLocked.Contains(ins)) { errs.Add((JsonNode)$"{id}: locked (unlock it with prefab_hide_lock)"); continue; }
                    string name = (it.Str("name", "") ?? "").Trim();
                    edits.Add((ins, PrefabName(ins), name.Length == 0 ? null : name));
                }
                foreach (var (i, _, after) in edits) PrefabNameSet(i, after);
                if (edits.Count > 0) Push(new PrefabNameOp(this, edits, $"AI: name prefabs ({edits.Count})"));
                var o = new JsonObject { ["named"] = edits.Count };
                var w = MarkerNameWarnings(edits.Select(e => e.Item3)); if (w.Count > 0) o["warnings"] = w;
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpRegSync("marker_add", "markers", "Add markers",
            "Add named points that are not prefabs (player starts, NPC waypoints, spawn spots), saved with the map in the RustBuild data and listed by prefab_export. " +
            "Per item: name, optional tag (free text, for example spawn, waypoint, npc: it sets the colour and lets a converter pick them out), x, z (m), and y, " +
            "or on_surface true (on the first prefab top or terrain below, as surface_height; from_y starts the ray lower), else the ground; height_offset is added. " +
            "yaw (deg clockwise from north) or rotation {x,y,z} (Unity euler). Drawn as a diamond with an arrow along its facing (hidden with View ▸ Show Gizmos off). " +
            "One undo step; returns ids such as \"mk:3\". Example: {\"items\": [{\"name\": \"wp_1\", \"tag\": \"waypoint\", \"x\": 10, \"z\": 20, \"on_surface\": true, \"yaw\": 90}]}.",
            McpS.Obj(new[] { "items" }, ("items", McpS.Arr(McpS.Obj(new[] { "name", "x", "z" }, ("name", McpS.Str("Name.")), ("tag", McpS.Str("Tag (free text).")),
                ("x", McpS.Num("x (m, east +)")), ("z", McpS.Num("z (m, north +)")), ("y", McpS.Num("Height (m). Default: the ground, or the surface with on_surface.")),
                ("on_surface", McpS.Bool("Put it on the first prefab top or terrain below.", false)), ("from_y", McpS.Num("on_surface: start the ray at this height (m).")),
                ("height_offset", McpS.Num("Added to the ground / surface height (m).")), ("yaw", McpS.Num("Facing (deg clockwise from north).")),
                ("rotation", McpS.Obj(("x", McpS.Num(null)), ("y", McpS.Num(null)), ("z", McpS.Num(null))))), "Markers to add.", 1, 5000))), "edit map", a =>
            {
                var before = MarkersSnapshot(); var ids = new JsonArray(); var errs = new JsonArray(); var names = new List<string>();
                int k = -1, next = MarkerNextId();
                foreach (var n in a.Arr("items"))
                {
                    k++;
                    var it = a.Sub(n);
                    float x = it.F("x"), z = it.F("z");
                    try { McpInMap(x, z, $"item {k}"); } catch (McpArgException e) { errs.Add((JsonNode)$"item {k}: {e.Message}"); continue; }
                    float y = MarkerY(it, x, z, out string err);
                    if (err != null) { errs.Add((JsonNode)$"item {k}: {err}"); continue; }
                    var rot = it.Obj("rotation");
                    var m = new MarkerRec
                    {
                        Id = next++, Name = it.Str("name").Trim(), Tag = (it.Str("tag", "") ?? "").Trim(), X = x, Y = y, Z = z,
                        Rx = rot != null ? it.Sub(rot).F("x", 0) : 0f, Ry = rot != null ? it.Sub(rot).F("y", 0) : it.F("yaw", 0), Rz = rot != null ? it.Sub(rot).F("z", 0) : 0f,
                    };
                    _markers.Add(m); ids.Add((JsonNode)("mk:" + m.Id)); names.Add(m.Name);
                }
                if (ids.Count > 0) MarkersPush($"AI: add markers ({ids.Count})", before);
                var o = new JsonObject { ["ids"] = ids };
                var w = MarkerNameWarnings(names); if (w.Count > 0) o["warnings"] = w;
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpRegSync("marker_list", "markers", "List markers",
            "Markers on the map (marker_add): id, name, tag, x, y, z, rotation. Optional filters: tag, name (words that must appear in the name), area (shape circle / rect, as prefab_query). " +
            "Example: {\"tag\": \"waypoint\"}.",
            McpS.Obj(("tag", McpS.Str("Only this tag.")), ("name", McpS.Str("Words that must appear in the name.")),
                ("shape", McpS.Str("map (default), circle or rect.", "map", "map", "circle", "rect")), ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius")),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z"))), "map", a =>
            {
                var ar = McpAreaOf(a, true); ar.Fall = 0;
                string tag = a.Opt("tag"); var tok = SearchTokens(a.Str("name", ""));
                var hits = _markers.Where(m => ar.W(m.X, m.Z) > 0 && (tag == null || string.Equals(m.Tag, tag, StringComparison.OrdinalIgnoreCase)) && (tok.Length == 0 || SearchMatch(m.Name ?? "", tok))).ToList();
                return McpResult.Of(new JsonObject { ["total"] = hits.Count, ["markers"] = McpJArr(hits.Select(m => (JsonNode)MarkerJson(m))) });
            });

        McpRegSync("marker_move", "markers", "Move / rename markers",
            "Change markers by id (\"mk:3\") or by name (every marker with that name). Per item: x, y, z (absolute m), dx, dy, dz (relative m), on_surface true (drop onto the " +
            "first prefab top or terrain below its new x, z), yaw or rotation {x,y,z}, rotate_by (deg added to the yaw), new_name, tag. One undo step. " +
            "Example: {\"items\": [{\"id\": \"mk:3\", \"dx\": 2, \"yaw\": 180}]}.",
            McpS.Obj(new[] { "items" }, ("items", McpS.Arr(McpS.Obj(("id", McpS.Str("Marker id.")), ("name", McpS.Str("Marker name (instead of id).")),
                ("x", McpS.Num(null)), ("y", McpS.Num(null)), ("z", McpS.Num(null)), ("dx", McpS.Num(null)), ("dy", McpS.Num(null)), ("dz", McpS.Num(null)),
                ("on_surface", McpS.Bool(null, false)), ("from_y", McpS.Num(null)), ("height_offset", McpS.Num(null)), ("yaw", McpS.Num(null)), ("rotate_by", McpS.Num(null)),
                ("rotation", McpS.Obj(("x", McpS.Num(null)), ("y", McpS.Num(null)), ("z", McpS.Num(null)))), ("new_name", McpS.Str(null)), ("tag", McpS.Str(null))), "Changes.", 1, 5000))), "edit map", a =>
            {
                var before = MarkersSnapshot(); var errs = new JsonArray(); var changed = new HashSet<int>(); var names = new List<string>();
                int k = -1;
                foreach (var n in a.Arr("items"))
                {
                    k++;
                    var it = a.Sub(n);
                    List<MarkerRec> ms;
                    try { ms = MarkersOf(it); } catch (McpArgException e) { errs.Add((JsonNode)$"item {k}: {e.Message}"); continue; }
                    if (ms.Count == 0) { errs.Add((JsonNode)$"item {k}: no such marker"); continue; }
                    foreach (var m in ms)
                    {
                        float x = it.Has("x") ? it.F("x") : m.X + it.F("dx", 0), z = it.Has("z") ? it.F("z") : m.Z + it.F("dz", 0);
                        try { McpInMap(x, z, $"item {k}"); } catch (McpArgException e) { errs.Add((JsonNode)$"item {k}: {e.Message}"); continue; }
                        float y = m.Y + it.F("dy", 0);
                        if (it.Has("y") || it.Bool("on_surface", false)) { y = MarkerY(it, x, z, out string err); if (err != null) { errs.Add((JsonNode)$"item {k}: {err}"); continue; } }
                        m.X = x; m.Y = y; m.Z = z;
                        if (it.Obj("rotation") is JsonObject ro) { var r = it.Sub(ro); m.Rx = r.F("x", 0); m.Ry = r.F("y", 0); m.Rz = r.F("z", 0); }
                        else if (it.Has("yaw")) m.Ry = it.F("yaw");
                        if (it.Has("rotate_by")) m.Ry = Mathf.PosMod(m.Ry + it.F("rotate_by"), 360f);
                        if (it.Has("new_name")) { m.Name = it.Str("new_name").Trim(); names.Add(m.Name); }
                        if (it.Has("tag")) m.Tag = (it.Str("tag") ?? "").Trim();
                        changed.Add(m.Id);
                    }
                }
                if (changed.Count > 0) MarkersPush($"AI: move markers ({changed.Count})", before);
                var o = new JsonObject { ["changed"] = changed.Count };
                var w = MarkerNameWarnings(names); if (w.Count > 0) o["warnings"] = w;
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpRegSync("marker_delete", "markers", "Delete markers",
            "Delete markers by ids (\"mk:3\"), by tag (every marker with it) or by name (every marker with that name). One undo step. Example: {\"tag\": \"waypoint\"}.",
            McpS.Obj(("ids", McpS.Arr(McpS.Str(null), "Marker ids.")), ("tag", McpS.Str("Delete every marker with this tag.")), ("name", McpS.Str("Delete every marker with this name."))), "edit map destructive", a =>
            {
                if (!a.Has("ids") && !a.Has("tag") && !a.Has("name")) throw new McpArgException("give ids, tag or name");
                var ids = a.Has("ids") ? a.Arr("ids").Select(n => MarkerById((string)n)).Where(m => m != null).Select(m => m.Id).ToHashSet() : new HashSet<int>();
                string tag = a.Opt("tag"), name = a.Opt("name");
                var before = MarkersSnapshot();
                int removed = _markers.RemoveAll(m => ids.Contains(m.Id) || (tag != null && string.Equals(m.Tag, tag, StringComparison.OrdinalIgnoreCase)) || (name != null && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)));
                if (removed > 0) MarkersPush($"AI: delete markers ({removed})", before);
                return McpResult.Of(new JsonObject { ["deleted"] = removed });
            });
    }
}
