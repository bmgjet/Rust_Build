using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RustBuild.MapIO;

namespace RustBuild;

// Job files (command line --job, Tools ▸ Utilities ▸ Job Editor ▸ Run now): JSON with one step ({"type": "procgen", …}) or
// {"name": …, "steps": [ … ]}. Every job type declares its settings once (JF fields: type, default, range, tip, group);
// the same declaration validates and normalises a job, prints the JSON Schema (--schema) and builds the Job Editor form.
// Files are given as a path, {"path": …}, {"base64": …, "name": …} (or a "data:…;base64," string) or {"step": "<id>"}
// (the output of an earlier step). "output": a path, or "base64" (the file comes back base64 in the done event).
public partial class Main
{
    public const int JobFormat = 1;
    const int JobNeedNone = 0, JobNeedEditor = 1, JobNeedRender = 2;
    static readonly string[] JobNeedNames = { "headless", "editor", "window" };

    enum JK { Str, Int, Num, Bool, Enum, File, Obj, ObjArr, Map, IntArr, Time, Flags, StrArr }

    sealed class JF
    {
        public string Key, Label, Tip, Group;
        public JK Kind;
        public JsonNode Def;
        public double? Min, Max;
        public double Step = 1;
        public bool Unbounded, Required;
        public string[] Enum, Exts, Specials, Flags;
        public JF[] Sub;
        public Func<string, bool> MapAllow;   // Map: extra keys allowed besides Sub
        public JF Clone() => (JF)MemberwiseClone();
    }

    static JF JStr(string key, string label, string def = "", string tip = null, string group = null) => new() { Key = key, Label = label, Kind = JK.Str, Def = def, Tip = tip, Group = group };
    static JF JInt(string key, string label, long def, double? min = null, double? max = null, string tip = null, string group = null, bool unbounded = false) => new() { Key = key, Label = label, Kind = JK.Int, Def = def, Min = min, Max = max, Tip = tip, Group = group, Unbounded = unbounded };
    static JF JNum(string key, string label, double def, double? min = null, double? max = null, double step = 0.01, string tip = null, string group = null, bool unbounded = false) => new() { Key = key, Label = label, Kind = JK.Num, Def = def, Min = min, Max = max, Step = step, Tip = tip, Group = group, Unbounded = unbounded };
    static JF JBool(string key, string label, bool def, string tip = null, string group = null) => new() { Key = key, Label = label, Kind = JK.Bool, Def = def, Tip = tip, Group = group };
    static JF JEnum(string key, string label, string def, string[] values, string tip = null, string group = null) => new() { Key = key, Label = label, Kind = JK.Enum, Def = def, Enum = values, Tip = tip, Group = group };
    static JF JFile(string key, string label, string[] exts, string tip = null, string group = null, bool required = false, params string[] specials) => new() { Key = key, Label = label, Kind = JK.File, Exts = exts, Tip = tip, Group = group, Required = required, Specials = specials.Length > 0 ? specials : null };
    static JF JTime(string key, string label, string tip = null, string group = null) => new() { Key = key, Label = label, Kind = JK.Time, Tip = tip, Group = group };

    sealed class JobDef
    {
        public string Type, Title, Desc, OutExt;
        public JF[] Fields;
        public Func<JsonObject, int> Need;
        public Func<JobCtx, JsonObject, string, Task<JobResult>> Run;
        public JsonObject Sample;
        public Func<Main, JsonObject, string> Check;   // extra validation (null = ok)
    }

    sealed class JobResult { public string Path; public JsonObject Info = new(); }

    sealed class JobException : Exception { public int Code; public JobException(int code, string msg) : base(msg) { Code = code; } }

    // ---------------------------------------------------------------- registry
    List<JobDef> _jobDefs;
    List<JobDef> JobDefs => _jobDefs ??= JobBuildDefs();
    JobDef JobDefOf(string type) => JobDefs.FirstOrDefault(d => d.Type == type);

    List<JobDef> JobBuildDefs()
    {
        var l = new List<JobDef> { JobProcgenDef(), JobMapRenderDef(), JobDemoDef() };
        JobMoreDefs(l);   // .sav job types (JobsSave.cs)
        return l;
    }
    partial void JobMoreDefs(List<JobDef> defs);

    static JF[] JobCommonFields(JobDef d) => new[]
    {
        JEnum("type", "Job type", d.Type, new[] { d.Type }, "What this step does."),
        JStr("id", "Step id", "", "Optional name of this step; later steps use its output with {\"step\": \"<id>\"}."),
        JStr("output", "Output", "", $"Where the result ({d.OutExt}) is written: a file path (relative = next to the job file, or --out-dir), or \"base64\" to get the file back base64 in the done event. Empty = a default name in the output folder."),
        JBool("overwrite", "Overwrite an existing output file", true),
    };

