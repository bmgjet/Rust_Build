using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RustBuild;

// AI assistant tools (Mcp.cs): prefab library search, place / query / move / delete prefabs, monuments (list, place with
// terrain stamp), custom prefabs. Placement builds nodes like the Prefab Brush (PlacePrefab + Inst + one ScatterOp) and
// monument terrain uses the prefab-terrain stamp (ApplyPrefabTerrainSync). Ids are the editor's instance ids (NetIdOf):
// "m<index>" for prefabs loaded from the file, "<peer>:<n>" for new ones; valid until the map is reopened.
public partial class Main
{
    readonly Dictionary<string, Aabb?> _mcpSizeCache = new();   // local bounds per path (null: no model to measure)
    const int McpSizeBuildBudget = 20;   // uncached prefabs measured per call (each one is built once, off the scene)
    List<(string path, string name)> _mcpMonCache;

    Dictionary<string, Inst> McpInstById()
    {
        var d = new Dictionary<string, Inst>();
        foreach (var ins in instances) if (InstAlive(ins) && ins.Node.IsInsideTree()) d[NetIdOf(ins)] = ins;
        return d;
    }

    JsonObject McpInstJson(Inst ins, bool full = true)
    {
        var g = ins.Node.GlobalTransform;
        var b = g.Basis;
        var e = GodotQuatToUnityEuler(b.GetRotationQuaternion());
        string p = InstPath(ins);
        var o = new JsonObject { ["id"] = NetIdOf(ins), ["path"] = p, ["x"] = R2(g.Origin.X), ["y"] = R2(g.Origin.Y), ["z"] = R2(-g.Origin.Z) };
        if (!full) return o;
        o["rotation"] = new JsonObject { ["x"] = R2(e.X), ["y"] = R2(e.Y), ["z"] = R2(e.Z) };
        var s = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
        o["scale"] = Math.Abs(s.X - s.Y) < 1e-3 && Math.Abs(s.X - s.Z) < 1e-3 ? R2(s.X) : new JsonObject { ["x"] = R2(s.X), ["y"] = R2(s.Y), ["z"] = R2(s.Z) };
        o["grid"] = McpGrid(g.Origin.X, -g.Origin.Z);
        o["entity"] = McpIsEntity(p);
        var mn = p == null ? null : MonumentMapName(p);
        if (mn != null) o["monument"] = mn;
        if (ins.GroupId != 0) { o["group"] = ins.GroupId; if (_customGroupNames.TryGetValue(ins.GroupId, out var gn)) o["group_name"] = gn; }
        if (PrefabName(ins) is string pn) o["name"] = pn;   // Markers.cs: prefab_name
        if (CoopCatOf(ins) is { Length: > 0 } mc && mc != "Decor") o["map_category"] = mc;   // McpToolsMapCategory.cs
        if (_selHidden.Contains(ins)) o["hidden"] = true;
        if (_selLocked.Contains(ins)) o["locked"] = true;
        if (p != null && IsBlockInst(ins))
        {
            o["grade"] = GradeNames[Math.Clamp(BlockGrade(ins), 0, 4)].ToLowerInvariant();
            var bs = BsOf(ins); if (bs != null && bs.Skin != 0) o["skin"] = bs.Skin;
        }
        return o;
    }

