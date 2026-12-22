using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// AI assistant tools (Mcp.cs): roads, rivers, rails, power lines. New paths use the Path Tools defaults (PedDefaultPath /
// PedNextName / MakePathViz / NewPathOp); terrain fitting uses Apply to Terrain (ApplyPathToTerrain) and Apply River
// (ApplyRiver, the generator's own river steps); rail ends snap with RailSnapSelected.
public partial class Main
{
    static readonly string[] McpPathTypes = { "Road", "Trail", "River", "Rail", "Powerline" };

    PathViz McpFindPath(string name)
    {
        var pv = _pathVizes.FirstOrDefault(p => p.BlobKind == 0 && p.Data?.name != null && p.Data.name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return pv ?? throw new McpArgException($"No path called '{name}' (path_list shows the names).");
    }

    JsonObject McpPathJson(PathViz pv, bool nodes)
    {
        var pd = pv.Data; var n = pd.nodes ?? Array.Empty<VD>();
        double len = 0; for (int i = 1; i < n.Length; i++) len += Math.Sqrt((n[i].x - n[i - 1].x) * (n[i].x - n[i - 1].x) + (n[i].z - n[i - 1].z) * (n[i].z - n[i - 1].z));
        var o = new JsonObject { ["name"] = pd.name ?? (pv.BlobKind == 1 ? "Ocean path" : "APC path"), ["type"] = PathTypeOf(pv), ["nodes"] = n.Length, ["length_m"] = Math.Round(len), ["width"] = pd.width };
        if (n.Length > 0) { o["start"] = new JsonObject { ["x"] = R2(n[0].x), ["z"] = R2(n[0].z) }; o["end"] = new JsonObject { ["x"] = R2(n[^1].x), ["z"] = R2(n[^1].z) }; }
        if (nodes) o["node_list"] = McpJArr(n.Select(v => (JsonNode)new JsonObject { ["x"] = R2(v.x), ["y"] = R2(v.y), ["z"] = R2(v.z) }));
        return o;
    }

    VD[] McpNodes(McpArgs a, out bool hasY)
    {
        var arr = a.Arr("nodes");
        if (arr.Count < 2) throw new McpArgException("a path needs at least 2 nodes");
        if (arr.Count > 5000) throw new McpArgException("at most 5000 nodes");
        var r = new VD[arr.Count]; hasY = false;
        for (int i = 0; i < arr.Count; i++)
        {
            var n = a.Sub(arr[i]); float x = n.F("x"), z = n.F("z");
            McpInMap(x, z, $"node {i}");
            float y = n.Has("y") ? n.F("y") : McpGroundY(x, z);
            hasY |= n.Has("y");
            r[i] = new VD(x, y, z);
        }
        return r;
    }

    void McpPathProps(PD pd, McpArgs a)
    {
        if (a.Has("width")) pd.width = a.F("width");
        if (a.Has("inner_padding")) pd.innerPadding = a.F("inner_padding");
        if (a.Has("outer_padding")) pd.outerPadding = a.F("outer_padding");
        if (a.Has("inner_fade")) pd.innerFade = a.F("inner_fade");
        if (a.Has("outer_fade")) pd.outerFade = a.F("outer_fade");
        if (a.Has("terrain_offset")) pd.terrainOffset = a.F("terrain_offset");
    }

    string McpApplyPath(PathViz pv, bool hasY, McpArgs a)
    {
        string type = PathTypeOf(pv);
        if (type == "Powerline") return "power lines have no terrain footprint";
        if (type == "River")
        {
            var ro = new McpArgs(a.Obj("river") ?? new JsonObject());
            return ApplyRiver(pv, ro.Bool("widen", true), ro.Bool("downhill", true), ro.Bool("smooth_xz", true), ro.Bool("smooth_y", true), ro.Bool("resample", true), ro.Bool("carve", true), ro.Bool("paint", true), ro.Bool("topology", true), ro.Bool("riverside", true));
        }
        return ApplyPathToTerrain(pv, a.Bool("height", true), a.Bool("splat", true), a.Bool("topology", true), hasY);
    }

    static JsonObject McpPathPropSchema(params (string, JsonObject)[] extra)
    {
        var l = new List<(string, JsonObject)>
        {
            ("width", McpS.Num("Width in metres (defaults: road 10, trail 4, river 10, rail 4).", 0, 200)),
            ("inner_padding", McpS.Num("Flat shoulder each side (m).")), ("outer_padding", McpS.Num("Outer shoulder (m).")),
            ("inner_fade", McpS.Num("Inner blend into the terrain (m).")), ("outer_fade", McpS.Num("Outer blend (m).")), ("terrain_offset", McpS.Num("Height of the path surface relative to its nodes (m; rivers -1.5 cut into the ground).")),
        };
        l.AddRange(extra);
        return McpS.Obj(null, l.ToArray());
    }

    void McpToolsPaths()
    {
        McpRegSync("path_list", "paths", "List paths",
            "Roads, trails, rivers, rails and power lines on the map (name, type, node count, length, width, ends); with nodes true also every node. Ocean (cargo ship) and APC routes are listed too.",
            McpS.Obj(("nodes", McpS.Bool("Include node lists (default false).", false)), ("name", McpS.Str("Only this path."))), "map", a =>
            {
                string nm = a.Opt("name");
                var list = _pathVizes.Where(p => p.Data?.nodes != null && (nm == null || string.Equals(p.Data.name, nm, StringComparison.OrdinalIgnoreCase)));
                return McpResult.Of(new JsonObject { ["paths"] = McpJArr(list.Select(p => (JsonNode)McpPathJson(p, a.Bool("nodes", false)))) });
            });

        var schema = McpPathPropSchema(
            ("type", McpS.Str("Path type.", null, McpPathTypes)),
            ("nodes", McpS.Arr(McpS.Obj(new[] { "x", "z" }, ("x", McpS.Num("x (m)")), ("z", McpS.Num("z (m)")), ("y", McpS.Num("Height (m); default: the ground."))), "Points along the path in order (2-5000). Space them 20-60 m apart; the path is a smooth spline through them.", 2, 5000)),
            ("name", McpS.Str("Name (default: next free \"Road N\" / \"River N\" …; the name prefix decides the type in the game).")),
            ("apply", McpS.Bool("Fit the terrain to it now (default true): roads / trails / rails flatten, texture and set topology; rivers run the generator's river steps (carve downhill, widen, paint, topology).", true)),
            ("river", McpS.Obj(("widen", McpS.Bool(null, true)), ("downhill", McpS.Bool(null, true)), ("smooth_xz", McpS.Bool(null, true)), ("smooth_y", McpS.Bool(null, true)), ("resample", McpS.Bool(null, true)), ("carve", McpS.Bool(null, true)), ("paint", McpS.Bool(null, true)), ("topology", McpS.Bool(null, true)), ("riverside", McpS.Bool(null, true))).Desc("River apply options (all default true).")));
        schema["required"] = new JsonArray("type", "nodes");
        McpRegSync("path_create", "paths", "Create a path",
            "Create a road, trail, river, rail or power line from nodes (one undo step, including the terrain fit). Rules: roads connect monuments and avoid steep slopes (< ~15°) and water; " +
            "rivers should start high inland and end in the sea (below 0 m) — they are carved to flow downhill; rails need gentle curves and grades (< ~3°) and connect at rail monuments / train stations " +
            "(use rail_snap on the ends); power lines are straight segments between nodes (the game places pylons). " +
            "Example: {\"type\": \"Road\", \"nodes\": [{\"x\": -500, \"z\": 0}, {\"x\": -250, \"z\": 60}, {\"x\": 0, \"z\": 40}, {\"x\": 300, \"z\": -80}]}.",
            schema, "edit map", a =>
            {
                string type = a.Str("type");
                type = McpPathTypes.FirstOrDefault(t => t.Equals(type, StringComparison.OrdinalIgnoreCase)) ?? throw new McpArgException("type must be Road, Trail, River, Rail or Powerline");
                var nodes = McpNodes(a, out bool hasY);
                var pd = PedDefaultPath(type);
                pd.nodes = nodes;
                string nm = a.Opt("name");
                string prefix = type == "Trail" ? "Road" : type;
                if (nm != null)
                {
                    if (!nm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) nm = prefix + " " + nm;
                    if (_world.paths.Any(p => string.Equals(p.name, nm, StringComparison.OrdinalIgnoreCase))) throw new McpArgException($"A path called '{nm}' exists already.");
                }
                pd.name = nm ?? PedNextName(type);
                McpPathProps(pd, a);
                _world.paths.Add(pd);
                var pv = MakePathViz(pd, _world.paths.Count - 1);
                Push(new NewPathOp(this, pv));
                var o = McpPathJson(pv, false);
                if (a.Bool("apply", true)) o["terrain"] = McpApplyPath(pv, hasY, a);
                return McpResult.Of(o);
            });

        var eschema = McpPathPropSchema(
            ("name", McpS.Str("Path name.")),
            ("nodes", McpS.Arr(McpS.Obj(new[] { "x", "z" }, ("x", McpS.Num(null)), ("z", McpS.Num(null)), ("y", McpS.Num(null))), "Replace all nodes.", 2, 5000)),
            ("apply", McpS.Bool("Fit the terrain again afterwards (default false).", false)));
        eschema["required"] = new JsonArray("name");
        McpRegSync("path_edit", "paths", "Edit a path",
            "Change a path's nodes (replace the whole list) and/or its width and shoulders (one undo step). Example: {\"name\": \"Road 0\", \"width\": 12, \"apply\": true}.",
            eschema, "edit map", a =>
            {
                var pv = McpFindPath(a.Str("name"));
                bool hasY = false;
                if (a.Has("nodes")) { var nodes = McpNodes(a, out hasY); SelectPath(pv); PushPathNodes(pv, "edit nodes", nodes, pv.Data.start, pv.Data.end, -1); }
                (int f, string k)[] props = { (0, "width"), (1, "inner_padding"), (2, "outer_padding"), (3, "inner_fade"), (4, "outer_fade"), (5, "terrain_offset") };
                foreach (var (f, k) in props) if (a.Has(k)) { _pathTerrainEditLastProp = null; SetPathProp(pv, f, a.F(k)); }
                RebuildPathViz(pv);
                var o = McpPathJson(pv, false);
                if (a.Bool("apply", false)) o["terrain"] = McpApplyPath(pv, hasY, a);
                return McpResult.Of(o);
            });

        McpRegSync("path_delete", "paths", "Delete a path", "Delete a path by name (one undo step; the terrain it already changed stays — undo the creation instead to remove that too). Example: {\"name\": \"Road 2\"}.",
            McpS.Obj(new[] { "name" }, ("name", McpS.Str("Path name."))), "edit map", a =>
            {
                var pv = McpFindPath(a.Str("name"));
                SelectPath(pv); DeleteSelectedPath();
                return McpResult.Of(new JsonObject { ["deleted"] = a.Str("name") });
            });

        McpRegSync("path_apply", "paths", "Fit terrain to a path",
            "Fit the terrain to an existing path (Path Tools ▸ Apply to Terrain; rivers: Apply River). Choose height / splat / topology for roads and rails. Example: {\"name\": \"Rail 0\"}.",
            McpS.Obj(new[] { "name" }, ("name", McpS.Str("Path name.")), ("height", McpS.Bool(null, true)), ("splat", McpS.Bool(null, true)), ("topology", McpS.Bool(null, true)),
                ("river", McpS.AnyMap("River options as in path_create."))), "edit map", a =>
            {
                var pv = McpFindPath(a.Str("name"));
                return McpResult.Of(new JsonObject { ["path"] = pv.Data.name, ["terrain"] = McpApplyPath(pv, PathUsesNodeY(pv.Data), a) });
            });

        McpRegSync("rail_snap", "paths", "Snap a rail end",
            "Snap the start or end node of a rail path to the nearest rail connection within 250 m: another rail's node, the track end of a rail prefab (train station, rail monument) " +
            "or a monument's rail connection point, with the server's join rules (within 0.1 m / 10°). align turns the neighbouring node onto the track direction. " +
            "Example: {\"name\": \"Rail 0\", \"node\": \"end\", \"align\": true}.",
            McpS.Obj(new[] { "name" }, ("name", McpS.Str("Rail path name.")), ("node", McpS.Str("start, end or a node index (default end).", "end")), ("align", McpS.Bool("Align the direction (default true).", true))), "edit map", a =>
            {
                var pv = McpFindPath(a.Str("name"));
                if (PathTypeOf(pv) != "Rail") throw new McpArgException("rail_snap only works on Rail paths");
                string nd = a.Str("node", "end");
                int ix = nd == "start" ? 0 : nd == "end" ? pv.Data.nodes.Length - 1 : int.TryParse(nd, out int v) ? v : throw new McpArgException("node must be start, end or an index");
                if (ix < 0 || ix >= pv.Data.nodes.Length) throw new McpArgException("node index out of range");
                SelectPath(pv); _selNode = ix;
                string r = RailSnapSelected(a.Bool("align", true));
                var res = McpResult.Of(new JsonObject { ["result"] = r, ["path"] = McpPathJson(pv, false) });
                if (r.StartsWith("fail")) res.IsError = true;
                return res;
            });
    }
}