    JF[] JobStepFields(JobDef d) => JobCommonFields(d).Concat(d.Fields).ToArray();

    static readonly string[] JobTopKeys = { "name", "client", "out_dir", "steps", "description" };

    // ---------------------------------------------------------------- parsing + validation
    sealed class JobSpec { public string Name = "job"; public string Client, OutDir, BaseDir; public List<JsonObject> Steps = new(); public List<JobDef> Defs = new(); }

    static readonly JsonDocumentOptions JobDocOpts = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    static readonly JsonSerializerOptions JobPretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static JsonNode JobParseText(string text, List<string> errs)
    {
        try { return JsonNode.Parse(text, null, JobDocOpts); }
        catch (Exception e) { errs.Add("not valid JSON: " + e.Message); return null; }
    }

    /// <summary>Checks a job and returns it normalised (values coerced to their types, defaults NOT filled in). errs collects every problem.</summary>
    JobSpec JobValidate(JsonNode root, List<string> errs)
    {
        if (root is not JsonObject o) { errs.Add("the job must be a JSON object"); return null; }
        var spec = new JobSpec();
        var stepNodes = new List<(JsonObject, string)>();
        if (o["steps"] is JsonNode sn)
        {
            if (o.ContainsKey("type")) errs.Add("give either \"type\" (one step) or \"steps\" (a list), not both");
            if (sn is not JsonArray arr || arr.Count == 0) { errs.Add("\"steps\" must be a non-empty list of step objects"); return null; }
            for (int i = 0; i < arr.Count; i++)
                if (arr[i] is JsonObject so) stepNodes.Add((so, $"step {i + 1}")); else errs.Add($"step {i + 1} is not an object");
            foreach (var kv in o)
                if (!JobTopKeys.Contains(kv.Key) && !JobIgnoredKey(kv.Key)) errs.Add($"unknown top-level key '{kv.Key}' (allowed: {string.Join(", ", JobTopKeys)}, or one step with \"type\")");
        }
        else
        {
            var one = new JsonObject();
            foreach (var kv in o) if (kv.Key != "name" && kv.Key != "client" && kv.Key != "out_dir" && kv.Key != "description") one[kv.Key] = kv.Value?.DeepClone();
            stepNodes.Add((one, "job"));
        }
        if (o["name"] is JsonNode nm) spec.Name = nm.ToString();
        if (o["client"] is JsonNode cl) spec.Client = cl.ToString();
        if (o["out_dir"] is JsonNode od) spec.OutDir = od.ToString();
        if (stepNodes.Count > 64) errs.Add("at most 64 steps");
        var ids = new List<string>();
        foreach (var (so, where) in stepNodes)
        {
            string type = so["type"]?.ToString();
            var def = type == null ? null : JobDefOf(type);
            if (def == null) { errs.Add($"{where}: \"type\" must be one of {string.Join(", ", JobDefs.Select(d => d.Type))}{(type == null ? "" : $" (got '{type}')")}"); continue; }
            string w = $"{where} ({type})";
            var norm = JobCheckObj(so, JobStepFields(def), w, errs, ids);
            string id = norm["id"]?.ToString();
            if (!string.IsNullOrEmpty(id)) { if (ids.Contains(id)) errs.Add($"{w}: id '{id}' is used twice"); ids.Add(id); }
            else ids.Add("");
            if (def.Check != null && def.Check(this, norm) is string ce) errs.Add($"{w}: {ce}");
            spec.Steps.Add((JsonObject)JsonNode.Parse(norm.ToJsonString())); spec.Defs.Add(def);
        }
        return errs.Count == 0 ? spec : null;
    }

    static bool JobIgnoredKey(string k) => k.StartsWith("_") || k.StartsWith("$") || k == "comment";

    JsonObject JobCheckObj(JsonObject src, JF[] fields, string where, List<string> errs, List<string> earlierIds)
    {
        var res = new JsonObject();
        foreach (var kv in src)
        {
            if (JobIgnoredKey(kv.Key)) continue;
            var f = fields.FirstOrDefault(x => x.Key == kv.Key);
            if (f == null) { errs.Add($"{where}: unknown setting '{kv.Key}' (see --schema)"); continue; }
            var v = JobCheckValue(kv.Value, f, $"{where}: {kv.Key}", errs, earlierIds);
            if (v != null) res[kv.Key] = v;
        }
        foreach (var f in fields) if (f.Required && !res.ContainsKey(f.Key)) errs.Add($"{where}: '{f.Key}' is required");
        return res;
    }