    // Local bounding box of a prefab (built once, not added to the scene; cached). Trigger volumes are the unit box their scale sizes.
    Aabb? McpPrefabLocalBox(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_mcpSizeCache.TryGetValue(path, out var bb)) return bb;
        if (bundles == null) return null;
        if (IsTriggerVolume(path)) bb = new Aabb(new Vector3(-0.5f, -0.5f, -0.5f), Vector3.One);
        else
        {
            var go = bundles.ResolveGameObject(path);
            var node = go == null ? null : PlacePrefab(go, path, Vector3.Zero, 0f);
            if (node != null)
            {
                node.Transform = Transform3D.Identity;
                bb = LocalBounds(node);
                node.Free();
            }
        }
        return _mcpSizeCache[path] = bb;
    }
    bool McpSizeCached(string path) => path != null && _mcpSizeCache.ContainsKey(path);

    JsonObject McpPrefabSize(string path)
    {
        if (McpPrefabLocalBox(path) is not Aabb bb) return null;
        return new JsonObject { ["x"] = R2(bb.Size.X), ["y"] = R2(bb.Size.Y), ["z"] = R2(bb.Size.Z) };
    }

    // World bounds of a placed prefab: its cached local box through the instance transform (all 8 corners), in Unity space.
    JsonObject McpWorldBounds(Inst ins)
    {
        if (McpPrefabLocalBox(InstPath(ins)) is not Aabb lb) return null;
        var xf = ins.Node.GlobalTransform;
        Vector3 p = lb.Position, s = lb.Size, lo = xf * p, hi = lo;
        for (int i = 1; i < 8; i++)
        {
            var w = xf * new Vector3((i & 1) == 0 ? p.X : p.X + s.X, (i & 2) == 0 ? p.Y : p.Y + s.Y, (i & 4) == 0 ? p.Z : p.Z + s.Z);
            lo = lo.Min(w); hi = hi.Max(w);
        }
        JsonObject V(float x, float y, float z) => new() { ["x"] = R2(x), ["y"] = R2(y), ["z"] = R2(z) };
        return new JsonObject { ["min"] = V(lo.X, lo.Y, -hi.Z), ["max"] = V(hi.X, hi.Y, -lo.Z), ["size"] = V(hi.X - lo.X, hi.Y - lo.Y, hi.Z - lo.Z) };
    }

    // entity flag: a server entity a plugin can spawn (GameManager.CreateEntity). IsEntityPath (MapExt.cs) reads the first root
    // of the path, which for sleeping bags, landmines and high external walls is a bare model of the same name, so the other
    // roots named by the full path are checked for an entity class too. Unlike CbeSpawnable (CopyPasteEditor.cs) roots that only
    // share the file name, and Construction / Deployable components, don't count: both match static building parts and props
    // (parts/static/wall.doorway, fusebox). Monument markers are not entities.
    readonly Dictionary<string, bool> _mcpEntCache = new(StringComparer.OrdinalIgnoreCase);
    bool McpIsEntity(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return false;
        if (_mcpEntCache.TryGetValue(path, out var r)) return r;
        r = !IsMonumentMarker(path) && IsEntityPath(path);
        if (!r && !IsMonumentMarker(path))
            try
            {
                string noExt = path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ? path[..^7] : path;
                foreach (var go in DataGos(path))
                    if ((string.Equals(go.m_Name, path, StringComparison.OrdinalIgnoreCase) || string.Equals(go.m_Name, noExt, StringComparison.OrdinalIgnoreCase))
                        && RootScriptClasses(go, out _).Any(EntityClassNames.Contains)) { r = true; break; }
            }
            catch { }
        return _mcpEntCache[path] = r;
    }

    static string McpTypeNames(int bits) => string.Join(", ", Enumerable.Range(0, LibTypes.Length).Where(i => (bits & (1 << i)) != 0).Select(i => LibTypes[i].name));
    static int McpTypeIndex(string name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        for (int i = 0; i < LibTypes.Length; i++) if (LibTypes[i].name.Equals(name, StringComparison.OrdinalIgnoreCase) || LibTypes[i].name.Split(' ')[0].Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        throw new McpArgException("Unknown category. Use one of: " + string.Join(", ", LibTypes.Select(t => t.name)));
    }

    List<(string path, string name)> McpMonuments()
    {
        if (_mcpMonCache != null && _mcpMonCache.Count > 0) return _mcpMonCache;
        var l = new List<(string, string)>();
        foreach (var p in _allPaths)
            if (p.Contains("/monument/", StringComparison.OrdinalIgnoreCase)) { var n = MonumentMapName(p); if (n != null) l.Add((p, n)); }
        return _mcpMonCache = l.OrderBy(x => x.Item2).ToList();
    }

    // Unity euler degrees → Godot basis (with scale)
    static Basis McpBasis(Vector3 eulerU, Vector3 scale) => new Basis(UnityEulerToGodot(eulerU.X, eulerU.Y, eulerU.Z)).ScaledLocal(scale);
    static Vector3 McpScaleOf(McpArgs a, string k, Vector3 def)
    {
        if (!a.Has(k)) return def;
        var n = a.O[k];
        if (n is JsonObject so) { var s = new McpArgs(so); return new Vector3(s.F("x", 1), s.F("y", 1), s.F("z", 1)); }
        float v = a.F(k); if (v <= 0) throw new McpArgException("scale must be > 0");
        return new Vector3(v, v, v);
    }
    static Vector3? McpRotOf(McpArgs a)
    {
        if (a.Obj("rotation") is JsonObject ro) { var r = new McpArgs(ro); return new Vector3(r.F("x", 0), r.F("y", 0), r.F("z", 0)); }
        if (a.Has("yaw")) return new Vector3(0, a.F("yaw"), 0);
        return null;
    }

    static readonly JsonObject McpScaleSchema = new() { ["description"] = "Uniform scale (number) or {x, y, z}. Default: the prefab's own scale (usually 1). Trigger volumes: their size in metres.", ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "number" }, McpS.Obj(("x", McpS.Num(null)), ("y", McpS.Num(null)), ("z", McpS.Num(null)))) };
    static JsonObject McpRotSchema => McpS.Obj(("x", McpS.Num("pitch (deg)")), ("y", McpS.Num("yaw (deg)")), ("z", McpS.Num("roll (deg)"))).Desc("Full rotation as Rust/Unity euler angles in degrees (y = yaw clockwise from north).");

    void McpToolsPrefabs()
    {
        McpRegSync("prefab_search", "prefabs", "Search prefabs",
            "Search the Rust prefab library (every prefab the game has). query = words in any order matched against the path (e.g. \"barrel oil\", \"rock formation large\", \"harbor\"); " +
            "category = Monument, IO, Entity, Sign, Item, Spawner, Loot, Rock / Cliff, Vegetation, Building, Deployable, Vehicle, NPC / Animal, Effect / Sound, Volume, Prop / Structure. " +
            "Returns path (use it in prefab_place), prefab id, categories, monument name, entity (true = a server entity a plugin can spawn, false = static map decor), and the size in metres when with_size is true (up to 200 results; prefabs not measured " +
            "before are built once each, 20 per call: size_uncached counts the ones still to measure, so call again for those). " +
            "Example: {\"query\": \"tree pine\", \"category\": \"Vegetation\", \"limit\": 20}.",
            McpS.Obj(("query", McpS.Str("Words to match (any order). Empty = everything in the category.")), ("category", McpS.Str("Library category name.")), ("limit", McpS.Int("Max results (1-200, default 40).", 1, 200, 40)),
                ("offset", McpS.Int("Skip this many results (paging).", 0, null, 0)), ("entity", McpS.Bool("true: only entities (what a plugin can spawn); false: only static map prefabs.")), ("with_size", McpS.Bool("Include bounding-box size (m) of each result (measures up to 20 new prefabs per call).", false))), "", a =>
            {
                if (_allPaths.Count == 0) return McpResult.Err("The prefab library is not loaded yet (the editor is still starting).");
                var tok = SearchTokens(a.Str("query", ""));
                int cat = McpTypeIndex(a.Opt("category"));
                int limit = Math.Clamp(a.Int("limit", 40), 1, 200), off = Math.Max(0, a.Int("offset", 0));
                bool size = a.Bool("with_size", false); int built = 0, uncached = 0;
                var hits = _allPaths.Where(p => (tok.Length == 0 || SearchMatch(p, tok)) && (cat < 0 || (LibTypeBits(p) & (1 << cat)) != 0)).ToList();
                if (a.Has("entity")) { bool ent = a.Bool("entity", true); hits = hits.Where(p => McpIsEntity(p) == ent).ToList(); }
                var arr = new JsonArray();
                foreach (var p in hits.Skip(off).Take(limit))
                {
                    var o = new JsonObject { ["path"] = p, ["id"] = pool.TryGetId(p) ?? 0u, ["categories"] = McpTypeNames(LibTypeBits(p)), ["entity"] = McpIsEntity(p) };
                    var mn = p.Contains("/monument/", StringComparison.OrdinalIgnoreCase) ? MonumentMapName(p) : null; if (mn != null) o["monument"] = mn;
                    if (size)
                    {
                        if (!McpSizeCached(p) && built >= McpSizeBuildBudget) uncached++;
                        else { if (!McpSizeCached(p)) built++; var s = McpPrefabSize(p); if (s != null) o["size_m"] = s; }
                    }
                    arr.Add(o);
                }
                var res = new JsonObject { ["total"] = hits.Count, ["offset"] = off, ["results"] = arr };
                if (size) res["size_uncached"] = uncached;
                return McpResult.Of(res);
            });

        McpRegSync("prefab_place", "prefabs", "Place prefabs",
            "Place one or many prefabs (up to 2000 per call, one undo step). Each item: path (from prefab_search), x, z (m), and optionally y (default: on the ground + height_offset), " +
            "yaw (degrees clockwise from north) or rotation {x,y,z}, scale, align_to_terrain (tilt with the slope). on_surface true puts it on the first prefab top or terrain " +
            "under x, z instead (as surface_height, measured before this call places anything; from_y starts the ray lower, height_offset is added; align_to_terrain then " +
            "tilts with that surface). Monuments also get their terrain stamp (height, textures, topology) " +
            "unless stamp_terrain is false — prefer monument_place for monuments. Building blocks (assets/prefabs/building core/…) also take grade, skin and colour (as block_set). " +
            "map_category is the category text saved with the prefab in the map file (default Decor); on a monument_marker it is the place name players see on the map. " +
            "Returns the new ids. NPC spawners and vehicles: use npc_spawner_add / vehicle_add. " +
            "Example: {\"items\": [{\"path\": \"assets/bundled/prefabs/radtown/oil_barrel.prefab\", \"x\": 10, \"z\": -20, \"yaw\": 45}]}.",
            McpS.Obj(new[] { "items" }, ("items", McpS.Arr(McpS.Obj(new[] { "path", "x", "z" }, ("path", McpS.Str("Prefab path.")), ("x", McpS.Num("x (m, east +)")), ("z", McpS.Num("z (m, north +)")),
                    ("y", McpS.Num("Height (m). Default: ground height.")), ("height_offset", McpS.Num("Added to the ground (or surface) height when y is not given (m).")),
                    ("on_surface", McpS.Bool("Stand on the first prefab top or terrain under x, z (surface_height); overrides y.", false)), ("from_y", McpS.Num("on_surface: height (m) the downward ray starts at. Default: above everything.")), ("yaw", McpS.Num("Yaw in degrees clockwise from north.")),
                    ("rotation", McpRotSchema), ("scale", (JsonObject)McpScaleSchema.DeepClone()), ("align_to_terrain", McpS.Bool("Tilt to the ground slope.", false)),
                    ("map_category", McpMapCategorySchema()), ("grade", McpGradeSchema), ("skin", McpSkinSchema), ("colour", McpColourSchema)), "Prefabs to place.", 1, 2000)),
                ("stamp_terrain", McpS.Bool("Apply monument terrain stamps (default true).", true))), "edit map", a =>
            {
                var items = a.Arr("items");
                if (items.Count > 2000) throw new McpArgException("at most 2000 items per call");
                var placed = new List<Inst>(); var mons = new List<Inst>(); var errs = new JsonArray(); var ids = new JsonArray(); var blockOps = new List<IUndoable>();
                bool vol = false; int k = -1;
                var surf = new Dictionary<int, (float y, Vector3 n)>();   // on_surface heights first: the solids grid rebuilds whenever a prefab is added
                for (int i = 0; i < items.Count; i++)
                {
                    var it = a.Sub(items[i]);
                    if (!it.Bool("on_surface", false)) continue;
                    float x = it.F("x"), z = it.F("z");
                    if (Math.Abs(x) > McpHalf + 0.01f || Math.Abs(z) > McpHalf + 0.01f) continue;
                    if (McpSurfaceAt(x, z, it.F("from_y", McpSurfaceTop), null, out float sy, out var sn, out _)) surf[i] = (sy, sn);
                }
                foreach (var n in items)
                {
                    k++;
                    var it = a.Sub(n);
                    string path = it.Str("path").Trim().ToLowerInvariant();
                    float x = it.F("x"), z = it.F("z");
                    string mapCat;
                    try { mapCat = McpMapCategoryOf(it); } catch (McpArgException e) { errs.Add((JsonNode)$"item {k}: {e.Message}"); continue; }
                    try { McpInMap(x, z, $"item {k}"); } catch (McpArgException e) { errs.Add((JsonNode)$"item {k}: {e.Message}"); continue; }
                    if (path == NpcSpawnerPath || IsVehiclePath(path)) { errs.Add((JsonNode)$"item {k}: {path} is an entity record: use npc_spawner_add / vehicle_add"); continue; }
                    var go = bundles?.ResolveGameObject(path);
                    if (go == null) { errs.Add((JsonNode)$"item {k}: unknown prefab {path} (use prefab_search)"); continue; }
                    bool onSurf = it.Bool("on_surface", false);
                    if (onSurf && !surf.ContainsKey(k)) { errs.Add((JsonNode)$"item {k}: no surface below y {it.F("from_y", McpSurfaceTop):F1}"); continue; }
                    float y = onSurf ? surf[k].y + it.F("height_offset", 0) : it.Has("y") ? it.F("y") : McpGroundY(x, z) + it.F("height_offset", 0);
                    var gpos = McpG(x, y, z);
                    var rot = McpRotOf(it) ?? Vector3.Zero;
                    var basis = new Basis(UnityEulerToGodot(rot.X, rot.Y, rot.Z));
                    if (it.Bool("align_to_terrain", false)) basis = new Basis(new Quaternion(Vector3.Up, onSurf ? surf[k].n : TerrainNormal(gpos, 4f))) * basis;
                    if (IsMonumentMarker(path))
                    {
                        int before = instances.Count;
                        PlaceMonumentMarker(new Transform3D(basis, gpos), path);
                        if (instances.Count > before) { if (mapCat != null) CoopSetCat(instances[^1], mapCat); ids.Add((JsonNode)NetIdOf(instances[^1])); } else errs.Add((JsonNode)$"item {k}: monument marker not placed");
                        continue;
                    }
                    Node3D node;
                    if (IsTriggerVolume(path))
                    {
                        var size = McpScaleOf(it, "scale", _volDefaultSize);
                        node = BuildVolumeGizmo(size);
                        node.Transform = new Transform3D(basis.ScaledLocal(size), gpos);
                        vol = true;
                    }
                    else
                    {
                        node = PlacePrefabShown(go, path, gpos, 0f);
                        if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); errs.Add((JsonNode)$"item {k}: {path} could not be built"); continue; }
                        node.Transform = new Transform3D(basis.ScaledLocal(McpScaleOf(it, "scale", PrefabRootScale(go))), gpos);
                    }
                    world.AddChild(node);
                    var ins = new Inst { Node = node, Id = pool.TryGetId(path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
                    instances.Add(ins); _newPlacements.Add(path); placed.Add(ins);
                    if (mapCat != null && !IsBlockInst(ins)) CoopSetCat(ins, mapCat);
                    ids.Add((JsonNode)NetIdOf(ins));
                    if (it.Has("grade") || it.Has("skin") || it.Has("colour"))
                        try { McpBlockEdit(ins, it, blockOps, errs, $"item {k}"); } catch (McpArgException e) { errs.Add((JsonNode)$"item {k}: {e.Message}"); }
                    if (path.Contains("/monument/")) mons.Add(ins);
                    if (IceLakePath(path)) vol = true;   // WaterBuild.cs
                }
                if (placed.Count > 0) Push(new CompositeOp("AI: place prefabs", new List<IUndoable> { new ScatterOp(this, placed, world) }.Concat(blockOps).ToList()));
                if (vol) { RebuildWaterCullVolumes(); BuildWaterMesh(); }
                string stamp = null;
                if (mons.Count > 0 && a.Bool("stamp_terrain", true)) stamp = ApplyPrefabTerrainSync(mons, PftAll, false).summary;
                var o = new JsonObject { ["placed"] = ids.Count, ["ids"] = ids };
                if (stamp != null) o["terrain"] = stamp;
                if (errs.Count > 0) o["errors"] = errs;
                var r = McpResult.Of(o); if (ids.Count == 0) r.IsError = true;
                return r;
            });

        McpRegSync("prefab_query", "prefabs", "Find placed prefabs",
            "List prefabs placed on the map, filtered by area (circle / rect / map), path words and/or category. Returns id, path, position, rotation, scale, grid cell, " +
            "entity (true = a server entity a plugin can spawn, false = static map decor), and name when prefab_name gave it one. name filters by words in that name. " +
            "with_bounds adds each prefab's world bounding box (bounds: min, max, size in m, from its model through its position, rotation and scale; prefabs not measured " +
            "before are built once each, 20 per call: bounds_uncached counts the ones left without bounds, so call again). " +
            "map_category is the category text saved in the map file, given when it is not Decor (a monument_marker's place name). " +
            "More than limit matches: call again with offset = next_offset (the order stays the same while nothing is added or deleted). " +
            "Example: {\"shape\": \"circle\", \"x\": 0, \"z\": 0, \"radius\": 200, \"query\": \"barrel\"}.",
            McpS.Obj(("query", McpS.Str("Words that must appear in the path.")), ("category", McpS.Str("Library category (as in prefab_search).")),
                ("shape", McpS.Str("map (default), circle or rect.", "map", "map", "circle", "rect")), ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius")),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z")),
                ("limit", McpS.Int("Max results (1-1000, default 100).", 1, 1000, 100)), ("offset", McpS.Int("Skip this many matches (paging, default 0).", 0, null, 0)),
                ("map_category", McpS.Str("Only prefabs whose map file category is this text (any case).")), ("with_bounds", McpS.Bool("Add world bounds (min, max, size) per prefab.", false)),
                ("name", McpS.Str("Only prefabs whose prefab_name name has these words."))), "map", a =>
            {
                var ar = McpAreaOf(a, true); ar.Fall = 0;
                var tok = SearchTokens(a.Str("query", "")); int cat = McpTypeIndex(a.Opt("category"));
                var ntok = SearchTokens(a.Str("name", ""));
                int limit = Math.Clamp(a.Int("limit", 100), 1, 1000), offset = Math.Max(0, a.Int("offset", 0));
                string mapCat = a.Opt("map_category");
                var hits = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree()).Where(i =>
                {
                    var p = i.Node.GlobalPosition; if (ar.W(p.X, -p.Z) <= 0) return false;
                    string path = InstPath(i) ?? "";
                    return (tok.Length == 0 || SearchMatch(path, tok)) && (cat < 0 || (LibTypeBits(path) & (1 << cat)) != 0) && (ntok.Length == 0 || (PrefabName(i) is string nm && SearchMatch(nm, ntok)))
                        && (mapCat == null || string.Equals(CoopCatOf(i), mapCat, StringComparison.OrdinalIgnoreCase));
                }).ToList();
                bool wb = a.Bool("with_bounds", false); int built = 0, uncached = 0;
                var arr = new JsonArray();
                foreach (var i in hits.Skip(offset).Take(limit))
                {
                    var o = McpInstJson(i);
                    if (wb)
                    {
                        string p = InstPath(i);
                        if (!McpSizeCached(p) && built >= McpSizeBuildBudget) uncached++;
                        else { if (!McpSizeCached(p)) built++; var bj = McpWorldBounds(i); if (bj != null) o["bounds"] = bj; }
                    }
                    arr.Add(o);
                }
                var res = new JsonObject { ["total"] = hits.Count, ["results"] = arr };
                if (offset + arr.Count < hits.Count && arr.Count > 0) res["next_offset"] = offset + arr.Count;
                if (wb) res["bounds_uncached"] = uncached;
                return McpResult.Of(res);
            });

        McpRegSync("prefab_transform", "prefabs", "Move / rotate / scale prefabs",
            "Move, rotate or scale placed prefabs by id (one undo step). Per item: id plus any of x, y, z (absolute m), dx, dy, dz (relative m), yaw (absolute, deg), " +
            "rotate_by (deg, added to the yaw), rotation {x,y,z}, scale, snap_to_ground (y = ground height + height_offset). " +
            "An id moves that prefab alone, even when it is in a group. group (number from group_list) instead of id moves the whole group as one piece: dx / dy / dz move every member, " +
            "x / y / z put the group's pivot (the mean of the member origins) there, rotate_by turns it about the pivot, scale is a uniform factor about the pivot, and snap_to_ground " +
            "lowers or raises the group by one shared amount so the member whose origin is lowest against the ground has its origin on the ground (+ height_offset), " +
            "the rule a single prefab's snap_to_ground uses; yaw and rotation are refused for a group. " +
            "Example: {\"items\": [{\"id\": \"0:12\", \"dx\": 5, \"rotate_by\": 90}, {\"group\": 3, \"rotate_by\": 90, \"snap_to_ground\": true}]}.",
            McpS.Obj(new[] { "items" }, ("items", McpS.Arr(McpS.Obj(("id", McpS.Str("Prefab id from prefab_place / prefab_query.")), ("group", McpS.Int("Group number (group_list), instead of id: the whole group as one piece.")),
                ("x", McpS.Num(null)), ("y", McpS.Num(null)), ("z", McpS.Num(null)), ("dx", McpS.Num(null)), ("dy", McpS.Num(null)), ("dz", McpS.Num(null)),
                ("yaw", McpS.Num("absolute yaw (deg)")), ("rotate_by", McpS.Num("yaw change (deg, clockwise)")), ("rotation", McpRotSchema), ("scale", (JsonObject)McpScaleSchema.DeepClone()),
                ("snap_to_ground", McpS.Bool(null, false)), ("height_offset", McpS.Num(null))), "Changes.", 1, 5000))), "edit map", a =>
            {
                var byId = McpInstById(); var edits = new List<(Inst, Transform3D)>(); var errs = new JsonArray();
                foreach (var n in a.Arr("items"))
                {
                    var it = a.Sub(n);
                    if (it.Has("group")) { McpGroupTransform(it, edits, errs); continue; }
                    if (!it.Has("id")) { errs.Add((JsonNode)"item without id or group"); continue; }
                    string id = it.Str("id");
                    if (!byId.TryGetValue(id, out var ins)) { errs.Add((JsonNode)$"{id}: no such prefab"); continue; }
                    if (McpLockedRefuse(ins, errs)) continue;
                    var g = ins.Node.GlobalTransform; var b = g.Basis;
                    var scale = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
                    var eu = GodotQuatToUnityEuler(b.GetRotationQuaternion());
                    float x = g.Origin.X, y = g.Origin.Y, z = -g.Origin.Z;
                    if (it.Has("x")) x = it.F("x"); if (it.Has("z")) z = it.F("z"); if (it.Has("y")) y = it.F("y");
                    x += it.F("dx", 0); z += it.F("dz", 0); y += it.F("dy", 0);
                    if (it.Bool("snap_to_ground", false)) y = McpGroundY(x, z) + it.F("height_offset", 0);
                    try { McpInMap(x, z, id); } catch (McpArgException e) { errs.Add((JsonNode)e.Message); continue; }
                    if (it.Obj("rotation") is JsonObject ro) { var r = new McpArgs(ro); eu = new Vector3(r.F("x", 0), r.F("y", 0), r.F("z", 0)); }
                    else if (it.Has("yaw")) eu = new Vector3(eu.X, it.F("yaw"), eu.Z);
                    if (it.Has("rotate_by")) eu = new Vector3(eu.X, eu.Y + it.F("rotate_by"), eu.Z);
                    scale = McpScaleOf(it, "scale", scale);
                    edits.Add((ins, new Transform3D(McpBasis(eu, scale), McpG(x, y, z))));
                }
                int n2 = edits.Count > 0 ? ApplyTransformsUndoable(edits, "AI: transform") : 0;
                var o = new JsonObject { ["changed"] = n2, ["prefabs"] = McpJArr(edits.Select(e => (JsonNode)McpInstJson(e.Item1, false))) };
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });

        McpToolsMapCategory();   // McpToolsMapCategory.cs: prefab_set_category
        McpToolsText();   // McpToolsText.cs: text_place
        McpToolsInside();   // McpToolsInside.cs: prefab_components

        var tDel = McpRegSync("prefab_delete", "prefabs", "Delete prefabs",
            "Delete prefabs (one undo step): by ids, or every prefab in an area / matching query words / category (at least one filter). " +
            "More than 100 prefabs, or everything, asks the user in the editor first (unless that is switched off). Example: {\"ids\": [\"0:12\", \"m40\"]} or {\"shape\": \"circle\", \"x\": 0, \"z\": 0, \"radius\": 50, \"query\": \"tree\"}.",
            McpS.Obj(("ids", McpS.Arr(McpS.Str(null), "Prefab ids.")), ("query", McpS.Str("Path words.")), ("category", McpS.Str("Library category.")),
                ("shape", McpS.Str("circle, rect or map.", null, "circle", "rect", "map")), ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius")),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z"))), "edit destructive map", a =>
            {
                var targets = McpDeleteTargets(a, out var errs, out int skipped);
                var ops = new List<IUndoable>();
                foreach (var ins in targets)
                {
                    var parent = ins.Node.GetParent() as Node3D;
                    ins.Deleted = true; deletedMapIndices.Add(ins.MapIndex);
                    if (parent != null && ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node);
                    if (parent != null) ops.Add(new DeleteOp(this, ins, parent));
                    if (_selected == ins || _selection.Contains(ins)) Select(null);
                }
                if (ops.Count > 0) Push(new CompositeOp($"AI: delete ({ops.Count})", ops));
                if (targets.Any(i => WaterPrefab(InstPath(i)))) { RebuildWaterCullVolumes(); BuildWaterMesh(); }
                var o = new JsonObject { ["deleted"] = ops.Count };
                if (skipped > 0) o["skipped_hidden_or_locked"] = skipped;
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });
        tDel.Confirm = a =>
        {
            var t = McpDeleteTargets(a, out _, out _);
            int all = instances.Count(InstAlive);
            return t.Count > 100 || (t.Count > 0 && t.Count == all) ? $"Delete {t.Count} of the {all} prefabs on the map{(t.Count == all ? " (all of them)" : "")}." : null;
        };

        McpRegSync("monument_list", "monuments", "Monuments",
            "Monuments: the ones placed on this map (id, name, position, grid cell) and, with available true, every monument prefab you can place (path + map name, " +
            "e.g. Harbor, Launch Site, Airfield, Oil Rig, Lighthouse, Gas Station, Supermarket, Outpost, Bandit Camp…). Example: {\"available\": true, \"query\": \"harbor\"}.",
            McpS.Obj(("available", McpS.Bool("List placeable monument prefabs too (default false).", false)), ("query", McpS.Str("Filter by name / path words.")), ("with_size", McpS.Bool("Include sizes of available monuments (slow, max 20).", false))), "", a =>
            {
                var o = new JsonObject();
                var tok = SearchTokens(a.Str("query", ""));
                if (_world != null)
                {
                    ScanMonuments();
                    o["placed"] = McpJArr(_monEntries.Where(MonEntryLive).Where(e => tok.Length == 0 || SearchMatch(MonEntryName(e.Ins) + " " + InstPath(e.Ins), tok)).Select(e =>
                    {
                        var p = e.Ins.Node.GlobalPosition;
                        return (JsonNode)new JsonObject { ["id"] = NetIdOf(e.Ins), ["name"] = MonEntryName(e.Ins), ["path"] = InstPath(e.Ins), ["x"] = R2(p.X), ["y"] = R2(p.Y), ["z"] = R2(-p.Z), ["grid"] = McpGrid(p.X, -p.Z) };
                    }));
                }
                if (a.Bool("available", false))
                {
                    bool sz = a.Bool("with_size", false); int n = 0;
                    o["available"] = McpJArr(McpMonuments().Where(m => tok.Length == 0 || SearchMatch(m.name + " " + m.path, tok)).Select(m =>
                    {
                        var j = new JsonObject { ["name"] = m.name, ["path"] = m.path };
                        if (sz && n++ < 20) { var s = McpPrefabSize(m.path); if (s != null) j["size_m"] = s; }
                        return (JsonNode)j;
                    }));
                }
                return McpResult.Of(o);
            });

        McpRegSync("monument_place", "monuments", "Place a monument",
            "Place a monument and fit the land to it (its terrain stamp: flattens / raises the ground, paints its textures, biome, topology, alpha holes), one undo step. " +
            "path from monument_list (or name, e.g. \"Harbor\"). Harbors, lighthouses, fishing villages, oil rigs, ferry terminal go on the coast / in the sea; most others on flat land above ~5 m. " +
            "Refuses a second copy of the same monument unless allow_duplicate is true (Rust maps should not repeat unique monuments). " +
            "Example: {\"name\": \"Launch Site\", \"x\": -600, \"z\": 400, \"yaw\": 90}.",
            McpS.Obj(new[] { "x", "z" }, ("path", McpS.Str("Monument prefab path.")), ("name", McpS.Str("Monument map name (if no path).")), ("x", McpS.Num("x (m)")), ("z", McpS.Num("z (m)")),
                ("yaw", McpS.Num("Yaw (deg clockwise from north, default 0).", null, null, 0)), ("y", McpS.Num("Height; default: the ground at x, z (oil rigs, fishing villages, lighthouses, harbors: sea level).")),
                ("terrain", McpS.Bool("Apply the terrain stamp (default true).", true)), ("allow_duplicate", McpS.Bool("Allow a second copy (default false).", false))), "edit map", a =>
            {
                string path = a.Opt("path")?.Trim().ToLowerInvariant();
                if (path == null)
                {
                    string nm = a.Opt("name") ?? throw new McpArgException("give path or name");
                    var m = McpMonuments().Where(x => x.name.Equals(nm, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (m.Count == 0) m = McpMonuments().Where(x => SearchMatch(x.name + " " + x.path, SearchTokens(nm))).ToList();
                    if (m.Count == 0) throw new McpArgException($"No monument called '{nm}' (monument_list with available true lists them).");
                    if (m.Count > 1 && !m[0].name.Equals(nm, StringComparison.OrdinalIgnoreCase)) throw new McpArgException("Several monuments match: " + string.Join("; ", m.Take(12).Select(x => $"{x.name} = {x.path}")) + ". Pass the path.");
                    path = m[0].path;
                }
                float x = a.F("x"), z = a.F("z"); McpInMap(x, z);
                var go = bundles?.ResolveGameObject(path) ?? throw new McpArgException("unknown prefab " + path);
                if (!a.Bool("allow_duplicate", false))
                {
                    var dup = instances.FirstOrDefault(i => InstAlive(i) && string.Equals(InstPath(i), path, StringComparison.OrdinalIgnoreCase));
                    if (dup != null) { var dp = dup.Node.GlobalPosition; throw new McpArgException($"This monument is already on the map (id {NetIdOf(dup)} at {dp.X:F0}, {-dp.Z:F0}). Pass allow_duplicate: true to place another."); }
                }
                float y = a.Has("y") ? a.F("y") : path.Contains("/monument/offshore/") || path.Contains("/monument/fishing_village/") || path.Contains("/monument/lighthouse/") ? 0f : path.Contains("/monument/harbor/") ? 1f : McpGroundY(x, z);   // the generator stands these at sea level
                var gpos = McpG(x, y, z);
                var node = PlacePrefab(go, path, gpos, 0f);
                if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); throw new McpArgException(path + " has no model to place"); }
                node.Transform = new Transform3D(new Basis(UnityEulerToGodot(0, a.F("yaw", 0), 0)).ScaledLocal(PrefabRootScale(go)), gpos);
                world.AddChild(node);
                var ins = new Inst { Node = node, Id = pool.TryGetId(path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
                instances.Add(ins); _newPlacements.Add(path);
                Push(new PlaceOp(this, ins, world));
                string terr = a.Bool("terrain", true) ? ApplyPrefabTerrainSync(ins, PftAll).summary : "not applied";
                var o = McpInstJson(ins); o["name"] = MonumentMapName(path) ?? PrettyPrefabName(path); o["terrain"] = terr;
                return McpResult.Of(o);
            });

        McpRegSync("custom_prefab_list", "prefabs", "Custom prefabs",
            "List the custom prefab files (.prefab) in the editor's custom prefabs folder (groups of prefabs, optionally with terrain, saved by users). Use the file name in custom_prefab_place.",
            McpS.Obj(), "", a =>
            {
                var dir = CustomPrefabDir;
                var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.prefab", SearchOption.AllDirectories) : Array.Empty<string>();
                return McpResult.Of(new JsonObject { ["folder"] = dir, ["files"] = McpJArr(files.Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))) });
            });

        McpRegSync("custom_prefab_place", "prefabs", "Place a custom prefab",
            "Place a custom prefab (a saved group, with its terrain if it has one) at x, z, one undo step. file = name from custom_prefab_list or a full path. " +
            "apply chooses what it brings: prefabs, height, splat, biome, alpha, topology, paths (all default true). Example: {\"file\": \"my_base.prefab\", \"x\": 120, \"z\": 80, \"yaw\": 180}.",
            McpS.Obj(new[] { "file", "x", "z" }, ("file", McpS.Str("Custom prefab file.")), ("x", McpS.Num("x (m)")), ("z", McpS.Num("z (m)")), ("yaw", McpS.Num("Yaw (deg clockwise, default 0).", null, null, 0)),
                ("apply", McpS.Obj(("prefabs", McpS.Bool(null, true)), ("height", McpS.Bool(null, true)), ("splat", McpS.Bool(null, true)), ("biome", McpS.Bool(null, true)), ("alpha", McpS.Bool(null, true)), ("topology", McpS.Bool(null, true)), ("paths", McpS.Bool(null, true))).Desc("What to apply.")),
                ("height_mode", McpS.Str("replace, raise or lower (default replace).", "replace", "replace", "raise", "lower"))), "edit map", a =>
            {
                string f = a.Str("file");
                string full = Path.IsPathRooted(f) ? f : Path.Combine(CustomPrefabDir, f);
                if (!File.Exists(full) && File.Exists(full + ".prefab")) full += ".prefab";
                if (!File.Exists(full)) throw new McpArgException("custom prefab not found: " + full);
                float x = a.F("x"), z = a.F("z"); McpInMap(x, z);
                var keep = (_customPrefabCreatePrefabs, _customPrefabCreateHeight, _customPrefabCreateSplat, _customPrefabCreateBiome, _customPrefabCreateAlpha, _customPrefabCreateTopo, _customPrefabCreatePaths, _customPrefabCreateHeightMode, _customYaw);
                try
                {
                    var ap = new McpArgs(a.Obj("apply") ?? new JsonObject());
                    _customPrefabCreatePrefabs = ap.Bool("prefabs", true); _customPrefabCreateHeight = ap.Bool("height", true); _customPrefabCreateSplat = ap.Bool("splat", true); _customPrefabCreateBiome = ap.Bool("biome", true);
                    _customPrefabCreateAlpha = ap.Bool("alpha", true); _customPrefabCreateTopo = ap.Bool("topology", true); _customPrefabCreatePaths = ap.Bool("paths", true);
                    _customPrefabCreateHeightMode = a.Str("height_mode", "replace") switch { "raise" => 1, "lower" => 2, _ => 0 };
                    if (!LoadCustomGroup(full)) return McpResult.Err("Could not load " + full + " (see get_log).");
                    _customYaw = -Mathf.DegToRad(a.F("yaw", 0));
                    int before = _undoTop;
                    int n = PlaceCustomGroup(x, -z);
                    if (_undoTop == before) return McpResult.Err("Nothing was placed (see get_log).");
                    return McpResult.Of(new JsonObject { ["placed_members"] = n, ["file"] = full, ["x"] = x, ["z"] = z });
                }
                finally { (_customPrefabCreatePrefabs, _customPrefabCreateHeight, _customPrefabCreateSplat, _customPrefabCreateBiome, _customPrefabCreateAlpha, _customPrefabCreateTopo, _customPrefabCreatePaths, _customPrefabCreateHeightMode, _customYaw) = keep; }
            });
    }

    // prefab_transform with group: the whole group as one piece about its pivot (mean of the member origins, as the gizmo and
    // EditGroupTransformsPivot). The new transforms go to edits (one undo step with the rest of the call).
    void McpGroupTransform(McpArgs it, List<(Inst, Transform3D)> edits, JsonArray errs)
    {
        int gid = it.Int("group"); string who = $"group {gid}";
        var mem = instances.Where(i => i.GroupId == gid && InstAlive(i) && i.Node.IsInsideTree()).ToList();
        if (gid == 0 || mem.Count == 0) { errs.Add((JsonNode)$"{who}: no such group (group_list lists them)"); return; }
        int locked = mem.Count(i => _selLocked.Contains(i));
        if (locked > 0) { errs.Add((JsonNode)$"{who}: {locked} locked member(s) (unlock them with prefab_hide_lock)"); return; }
        if (it.Has("yaw") || it.Has("rotation")) { errs.Add((JsonNode)$"{who}: yaw / rotation are per prefab; turn a group with rotate_by"); return; }
        float f = 1f;
        if (it.Has("scale"))
        {
            Vector3 sv;
            try { sv = McpScaleOf(it, "scale", Vector3.One); } catch (McpArgException e) { errs.Add((JsonNode)$"{who}: {e.Message}"); return; }
            if (sv.X <= 0 || Mathf.Abs(sv.X - sv.Y) > 1e-4f || Mathf.Abs(sv.X - sv.Z) > 1e-4f) { errs.Add((JsonNode)$"{who}: a group takes a uniform scale factor (one number > 0)"); return; }
            f = sv.X;
        }
        var piv = EditGroupTransformsPivot(mem);
        float x = it.Has("x") ? it.F("x") : piv.X, y = it.Has("y") ? it.F("y") : piv.Y, z = it.Has("z") ? it.F("z") : -piv.Z;
        x += it.F("dx", 0); y += it.F("dy", 0); z += it.F("dz", 0);
        try { McpInMap(x, z, who); } catch (McpArgException e) { errs.Add((JsonNode)e.Message); return; }
        var to = McpG(x, y, z);
        var rot = new Basis(UnityEulerToGodot(0f, it.F("rotate_by", 0), 0f));
        var res = new List<(Inst ins, Transform3D xf)>();
        foreach (var ins in mem)
        {
            var g = ins.Node.GlobalTransform; var b = rot * g.Basis;
            res.Add((ins, new Transform3D(new Basis(b.X * f, b.Y * f, b.Z * f), to + rot * ((g.Origin - piv) * f))));
        }
        if (it.Bool("snap_to_ground", false))
        {
            float best = float.NegativeInfinity;
            foreach (var (_, xf) in res) best = Mathf.Max(best, HeightBilinear(xf.Origin.X, xf.Origin.Z) - xf.Origin.Y);
            var up = new Vector3(0, best + it.F("height_offset", 0), 0);
            for (int k = 0; k < res.Count; k++) res[k] = (res[k].ins, new Transform3D(res[k].xf.Basis, res[k].xf.Origin + up));
        }
        foreach (var r in res) edits.Add((r.ins, r.xf));
    }

    // ids: locked ones are refused. Area / query / category: hidden and locked prefabs are skipped (counted), as box select skips them.
    List<Inst> McpDeleteTargets(McpArgs a, out JsonArray errs, out int skipped)
    {
        errs = new JsonArray(); skipped = 0;
        var res = new List<Inst>();
        if (a.Has("ids"))
        {
            var byId = McpInstById();
            foreach (var n in a.Arr("ids")) { string id = (string)n; if (!byId.TryGetValue(id, out var ins)) errs.Add((JsonNode)$"{id}: no such prefab"); else if (!McpLockedRefuse(ins, errs)) res.Add(ins); }
            return res;
        }
        bool area = a.Has("shape") || a.Has("radius") || a.Has("x0");
        if (!area && !a.Has("query") && !a.Has("category")) throw new McpArgException("Give ids, or an area / query / category to delete by.");
        var ar = area ? McpAreaOf(a) : null; if (ar != null) ar.Fall = 0;
        var tok = SearchTokens(a.Str("query", "")); int cat = McpTypeIndex(a.Opt("category"));
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            var p = ins.Node.GlobalPosition;
            if (ar != null && ar.W(p.X, -p.Z) <= 0) continue;
            string path = InstPath(ins) ?? "";
            if (tok.Length > 0 && !SearchMatch(path, tok)) continue;
            if (cat >= 0 && (LibTypeBits(path) & (1 << cat)) == 0) continue;
            if (SelBlocked(ins)) { skipped++; continue; }
            res.Add(ins);
        }
        return res;
    }
}
