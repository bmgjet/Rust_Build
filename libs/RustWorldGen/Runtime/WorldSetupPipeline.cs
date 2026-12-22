using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace RustWorldGen
{
    /// <summary>One step of "assets/prefabs/engine/world setup.prefab": component class + serialized parameters.</summary>
    public sealed class PipelineEntry
    {
        public string Type;
        public Dictionary<string, object> Parameters = new(StringComparer.Ordinal);
        public string Description => Parameters.TryGetValue("Description", out var d) ? d as string ?? Type : Type;
        public override string ToString() => $"{Type} ({Description})";
    }

    /// <summary>
    /// The generation pipeline (component order + parameters). Embedded as Data/worldsetup.json, produced from the
    /// game's world setup dump (a text dump of its world setup prefab) with <see cref="ParseDump"/>.
    /// </summary>
    public static class WorldSetupPipeline
    {
        public static List<PipelineEntry> LoadEmbedded()
        {
            var asm = typeof(WorldSetupPipeline).Assembly;
            string res = asm.GetManifestResourceNames().First(n => n.EndsWith("worldsetup.json", StringComparison.OrdinalIgnoreCase));
            using var s = asm.GetManifestResourceStream(res);
            using var r = new StreamReader(s);
            return FromJson(r.ReadToEnd());
        }

        public static List<PipelineEntry> FromJson(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var list = new List<PipelineEntry>();
            foreach (var c in doc.RootElement.GetProperty("components").EnumerateArray())
            {
                var e = new PipelineEntry { Type = c.GetProperty("type").GetString() };
                if (c.TryGetProperty("params", out var p))
                    foreach (var kv in (Dictionary<string, object>)ToObject(p)) e.Parameters[kv.Key] = kv.Value;
                list.Add(e);
            }
            return list;
        }

        /// <summary>JsonElement → Dictionary/List/long/double/bool/string tree (the shape FieldBinder consumes).</summary>
        public static object ToObject(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var d = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var p in e.EnumerateObject()) d[p.Name] = ToObject(p.Value);
                    return d;
                case JsonValueKind.Array: return e.EnumerateArray().Select(ToObject).ToList();
                case JsonValueKind.String: return e.GetString();
                case JsonValueKind.Number: return e.TryGetInt64(out long l) ? (object)l : e.GetDouble();   // (object): else every int becomes double and 64-bit PathIDs round
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
        }

        // ---- dump → JSON -------------------------------------------------------------------------------------

        /// <summary>
        /// Parses the world setup dump: lines "  N Type: Key=Value; Key2={a=1, b=[...]}; ...". Index 0 (WorldSetup
        /// itself) is returned separately; the rest are the ProceduralComponents in GetComponentsInChildren order.
        /// </summary>
        public static (Dictionary<string, object> worldSetup, List<PipelineEntry> components) ParseDump(string text)
        {
            Dictionary<string, object> ws = null;
            var comps = new List<PipelineEntry>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r').Trim();
                int colon = line.IndexOf(": ", StringComparison.Ordinal);
                if (colon < 0) continue;
                string head = line.Substring(0, colon);
                int sp = head.IndexOf(' ');
                if (sp < 0 || !int.TryParse(head.Substring(0, sp), out _)) continue;
                string type = head.Substring(sp + 1).Trim();
                var pars = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (string part in SplitTop(line.Substring(colon + 2), "; "))
                {
                    int eq = part.IndexOf('=');
                    if (eq < 0) continue;
                    pars[part.Substring(0, eq)] = ParseValue(part.Substring(eq + 1));
                }
                if (type == "WorldSetup") ws = pars;
                else comps.Add(new PipelineEntry { Type = type, Parameters = pars });
            }
            return (ws, comps);
        }

        static object ParseValue(string s)
        {
            s = s.Trim();
            if (s.StartsWith("{") && s.EndsWith("}"))
            {
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (string part in SplitTop(s.Substring(1, s.Length - 2), ", "))
                {
                    int eq = part.IndexOf('=');
                    if (eq > 0) d[part.Substring(0, eq).Trim()] = ParseValue(part.Substring(eq + 1));
                }
                return d;
            }
            if (s.StartsWith("[") && s.EndsWith("]"))
            {
                string inner = s.Substring(1, s.Length - 2);
                return inner.Trim().Length == 0 ? new List<object>() : SplitTop(inner, ", ").Select(ParseValue).ToList();
            }
            if (s.StartsWith("ptr(") && s.EndsWith(")"))
            {
                string[] a = s.Substring(4, s.Length - 5).Split(',');
                return new Dictionary<string, object> { ["m_FileID"] = long.Parse(a[0], CultureInfo.InvariantCulture), ["m_PathID"] = long.Parse(a[1], CultureInfo.InvariantCulture) };
            }
            if (s == "∞") return "Infinity";
            if (s == "-∞") return "-Infinity";
            if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l)) return l;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dbl)) return dbl;
            return s;
        }

        static IEnumerable<string> SplitTop(string s, string sep)
        {
            int depth = 0, start = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '{' || c == '[' || c == '(') depth++;
                else if (c == '}' || c == ']' || c == ')') depth--;
                else if (depth == 0 && string.CompareOrdinal(s, i, sep, 0, sep.Length) == 0)
                {
                    yield return s.Substring(start, i - start);
                    start = i + sep.Length;
                    i += sep.Length - 1;
                }
            }
            if (start < s.Length) yield return s.Substring(start);
        }

        public static string ToJson(Dictionary<string, object> worldSetup, List<PipelineEntry> comps, string sourceNote)
        {
            var sb = new StringBuilder();
            sb.Append("{\n  \"source\": ").Append(Str(sourceNote)).Append(",\n");
            sb.Append("  \"note\": ").Append(Str("ProceduralComponents of the world setup prefab in execution order; seed of entry i = World.Seed + i. Infinity is written as the string \"Infinity\"; ptr(file,pathID) as {m_FileID,m_PathID}.")).Append(",\n");
            sb.Append("  \"worldSetup\": ");
            Write(sb, worldSetup, 2);
            sb.Append(",\n  \"components\": [\n");
            for (int i = 0; i < comps.Count; i++)
            {
                sb.Append("    { \"index\": ").Append(i).Append(", \"type\": ").Append(Str(comps[i].Type)).Append(", \"params\": ");
                Write(sb, comps[i].Parameters, -1);
                sb.Append(i + 1 < comps.Count ? " },\n" : " }\n");
            }
            sb.Append("  ]\n}\n");
            return sb.ToString();
        }

        // compact single-line JSON for values (indent < 0)
        static void Write(StringBuilder sb, object v, int indent)
        {
            switch (v)
            {
                case null: sb.Append("null"); break;
                case string s: sb.Append(Str(s)); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case long l: sb.Append(l.ToString(CultureInfo.InvariantCulture)); break;
                case double d: sb.Append(d.ToString("R", CultureInfo.InvariantCulture)); break;
                case Dictionary<string, object> dict:
                    sb.Append('{');
                    bool first = true;
                    foreach (var kv in dict)
                    {
                        if (!first) sb.Append(", ");
                        first = false;
                        sb.Append(Str(kv.Key)).Append(": ");
                        Write(sb, kv.Value, -1);
                    }
                    sb.Append('}');
                    break;
                case List<object> list:
                    sb.Append('[');
                    for (int i = 0; i < list.Count; i++) { if (i > 0) sb.Append(", "); Write(sb, list[i], -1); }
                    sb.Append(']');
                    break;
                default: sb.Append(Str(Convert.ToString(v, CultureInfo.InvariantCulture))); break;
            }
        }

        static string Str(string s) => JsonSerializer.Serialize(s ?? "", new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