    JsonNode JobCheckValue(JsonNode v, JF f, string where, List<string> errs, List<string> earlierIds)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string S() => v is JsonValue jv && jv.TryGetValue(out string s) ? s : v?.ToJsonString();
        bool Num(out double d)
        {
            d = 0;
            if (v is JsonValue jv)
            {
                if (JobNum(jv, out double x)) { d = x; return true; }
                if (jv.TryGetValue(out string s) && double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, inv, out x)) { d = x; return true; }
            }
            return false;
        }
        string Range(double d) => !f.Unbounded && ((f.Min != null && d < f.Min - 1e-9) || (f.Max != null && d > f.Max + 1e-9)) ? $"{where}: {d.ToString(inv)} is outside {f.Min?.ToString(inv) ?? "…"}–{f.Max?.ToString(inv) ?? "…"}" : null;
        if (v == null) { errs.Add($"{where}: null is not allowed"); return null; }
        switch (f.Kind)
        {
            case JK.Str: return JsonValue.Create(S());
            case JK.Bool:
            {
                if (v is JsonValue jv && jv.TryGetValue(out bool b)) return b;
                string s = S()?.Trim().ToLowerInvariant();
                if (s is "true" or "1" or "yes" or "on") return true;
                if (s is "false" or "0" or "no" or "off") return false;
                errs.Add($"{where}: expected true or false"); return null;
            }
            case JK.Int:
            {
                if (!Num(out double d) || Math.Abs(d - Math.Round(d)) > 1e-9) { errs.Add($"{where}: expected a whole number"); return null; }
                if (Range(d) is string r) { errs.Add(r); return null; }
                return (long)Math.Round(d);
            }
            case JK.Num:
            {
                if (!Num(out double d) || double.IsNaN(d) || double.IsInfinity(d)) { errs.Add($"{where}: expected a number"); return null; }
                if (Range(d) is string r) { errs.Add(r); return null; }
                return d;
            }
            case JK.Enum:
            {
                string s = S()?.Trim();
                var m = f.Enum.FirstOrDefault(e => string.Equals(e, s, StringComparison.OrdinalIgnoreCase));
                if (m == null) { errs.Add($"{where}: '{s}' is not one of {string.Join(", ", f.Enum)}"); return null; }
                return m;
            }
            case JK.Time:
            {
                if (JobParseTime(v) is double t) { if (t < 0) { errs.Add($"{where}: negative time"); return null; } return t; }
                errs.Add($"{where}: expected seconds (number) or a time like \"1:23.5\""); return null;
            }
            case JK.IntArr:
            {
                if (v is not JsonArray a) { errs.Add($"{where}: expected a list of whole numbers"); return null; }
                var r = new JsonArray();
                foreach (var e in a) { if (JobNum(e, out double d) && Math.Abs(d - Math.Round(d)) < 1e-9) r.Add((long)Math.Round(d)); else errs.Add($"{where}: '{e?.ToJsonString()}' is not a whole number"); }
                return r;
            }
            case JK.StrArr:
            {
                var items = v is JsonArray sa ? sa.Select(e => e is JsonValue ev && ev.TryGetValue(out string es) ? es : e?.ToJsonString() ?? "").ToList()
                    : (S() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                var r = new JsonArray();
                foreach (var it in items)
                {
                    string t = it.Trim();
                    if (t.Length == 0) continue;
                    if (f.Enum != null) { var m = f.Enum.FirstOrDefault(e => string.Equals(e, t, StringComparison.OrdinalIgnoreCase)); if (m == null) { errs.Add($"{where}: '{t}' is not one of {string.Join(", ", f.Enum)}"); continue; } t = m; }
                    r.Add(t);
                }
                return r;
            }
            case JK.Flags:
            {
                if (Num(out double d)) return (long)d;
                if (v is not JsonArray a) { errs.Add($"{where}: expected a list of names ({string.Join(", ", f.Flags)}) or a bit mask"); return null; }
                long m = 0;
                foreach (var e in a)
                {
                    int i = Array.FindIndex(f.Flags, n => string.Equals(n, e?.ToString(), StringComparison.OrdinalIgnoreCase));
                    if (i < 0) errs.Add($"{where}: unknown name '{e}' (use {string.Join(", ", f.Flags)})"); else m |= 1L << i;
                }
                return m;
            }
            case JK.File:
            {
                if (v is JsonValue)
                {
                    string s = S() ?? "";
                    if (f.Specials != null && f.Specials.Any(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase))) return f.Specials.First(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase));
                    if (s.Length == 0) { if (f.Required) errs.Add($"{where}: a file is required"); return null; }
                    if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || s.StartsWith("base64:", StringComparison.OrdinalIgnoreCase)) { if (CommandLinePayload(s) == null) errs.Add($"{where}: the base64 data is not valid"); }
                    return s;
                }
                if (v is JsonObject fo)
                {
                    var keys = fo.Select(k => k.Key).Where(k => !JobIgnoredKey(k)).ToList();
                    if (fo["step"] is JsonNode stp)
                    {
                        string id = stp.ToString();
                        if (!earlierIds.Contains(id) || id.Length == 0) errs.Add($"{where}: no earlier step has the id '{id}'");
                        return new JsonObject { ["step"] = id };
                    }
                    if (fo["base64"] is JsonNode b64)
                    {
                        if (CommandLinePayload(b64.ToString()) == null) errs.Add($"{where}: the base64 data is not valid");
                        var r = new JsonObject { ["base64"] = b64.ToString() };
                        if (fo["name"] is JsonNode n) r["name"] = n.ToString();
                        return r;
                    }
                    if (fo["path"] is JsonNode p) return new JsonObject { ["path"] = p.ToString() };
                    errs.Add($"{where}: a file object needs \"path\", \"base64\" or \"step\""); return null;
                }
                errs.Add($"{where}: expected a path, {{\"path\": …}}, {{\"base64\": …}} or {{\"step\": …}}"); return null;
            }
            case JK.Obj:
            {
                if (v is not JsonObject so) { errs.Add($"{where}: expected an object"); return null; }
                return JobCheckObj(so, f.Sub, where, errs, earlierIds);
            }
            case JK.ObjArr:
            {
                if (v is not JsonArray a) { errs.Add($"{where}: expected a list of objects"); return null; }
                var r = new JsonArray();
                for (int i = 0; i < a.Count; i++)
                {
                    if (a[i] is not JsonObject so) { errs.Add($"{where}[{i}]: expected an object"); continue; }
                    r.Add(JobCheckObj(so, f.Sub, $"{where}[{i}]", errs, earlierIds));
                }
                return r;
            }
            case JK.Map:
            {
                if (v is not JsonObject mo) { errs.Add($"{where}: expected an object of settings"); return null; }
                var r = new JsonObject();
                foreach (var kv in mo)
                {
                    if (JobIgnoredKey(kv.Key)) continue;
                    var sf = f.Sub?.FirstOrDefault(x => x.Key == kv.Key);
                    if (sf != null) { var cv = JobCheckValue(kv.Value, sf, $"{where}.{kv.Key}", errs, earlierIds); if (cv != null) r[kv.Key] = cv; }
                    else if (f.MapAllow != null && f.MapAllow(kv.Key)) r[kv.Key] = kv.Value is JsonValue ? JsonValue.Create(S2(kv.Value)) : kv.Value?.DeepClone();
                    else errs.Add($"{where}: unknown key '{kv.Key}' (see --schema)");
                }
                return r;
            }
        }
        return null;
        static string S2(JsonNode n) => n is JsonValue jv && jv.TryGetValue(out string s) ? s : n?.ToJsonString();
    }

    static double? JobParseTime(JsonNode v)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (v is JsonValue jv && !jv.TryGetValue(out string _) && JobNum(jv, out double d)) return d;
        string s = v?.ToString()?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        var parts = s.Split(':');
        if (parts.Length > 3) return null;
        double t = 0;
        foreach (var p in parts) { if (!double.TryParse(p, System.Globalization.NumberStyles.Float, inv, out double x) || x < 0) return null; t = t * 60 + x; }
        return t;
    }

    static byte[] CommandLinePayload(string s)
    {
        if (s == null) return null;
        if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) { int c = s.IndexOf(','); if (c < 0 || !s.Substring(0, c).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null; s = s[(c + 1)..]; }
        else if (s.StartsWith("base64:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        try { return Convert.FromBase64String(new string(s.Where(ch => !char.IsWhiteSpace(ch)).ToArray())); } catch { return null; }
    }

    int JobNeedOf(JobSpec spec) => spec.Steps.Select((s, i) => spec.Defs[i].Need?.Invoke(s) ?? JobNeedEditor).DefaultIfEmpty(0).Max();

    // ---------------------------------------------------------------- JSON Schema
    JsonObject JobSchema(string type)
    {
        var defs = new JsonObject { ["file"] = JobFileSchema() };
        foreach (var d in JobDefs) defs[d.Type] = JobStepSchema(d);
        if (type != null)
        {
            var d = JobDefOf(type);
            if (d == null) return null;
            var one = JobStepSchema(d);
            one["$schema"] = "https://json-schema.org/draft/2020-12/schema";
            one["title"] = $"Rust Build job step: {d.Type}";
            one["$defs"] = new JsonObject { ["file"] = JobFileSchema() };
            return one;
        }
        var stepRef = new JsonObject { ["oneOf"] = new JsonArray(JobDefs.Select(d => (JsonNode)new JsonObject { ["$ref"] = "#/$defs/" + d.Type }).ToArray()) };
        var multi = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Name shown in the progress events." },
                ["description"] = new JsonObject { ["type"] = "string" },
                ["client"] = new JsonObject { ["type"] = "string", ["description"] = "Rust client folder (contains Bundles). Default: --client, the folder the program sits in, or the saved setting." },
                ["out_dir"] = new JsonObject { ["type"] = "string", ["description"] = "Folder for relative / default outputs. Default: --out-dir, else the job file's folder, else the current folder." },
                ["steps"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 64, ["items"] = stepRef },
            },
            ["required"] = new JsonArray("steps"),
            ["additionalProperties"] = false,
        };
        return new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = "Rust Build job",
            ["description"] = $"Job format {JobFormat}. One step object (with \"type\") or {{\"name\", \"steps\": [...]}}. Keys starting with _ or $ are ignored. Numbers and booleans may also be given as strings.",
            ["oneOf"] = new JsonArray(stepRef.DeepClone(), multi),
            ["$defs"] = defs,
        };
    }

    static JsonObject JobFileSchema() => new()
    {
        ["description"] = "A file: a path (relative to the job file / --out-dir), a \"data:…;base64,…\" or \"base64:…\" string, {\"path\": …}, {\"base64\": …, \"name\": \"file.ext\"} or {\"step\": \"<id>\"} (output of an earlier step).",
        ["oneOf"] = new JsonArray(
            new JsonObject { ["type"] = "string" },
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } }, ["required"] = new JsonArray("path"), ["additionalProperties"] = false },
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["base64"] = new JsonObject { ["type"] = "string", ["contentEncoding"] = "base64" }, ["name"] = new JsonObject { ["type"] = "string" } }, ["required"] = new JsonArray("base64"), ["additionalProperties"] = false },
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["step"] = new JsonObject { ["type"] = "string" } }, ["required"] = new JsonArray("step"), ["additionalProperties"] = false }),
    };

    JsonObject JobStepSchema(JobDef d)
    {
        var o = JobObjSchema(JobStepFields(d));
        o["title"] = d.Title;
        o["description"] = d.Desc;
        var req = o["required"] as JsonArray ?? new JsonArray();
        if (!req.Any(x => x?.ToString() == "type")) req.Insert(0, "type");
        o["required"] = req;
        return o;
    }

    static JsonObject JobObjSchema(JF[] fields)
    {
        var props = new JsonObject();
        foreach (var f in fields) props[f.Key] = JobFieldSchema(f);
        var o = new JsonObject { ["type"] = "object", ["properties"] = props, ["additionalProperties"] = false };
        var req = fields.Where(f => f.Required).Select(f => (JsonNode)f.Key).ToArray();
        if (req.Length > 0) o["required"] = new JsonArray(req);
        return o;
    }

    static JsonObject JobFieldSchema(JF f)
    {
        JsonObject o;
        switch (f.Kind)
        {
            case JK.Int: o = new JsonObject { ["type"] = "integer" }; break;
            case JK.Num: o = new JsonObject { ["type"] = "number" }; break;
            case JK.Bool: o = new JsonObject { ["type"] = "boolean" }; break;
            case JK.Enum: o = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(f.Enum.Select(e => (JsonNode)e).ToArray()) }; break;
            case JK.Time: o = new JsonObject { ["type"] = new JsonArray("number", "string"), ["pattern"] = @"^\d+(\.\d+)?(:\d+(\.\d+)?){0,2}$" }; break;
            case JK.IntArr: o = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" } }; break;
            case JK.StrArr: o = new JsonObject { ["type"] = "array", ["items"] = f.Enum == null ? new JsonObject { ["type"] = "string" } : new JsonObject { ["enum"] = new JsonArray(f.Enum.Select(e => (JsonNode)e).ToArray()) } }; break;
            case JK.Flags: o = new JsonObject { ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "integer", ["minimum"] = 0 }, new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["enum"] = new JsonArray(f.Flags.Select(e => (JsonNode)e).ToArray()) } }) }; break;
            case JK.File:
                o = f.Specials == null ? new JsonObject { ["$ref"] = "#/$defs/file" }
                    : new JsonObject { ["anyOf"] = new JsonArray(new JsonObject { ["enum"] = new JsonArray(f.Specials.Select(e => (JsonNode)e).ToArray()) }, new JsonObject { ["$ref"] = "#/$defs/file" }) };
                if (f.Exts != null) o["x-extensions"] = new JsonArray(f.Exts.Select(e => (JsonNode)e).ToArray());
                break;
            case JK.Obj: o = JobObjSchema(f.Sub); break;
            case JK.ObjArr: o = new JsonObject { ["type"] = "array", ["items"] = JobObjSchema(f.Sub) }; break;
            case JK.Map:
                o = JobObjSchema(f.Sub ?? Array.Empty<JF>());
                if (f.MapAllow != null) o["additionalProperties"] = true;
                break;
            default: o = new JsonObject { ["type"] = "string" }; break;
        }
        if (!f.Unbounded && f.Min != null && f.Kind is JK.Int or JK.Num) o["minimum"] = f.Min;
        if (!f.Unbounded && f.Max != null && f.Kind is JK.Int or JK.Num) o["maximum"] = f.Max;
        if (f.Def != null) o["default"] = f.Def.DeepClone();
        string desc = f.Label + (string.IsNullOrEmpty(f.Tip) ? "" : ". " + f.Tip);
        if (f.Unbounded && f.Min != null && f.Max != null) desc += $" (usual range {f.Min}–{f.Max})";
        o["description"] = desc;
        if (f.Group != null) o["x-group"] = f.Group;
        return o;
    }

    // ---------------------------------------------------------------- runner
    sealed class JobCtx
    {
        public string JobName = "job", BaseDir, OutDir, TempDir;
        public int Index, Count;
        public string StepType, StepId;
        public readonly Dictionary<string, string> Outputs = new();
        public readonly CancellationTokenSource Cts = new();
        public bool InEditor;
        public Action<JsonObject> Sink = _ => { };
        public Func<(float frac, string msg)> PollSource;   // per-frame progress source while an editor operation is awaited
        public float Frac; public string Msg = "";
        long _lastEmit; float _lastFrac = -1f; string _lastMsg;
        public bool Cancelled => Cts.IsCancellationRequested;
        public CancellationToken Ct => Cts.Token;
        public int IntervalMs = 250;

        public void Report(float frac, string msg)
        {
            if (frac >= 0f) Frac = Math.Clamp(frac, 0f, 1f);
            if (msg != null) Msg = msg;
            long now = System.Environment.TickCount64;
            bool changed = Math.Abs(Frac - _lastFrac) >= 0.01f || Msg != _lastMsg;
            if (!changed || now - Interlocked.Read(ref _lastEmit) < IntervalMs) return;
            Interlocked.Exchange(ref _lastEmit, now); _lastFrac = Frac; _lastMsg = Msg;
            float overall = (Index + Frac) / Math.Max(1, Count);
            Sink(new JsonObject { ["event"] = "progress", ["job"] = JobName, ["step"] = Index + 1, ["steps"] = Count, ["type"] = StepType, ["pct"] = Math.Round(overall * 100, 1), ["step_pct"] = Math.Round(Frac * 100, 1), ["msg"] = Msg });
        }
        public void Log(string msg, string level = "info") => Sink(new JsonObject { ["event"] = "log", ["level"] = level, ["job"] = JobName, ["step"] = Index + 1, ["msg"] = msg });
        public void Check() { if (Cancelled) throw new OperationCanceledException(); }
    }

    JobCtx _jobCtx;   // the running job (one at a time)
    public bool JobRunning => _jobCtx != null;

    /// <summary>Runs every step. Returns (exit code, message, outputs). Never throws.</summary>
    async Task<(int code, string msg, JsonArray outputs)> JobRunAll(JobSpec spec, JobCtx ctx)
    {
        var outs = new JsonArray();
        if (_jobCtx != null) return (Cli.ExitFailed, "another job is running", outs);
        _jobCtx = ctx;
        ctx.Count = spec.Steps.Count; ctx.JobName = spec.Name;
        ctx.TempDir = Path.Combine(Path.GetTempPath(), $"rustbuild_job_{System.Environment.ProcessId}_{Random.Shared.Next(100000, 999999)}");
        Directory.CreateDirectory(ctx.TempDir);
        GetTree().ProcessFrame += JobPump;
        try
        {
            for (int i = 0; i < spec.Steps.Count; i++)
            {
                var st = spec.Steps[i]; var def = spec.Defs[i];
                ctx.Index = i; ctx.StepType = def.Type; ctx.StepId = st["id"]?.ToString() ?? ""; ctx.Frac = 0; ctx.Msg = "";
                ctx.Check();
                ctx.Sink(new JsonObject { ["event"] = "step", ["state"] = "start", ["job"] = ctx.JobName, ["step"] = i + 1, ["steps"] = ctx.Count, ["type"] = def.Type, ["id"] = ctx.StepId });
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string outSpec = st["output"]?.ToString() ?? "";
                bool b64 = outSpec.Equals("base64", StringComparison.OrdinalIgnoreCase);
                string outPath = b64 ? Path.Combine(ctx.TempDir, $"step{i + 1}_out{def.OutExt}") : outSpec.Length > 0 ? JobAbs(ctx, outSpec, ctx.OutDir) : null;
                if (outPath != null && !b64)
                {
                    if (File.Exists(outPath) && st["overwrite"] is JsonValue ow && !(ow.TryGetValue(out bool owb) && owb)) throw new JobException(Cli.ExitInput, $"{outPath} exists and overwrite is false");
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                }
                GD.Print($"[job] step {i + 1}/{ctx.Count} {def.Type} → {(b64 ? "base64" : outPath ?? "(default name)")}");
                JobResult r;
                if (b64)
                {
                    // base64 output: the step picks its usual file name inside a private temp folder
                    string keepOut = ctx.OutDir; ctx.OutDir = Path.Combine(ctx.TempDir, "out" + (i + 1)); Directory.CreateDirectory(ctx.OutDir);
                    try { r = await def.Run(ctx, st, null); } finally { ctx.OutDir = keepOut; }
                }
                else r = await def.Run(ctx, st, outPath);
                ctx.PollSource = null;
                ctx.Check();
                if (r?.Path == null || !File.Exists(r.Path)) throw new JobException(Cli.ExitFailed, "the step produced no output file");
                if (ctx.StepId.Length > 0) ctx.Outputs[ctx.StepId] = r.Path;
                ctx.Outputs["#" + (i + 1)] = r.Path;
                var o = new JsonObject { ["step"] = i + 1, ["id"] = ctx.StepId, ["type"] = def.Type, ["name"] = Path.GetFileName(r.Path), ["bytes"] = new FileInfo(r.Path).Length };
                if (b64) o["base64"] = Convert.ToBase64String(File.ReadAllBytes(r.Path));
                else o["path"] = r.Path;
                foreach (var kv in r.Info) o[kv.Key] = kv.Value?.DeepClone();
                outs.Add(o);
                ctx.Frac = 1f;
                var done = new JsonObject { ["event"] = "step", ["state"] = "done", ["job"] = ctx.JobName, ["step"] = i + 1, ["steps"] = ctx.Count, ["type"] = def.Type, ["id"] = ctx.StepId, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1), ["output"] = b64 ? "base64" : r.Path };
                foreach (var kv in r.Info) done[kv.Key] = kv.Value?.DeepClone();
                ctx.Sink(done);
                ctx.Sink(new JsonObject { ["event"] = "progress", ["job"] = ctx.JobName, ["step"] = i + 1, ["steps"] = ctx.Count, ["type"] = def.Type, ["pct"] = Math.Round((i + 1) * 100.0 / ctx.Count, 1), ["step_pct"] = 100.0, ["msg"] = "done" });
            }
            return (Cli.ExitOk, "ok", outs);
        }
        catch (OperationCanceledException) { return (Cli.ExitCancelled, "cancelled", outs); }
        catch (JobException e) { return (e.Code, e.Message, outs); }
        catch (Exception e) { GD.PrintErr("[job] " + e); return (Cli.ExitFailed, e.GetBaseException().Message, outs); }
        finally
        {
            GetTree().ProcessFrame -= JobPump;
            ctx.PollSource = null;
            _jobCtx = null;
            try { Directory.Delete(ctx.TempDir, true); } catch { }
        }
    }

    // every frame while a job runs: progress of the awaited editor operation, cancel requests
    void JobPump()
    {
        var ctx = _jobCtx;
        if (ctx == null) return;
        if (Cli.Active && Cli.PollCancel() && !ctx.Cancelled) JobCancel();
        if (ctx.PollSource != null)
        {
            try { var (f, m) = ctx.PollSource(); ctx.Report(f, m); } catch { }
        }
    }

    /// <summary>Cancel the running job: the step's own token plus whatever editor operation it is waiting on.</summary>
    void JobCancel()
    {
        var ctx = _jobCtx;
        if (ctx == null) return;
        ctx.Cts.Cancel();
        GD.Print("[job] cancel requested");
        try { _busy?.Cts?.Cancel(); } catch { }
        try { if (LoadCancelArmed) LoadCancelRequest(); } catch { }
        try { if (_cinRecording) RecCancel(); } catch { }
        try { if (_encBusy) _encCancel = true; } catch { }
    }

    // progress of whatever the editor shows: the progress window, else the loading screen
    (float, string) JobPollEditor(float from, float to)
    {
        float f = -1f; string m = null;
        if (_busy != null) { f = _busy.Frac; m = string.IsNullOrEmpty(_busy.Text) ? _busy.Title : $"{_busy.Title}: {_busy.Text}"; }
        else if (_loadLayer != null && _loadLayer.Visible && _loadBar != null) { f = (float)(_loadBar.Value / 100.0); m = $"{_loadLabel?.Text} {_loadSub?.Text}".Trim(); }
        return (f < 0 ? -1f : from + (to - from) * f, m);
    }

    // ---------------------------------------------------------------- files
    static string JobAbs(JobCtx ctx, string p, string baseDir)
    {
        p = p.Trim().Trim('"');
        if (p.StartsWith("~/") || p == "~") p = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), p.Length > 1 ? p[2..] : "");
        return Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(baseDir ?? ctx.BaseDir ?? System.Environment.CurrentDirectory, p));
    }

    /// <summary>A file setting → a local path (base64 decoded into the job's temp folder; step outputs looked up). null when not set.</summary>
    string JobFile(JobCtx ctx, JsonNode v, string what, string[] exts)
    {
        if (v == null) return null;
        string path; byte[] data = null; string name = null;
        if (v is JsonObject o)
        {
            if (o["step"] is JsonNode s)
            {
                if (!ctx.Outputs.TryGetValue(s.ToString(), out path)) throw new JobException(Cli.ExitInput, $"{what}: step '{s}' has no output");
                return path;
            }
            if (o["base64"] is JsonNode b) { data = CommandLinePayload(b.ToString()); name = o["name"]?.ToString(); path = null; }
            else path = o["path"]?.ToString();
        }
        else
        {
            string s = v.ToString();
            if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || s.StartsWith("base64:", StringComparison.OrdinalIgnoreCase)) { data = CommandLinePayload(s); path = null; }
            else path = s;
        }
        if (data != null)
        {
            string ext = exts?.FirstOrDefault() ?? ".bin";
            name = string.IsNullOrWhiteSpace(name) ? what.Replace(' ', '_') + ext : string.Concat(Path.GetFileName(name).Split(Path.GetInvalidFileNameChars()));
            if (exts != null && !exts.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))) name += ext;
            string dir = Path.Combine(ctx.TempDir, "in" + (ctx.Index + 1) + "_" + Random.Shared.Next(1000, 9999));
            Directory.CreateDirectory(dir);
            path = Path.Combine(dir, name);
            File.WriteAllBytes(path, data);
            return path;
        }
        if (string.IsNullOrWhiteSpace(path)) throw new JobException(Cli.ExitInput, $"{what}: no file given");
        path = JobAbs(ctx, path, ctx.BaseDir);
        if (!File.Exists(path)) throw new JobException(Cli.ExitInput, $"{what}: file not found: {path}");
        return path;
    }

    // typed reads of a normalised step (defaults from the field list)
    /// <summary>A number from any JSON value (parsed element, long / int / double node, numeric text).</summary>
    static bool JobNum(JsonNode n, out double d)
    {
        d = 0;
        if (n is not JsonValue v) return false;
        if (v.TryGetValue(out double x)) { d = x; return true; }
        if (v.TryGetValue(out long l)) { d = l; return true; }
        if (v.TryGetValue(out int i)) { d = i; return true; }
        if (v.TryGetValue(out float f)) { d = f; return true; }
        if (v.TryGetValue(out string s) && double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)) { d = x; return true; }
        return false;
    }

    static JsonNode JobVal(JsonObject st, JF[] fields, string key) => st[key] ?? fields.FirstOrDefault(f => f.Key == key)?.Def;
    static string JobStrV(JsonObject st, JF[] f, string key) => JobVal(st, f, key)?.ToString() ?? "";
    static bool JobBoolV(JsonObject st, JF[] f, string key) => JobVal(st, f, key) is JsonValue v && v.TryGetValue(out bool b) && b;
    static double JobNumV(JsonObject st, JF[] f, string key, double def = 0) => JobNum(JobVal(st, f, key), out double d) ? d : def;
    static long JobIntV(JsonObject st, JF[] f, string key, long def = 0) => JobNum(JobVal(st, f, key), out double d) ? (long)Math.Round(d) : def;

    // ---------------------------------------------------------------- map open for a step (editor)
    async Task JobOpenMap(JobCtx ctx, string path, float from, float to)
    {
        path = Path.GetFullPath(path);
        if (_world != null && string.Equals(MapFile, path, StringComparison.OrdinalIgnoreCase) && _undoStack.Count == 0 && !_ldMapDiffers) return;   // already open, unchanged
        WorldData w = null;
        try { w = RustBuild.MapIO.WorldFile.Load(path, out _, out _); } catch (Exception e) { throw new JobException(Cli.ExitInput, $"{Path.GetFileName(path)} is not a readable map: {e.Message}"); }
        if (FindPasswordBlob(w) != null) throw new JobException(Cli.ExitInput, $"{Path.GetFileName(path)} is password-protected; jobs cannot open protected maps");
        w = null;
        ctx.PollSource = () => JobPollEditor(from, to);
        ctx.Report(from, "opening " + Path.GetFileName(path));
        await ReloadMapAsync(path);
        ctx.PollSource = null;
        ctx.Check();
        if (LoadCancelled) throw new OperationCanceledException();
        if (_world == null || !string.Equals(MapFile, path, StringComparison.OrdinalIgnoreCase)) throw new JobException(Cli.ExitFailed, $"the map {Path.GetFileName(path)} did not open (see the log)");
    }

    /// <summary>Waits (frames) until done() while reporting the editor's progress; cancel stops the wait.</summary>
    async Task JobWait(JobCtx ctx, Func<bool> done, Func<(float, string)> poll)
    {
        ctx.PollSource = poll;
        try
        {
            while (!done())
            {
                if (ctx.Cancelled) throw new OperationCanceledException();
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
        }
        finally { ctx.PollSource = null; }
    }
}
