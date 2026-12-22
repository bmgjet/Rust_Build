using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using RustBuild.Save;

namespace RustBuild;

// Job type "sav-wipe": File ▸ Server Save ▸ Wipe / Reset without the window — every SaveWipeOptions setting (generated from
// SaveWipeOptions.Describe, keys = the option names as in the Wipe window's settings files), a preset or a settings file to
// start from, the map for "Leave monuments alone", preview only (dry_run) and the report as JSON. Runs headless.
public partial class Main
{
    static JF[] _jobWipeFields;
    static JF[] JobWipeOptionFields()
    {
        if (_jobWipeFields != null) return _jobWipeFields;
        var d = new SaveWipeOptions();
        var l = new List<JF>();
        foreach (var i in SaveWipeOptions.Describe())
        {
            if (i.Name == nameof(SaveWipeOptions.Preset)) continue;
            double? min = float.IsNaN(i.Min) ? null : i.Min, max = float.IsNaN(i.Max) ? null : i.Max;
            object def = i.Prop.GetValue(d);
            JF f;
            if (i.Type == typeof(bool)) f = JBool(i.Name, i.Label, (bool)def);
            else if (i.Type == typeof(int)) f = JInt(i.Name, i.Label, (int)def, min, max);
            else if (i.Type == typeof(float)) f = JNum(i.Name, i.Label, (float)def, min, max, 1, unbounded: min == null);
            else if (i.Type.IsEnum) f = JEnum(i.Name, i.Label, def.ToString(), Enum.GetNames(i.Type));
            else if (i.Type == typeof(List<string>)) f = new JF { Key = i.Name, Label = i.Label, Kind = JK.StrArr, Enum = i.Choices, Def = new JsonArray() };
            else if (i.Type == typeof(List<ulong>)) f = new JF { Key = i.Name, Label = i.Label, Kind = JK.StrArr, Def = new JsonArray() };
            else if (i.Type == typeof(List<WipeZone>))
                f = new JF { Key = i.Name, Label = i.Label, Kind = JK.ObjArr, Sub = new[]
                {
                    JStr("Name", "Name", ""), JEnum("Shape", "Shape", "Circle", Enum.GetNames(typeof(WipeZoneShape))),
                    JNum("X", "X (east)", 0, -8000, 8000, 1, unbounded: true), JNum("Z", "Z (north)", 0, -8000, 8000, 1, unbounded: true),
                    JNum("Radius", "Radius (circle)", 100, 1, 8000, 1, unbounded: true), JNum("SizeX", "Width (rectangle)", 200, 1, 16000, 1, unbounded: true), JNum("SizeZ", "Depth (rectangle)", 200, 1, 16000, 1, unbounded: true),
                } };
            else f = JStr(i.Name, i.Label, def?.ToString() ?? "");
            f.Tip = i.Help; f.Group = i.Group;
            l.Add(f);
        }
        return _jobWipeFields = l.ToArray();
    }

    partial void JobSavWipeAdd(List<JobDef> defs)
    {
        var fields = new JF[]
        {
            JFile("sav", "Server save (.sav)", new[] { ".sav" }, "The save to wipe / reset (it is never changed: the result is a new file).", "Files", required: true),
            JEnum("preset", "Start from preset", "Custom", SaveWipeOptions.PresetNames, string.Join(" ", SaveWipeOptions.PresetNames.Select((n, k) => $"{n}: {(k < SaveWipeOptions.PresetHelp.Length ? SaveWipeOptions.PresetHelp[k] : "")}")), "Settings"),
            JFile("settings_file", "Start from a settings file (.json)", new[] { ".json" }, "Wipe settings saved by File ▸ Server Save ▸ Wipe / Reset (overrides the preset).", "Settings"),
            new JF { Key = "options", Label = "Wipe settings", Kind = JK.Map, Sub = JobWipeOptionFields(), Group = "Settings", Tip = "Any setting of the Wipe / Reset window by its name; missing ones keep the preset's / file's value." },
            JFile("map", "Map (.map)", new[] { ".map" }, "The server's map: needed for ProtectMonuments (Leave monuments alone).", "Files"),
            JBool("dry_run", "Preview only", false, "Work out what would change without writing a .sav; the output is the report (.json).", "Output"),
            JStr("report", "Report file", "", "Also write the full report (every entity and item touched) as JSON to this path.", "Output"),
        };
        defs.Add(new JobDef
        {
            Type = "sav-wipe", Title = "Wipe / reset a server save", OutExt = ".sav", Fields = fields, Need = _ => JobNeedNone,
            Desc = "Wipes or resets a server save with every option of Server Save ▸ Wipe / Reset (explosives, guns, ammo, boxes, sleeping bags, inventories, blueprints, decay, deployables, tool cupboards, vehicles, zones…); writes a new .sav.",
            Run = JobSavWipeRun,
            Check = (m, st) =>
            {
                if (st["options"] is not JsonObject o) return null;
                try { var probs = SaveWipeOptions.FromJson(o.ToJsonString()).Validate().Where(p => !p.StartsWith("Area is limited")).ToList(); return probs.Count > 0 ? string.Join("; ", probs) : null; }
                catch (Exception e) { return "options: " + e.Message; }
            },
            Sample = new JsonObject { ["type"] = "sav-wipe", ["sav"] = "proceduralmap.3500.123.289.sav", ["preset"] = "Gun wipe", ["options"] = new JsonObject { ["RemoveExplosives"] = true }, ["output"] = "wiped.sav" },
        });
    }

