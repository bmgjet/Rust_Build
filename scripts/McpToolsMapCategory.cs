using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant tools (Mcp.cs): the category text each prefab carries in the map file (PrefabData.category). Rust reads it as
// the place name of a monument_marker; other prefabs normally say "Decor". prefab_place sets it, prefab_query shows it.
public partial class Main
{
    const int McpMapCategoryMax = 256;

    static JsonObject McpMapCategorySchema() => McpS.Str("Category text saved in the map file (default Decor; a monument_marker's place name).");

    // null = not given
    static string McpMapCategoryOf(McpArgs it)
    {
        string c = it.Opt("map_category")?.Trim();
        if (string.IsNullOrEmpty(c)) return null;
        if (c.Length > McpMapCategoryMax) throw new McpArgException($"map_category is longer than {McpMapCategoryMax} characters");
        if (c == BlockGenCat) throw new McpArgException("that map_category is reserved for generated building blocks");
        return c;
    }

    sealed class McpMapCategoryOp : IUndoable
    {
        readonly Main m; readonly List<(Inst ins, string from, string to)> l;
        public McpMapCategoryOp(Main m, List<(Inst, string, string)> l) { this.m = m; this.l = l; }
        public void DoUndo() { for (int i = l.Count - 1; i >= 0; i--) m.CoopSetCat(l[i].ins, l[i].from); }
        public void DoRedo() { foreach (var e in l) m.CoopSetCat(e.ins, e.to); }
        public string Label => "AI: map category";
    }

    void McpToolsMapCategory()
    {
        McpRegSync("prefab_set_category", "prefabs", "Set map file category",
            "Set the category text placed prefabs carry in the map file (one undo step). On a monument_marker this is the place name shown on the in-game map. " +
            "Other prefabs normally use Decor; some server plugins read special values. Building blocks have no category. " +
            "Example: {\"items\": [{\"id\": \"0:12\", \"map_category\": \"Harbour Town\"}]}.",
            McpS.Obj(new[] { "items" }, ("items", McpS.Arr(McpS.Obj(new[] { "id", "map_category" }, ("id", McpS.Str("Prefab id from prefab_place / prefab_query.")),
                ("map_category", McpMapCategorySchema())), "Changes.", 1, 5000))), "edit map", a =>
            {
                var byId = McpInstById(); var edits = new List<(Inst, string, string)>(); var errs = new JsonArray();
                foreach (var n in a.Arr("items"))
                {
                    var it = a.Sub(n); string id = it.Str("id");
                    if (!byId.TryGetValue(id, out var ins)) { errs.Add((JsonNode)$"{id}: no such prefab"); continue; }
                    if (McpLockedRefuse(ins, errs)) continue;
                    if (IsBlockInst(ins)) { errs.Add((JsonNode)$"{id}: a building block has no map category"); continue; }
                    string to;
                    try { to = McpMapCategoryOf(it) ?? throw new McpArgException("map_category is empty"); } catch (McpArgException e) { errs.Add((JsonNode)$"{id}: {e.Message}"); continue; }
                    string from = CoopCatOf(ins);
                    if (from == to) continue;
                    CoopSetCat(ins, to); edits.Add((ins, from, to));
                }
                if (edits.Count > 0) Push(new McpMapCategoryOp(this, edits));
                var o = new JsonObject { ["changed"] = edits.Count };
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });
    }
}
