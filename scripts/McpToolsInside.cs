using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AssetStudio;

namespace RustBuild;

// AI assistant tools (Mcp.cs): what a prefab is made of. The prefab library shows meshes and the ray tools see solids, but fx,
// triggers and sounds have neither: their size and place are only in the game's own component data, read here.
public partial class Main
{
    void McpToolsInside()
    {
        McpRegSync("prefab_components", "prefabs", "Inside of a prefab",
            "What a prefab from the library is made of: its nodes with place, turn and scale (inside their parent, Unity axes) and their components with the values the game stores " +
            "(colliders, triggers, lights, particle systems, scripts). Nothing needs to be placed. Use it for prefabs without a model (fx, volumes, sounds), whose size can't be measured " +
            "on the map. query keeps only components whose class contains one of the words, fields only values whose name contains one of the words (use it for particle systems, which " +
            "store hundreds). Example: {\"path\": \"assets/bundled/prefabs/modding/fx/smoke_volcano.prefab\", \"query\": \"ParticleSystem\", \"fields\": \"startSize scalar radius\"}.",
            McpS.Obj(new[] { "path" }, ("path", McpS.Str("Prefab path (from prefab_search).")), ("query", McpS.Str("Words of component classes to keep (default: all).")),
                ("fields", McpS.Str("Words of value names to keep (default: all).")), ("max_nodes", McpS.Int("Nodes at most (1-500, default 60).")),
                ("max_values", McpS.Int("Values per component at most (0-400, default 24)."))), "", a =>
            {
                string path = a.Str("path");
                var root = bundles == null ? null : ResolveDataGo(path);
                if (root == null) throw new McpArgException("prefab not found: " + path);
                string[] Words(string k) => (a.Str(k, "") ?? "").Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                var query = Words("query"); var fields = Words("fields");
                int maxNodes = Math.Clamp(a.Int("max_nodes", 60), 1, 500), maxValues = Math.Clamp(a.Int("max_values", 24), 0, 400), total = 0;
                bool Has(string[] w, string s) => w.Length == 0 || w.Any(x => s.Contains(x, StringComparison.OrdinalIgnoreCase));
                var nodes = new JsonArray();

                void Values(object o, string name, JsonObject to, int depth, ref int left)
                {
                    if (left <= 0 || depth > 6 || o == null) return;
                    if (o is IDictionary d) { foreach (DictionaryEntry e in d) Values(e.Value, name.Length == 0 ? $"{e.Key}" : $"{name}.{e.Key}", to, depth + 1, ref left); return; }
                    if (o is IList l && o is not string) { for (int i = 0; i < Math.Min(l.Count, 4); i++) Values(l[i], $"{name}[{i}]", to, depth + 1, ref left); return; }
                    if (!Has(fields, name) || !(o is string || o.GetType().IsPrimitive)) return;
                    if (o is float f && !float.IsFinite(f) || o is double g && !double.IsFinite(g)) return;
                    to[name] = o is string s ? s : JsonValue.Create(Math.Round(Convert.ToDouble(o), 4)); left--;
                }

                void Walk(GameObject go, string where, int depth)
                {
                    if (go == null || depth > 20) return;
                    total++; go.EnsureLinks();
                    string name = string.IsNullOrEmpty(go.m_Name) ? "(node)" : depth == 0 ? System.IO.Path.GetFileNameWithoutExtension(go.m_Name) : go.m_Name;
                    var comps = new JsonArray();
                    foreach (var pc in go.m_Components)
                    {
                        if (!pc.TryGet<AssetStudio.Object>(out var o) || o is AssetStudio.Transform) continue;
                        string cls = o is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : o.type.ToString();
                        if (!Has(query, cls)) continue;
                        var v = new JsonObject(); int left = maxValues;
                        try { Values(o.ToType(), "", v, 0, ref left); } catch (Exception e) { v["error"] = e.Message; }
                        comps.Add((JsonNode)new JsonObject { ["class"] = cls, ["values"] = v });
                    }
                    if (nodes.Count < maxNodes && (query.Length == 0 || comps.Count > 0))
                    {
                        var n = new JsonObject { ["node"] = where + name };
                        if (depth > 0 && !go.m_IsActive) n["inactive"] = true;   // prefab roots are stored inactive
                        if (go.m_Transform is { } t)
                        {
                            var q = t.m_LocalRotation; var e = new Godot.Quaternion(q.X, q.Y, q.Z, q.W);
                            n["position"] = new JsonArray(R3(t.m_LocalPosition.X), R3(t.m_LocalPosition.Y), R3(t.m_LocalPosition.Z));
                            n["quaternion"] = new JsonArray(R3(e.X), R3(e.Y), R3(e.Z), R3(e.W));
                            n["scale"] = new JsonArray(R3(t.m_LocalScale.X), R3(t.m_LocalScale.Y), R3(t.m_LocalScale.Z));
                        }
                        n["components"] = comps; nodes.Add((JsonNode)n);
                    }
                    if (go.m_Transform == null) return;
                    foreach (var ch in go.m_Transform.m_Children)
                        if (ch.TryGet(out AssetStudio.Transform tr) && tr.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, where + name + "/", depth + 1);
                }
                static JsonNode R3(float v) => JsonValue.Create(Math.Round(v, 3));

                Walk(root, "", 0);
                return McpResult.Of(new JsonObject { ["path"] = path, ["nodes_total"] = total, ["nodes"] = nodes });
            });
    }
}