    async Task<JobResult> JobSavWipeRun(JobCtx ctx, JsonObject st, string outPath)
    {
        var f = JobDefOf("sav-wipe").Fields;
        string savPath = JobFile(ctx, st["sav"], "sav", new[] { ".sav" });
        JobEnsurePool(ctx);
        SaveWipeOptions o;
        if (st["settings_file"] != null)
        {
            string sf = JobFile(ctx, st["settings_file"], "settings_file", new[] { ".json" });
            try { o = SaveWipeOptions.FromJson(File.ReadAllText(sf)); } catch (Exception e) { throw new JobException(Cli.ExitInput, $"{Path.GetFileName(sf)}: {e.Message}"); }
        }
        else o = SaveWipeOptions.FromPreset(JobStrV(st, f, "preset"));
        if (st["options"] is JsonObject opt)
        {
            var merged = JsonNode.Parse(o.ToJson()) as JsonObject;
            foreach (var kv in opt) merged[kv.Key] = kv.Key == nameof(SaveWipeOptions.KeepSteamIds) && kv.Value is JsonArray ids ? new JsonArray(ids.Select(x => (JsonNode)ulong.Parse(x.ToString())).ToArray()) : kv.Value?.DeepClone();
            try { o = SaveWipeOptions.FromJson(merged.ToJsonString()); } catch (Exception e) { throw new JobException(Cli.ExitBadJob, "options: " + e.Message); }
        }
        var probs = o.Validate();
        if (probs.Count > 0) throw new JobException(Cli.ExitBadJob, string.Join("; ", probs));
        var wctx = new SaveWipeContext();
        if (o.ProtectMonuments)
        {
            if (st["map"] == null) throw new JobException(Cli.ExitInput, "ProtectMonuments needs the server's map (\"map\")");
            string map = JobFile(ctx, st["map"], "map", new[] { ".map" });
            RustBuild.MapIO.WorldData w;
            try { w = RustBuild.MapIO.WorldFile.Load(map, out _, out _); } catch (Exception e) { throw new JobException(Cli.ExitInput, $"{Path.GetFileName(map)} is not a readable map: {e.Message}"); }
            wctx.MonumentZones = SaveWipe.MonumentZonesFromPrefabs(w.prefabs.Select(p => (pool.TryGet(p.id), p.position.x, p.position.z, Math.Max(p.scale.x, p.scale.z))));
            ctx.Log($"{wctx.MonumentZones.Count} monuments protected");
        }
        bool dry = JobBoolV(st, f, "dry_run");
        if (dry) outPath ??= Path.Combine(ctx.OutDir, Path.GetFileNameWithoutExtension(savPath) + ".wipe-preview.json");
        else outPath ??= SaveWipe.DefaultOutputPath(Path.Combine(ctx.OutDir, Path.GetFileName(savPath)));
        if (string.Equals(Path.GetFullPath(outPath), Path.GetFullPath(savPath), StringComparison.OrdinalIgnoreCase)) throw new JobException(Cli.ExitInput, "the output would overwrite the original save");
        string tmp = dry ? null : outPath + ".tmp";
        SaveWipeReport rep;
        try { rep = await Task.Run(() => SaveWipe.RunFile(savPath, tmp ?? "", o, id => pool.TryGet(id), wctx, new SyncProgress(ctx), ctx.Ct, dry)); }
        catch (OperationCanceledException) { if (tmp != null) try { File.Delete(tmp); } catch { } throw; }
        catch (Exception e) { if (tmp != null) try { File.Delete(tmp); } catch { } throw new JobException(Cli.ExitInput, $"{Path.GetFileName(savPath)}: {e.Message}"); }
        ctx.Check();
        if (rep.Cancelled) throw new OperationCanceledException();
        if (dry) File.WriteAllText(outPath, rep.ToJson());
        else File.Move(tmp, outPath, true);
        string reportPath = JobStrV(st, f, "report");
        if (reportPath.Length > 0) { reportPath = JobAbs(ctx, reportPath, ctx.OutDir); Directory.CreateDirectory(Path.GetDirectoryName(reportPath)); File.WriteAllText(reportPath, rep.ToJson()); }
        foreach (var w in rep.Warnings) ctx.Log(w, "warning");
        ctx.Log(rep.Summary());
        var r = new JobResult { Path = outPath };
        r.Info["preset"] = o.Preset; r.Info["dry_run"] = dry; r.Info["entities_before"] = rep.EntitiesBefore; r.Info["entities_after"] = rep.EntitiesAfter;
        r.Info["removed_entities"] = rep.RemovedEntities; r.Info["removed_item_stacks"] = rep.RemovedItems; r.Info["changed"] = rep.ChangedEntities;
        r.Info["rules"] = new JsonArray(SaveWipe.Rules(o).Select(x => (JsonNode)x).ToArray());
        if (reportPath.Length > 0) r.Info["report"] = reportPath;
        return r;
    }

    // progress straight from the worker (Progress<T> would post to the main thread, which is busy awaiting)
    sealed class SyncProgress : IProgress<SaveWipeProgress>
    {
        readonly JobCtx _c; public SyncProgress(JobCtx c) { _c = c; }
        public void Report(SaveWipeProgress p) => _c.Report((float)p.Fraction, p.Stage);
    }
}
