extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// gen39: running generator steps again on a map that already has their output (Rerun Generation Steps, Set Up the
// Terrain, and the second half of New Procedural Map all go through RunProcManagerAsync) — the same rules everywhere:
//   • path layouts (rivers, roads / trails, rails, power lines) and the objects along those paths: when the map already
//     has paths of that kind the step is skipped and the paths are kept (their carving, water, topology and textures are
//     in the ground: a second layout would cross and double them);
//   • rocks, cliffs and decor (one generator folder per step): the earlier prefabs of that folder are removed first and
//     the step places them again, so there is one set; when another step shares the folder and is not ticked, the step
//     is skipped instead;
//   • train tunnels / underwater labs already on the map: skipped.
// Terrain, texture, topology and monument steps run as before (monuments keep their distance from the ones there).
// The Rerun window marks the steps whose output is already on the map; the confirmation lists what will happen.
public partial class Main
{
    const string RerunStepsAuto = "assets/bundled/prefabs/autospawn/";

    static string RerunStepsPathKind(string type) => type switch
    {
        "GenerateRiverLayout" or "PlaceRiverObjects" => "River",
        "GenerateRoadRing" or "GenerateRoadLayout" or "PlaceRoadObjects" or "PlaceMonumentsRoadside" or "PlaceWaterTreatmentPipes" => "Road",
        "GenerateRailRing" or "GenerateRailLayout" or "GenerateRailBranching" or "GenerateRailSiding" => "Rail",
        "GeneratePowerlineLayout" or "PlacePowerlineObjects" => "Powerline",
        _ => null
    };
    static string RerunStepsFolder(WGen.PipelineEntry e) =>
        (e.Type.StartsWith("PlaceCliffs") || e.Type.StartsWith("PlaceDecor") || e.Type == "PlaceJungleVines") && e.Parameters.TryGetValue("ResourceFolder", out var o) && o is string f && f.Length > 0 ? f.Trim('/') : null;

    int RerunStepsPaths(string kind) => _world?.paths?.Count(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith(kind, System.StringComparison.OrdinalIgnoreCase)) ?? 0;
    List<Inst> RerunStepsFolderInsts(string folder) { string pre = RerunStepsAuto + folder + "/"; return instances.Where(i => InstAlive(i) && (InstPath(i) ?? "").StartsWith(pre, System.StringComparison.OrdinalIgnoreCase)).ToList(); }
    bool RerunStepsHas(string part) => instances.Any(i => InstAlive(i) && (InstPath(i) ?? "").Contains(part, System.StringComparison.OrdinalIgnoreCase));

    // (what is on the map, what a rerun does): null = nothing of this step on the map
    (string have, string action)? GeneratorRampsRocksStepState(int i, ICollection<int> ticked)
    {
        if (_world == null || _heightRaw == null) return null;
        List<WGen.PipelineEntry> pipe; try { pipe = SbsPipe; } catch { return null; }
        if (i < 0 || i >= pipe.Count) return null;
        var e = pipe[i];
        if (RoadEndsRiverStep(e.Type, pipe, ticked, out var p51)) return p51;   // RoadEnds.cs: no second river carve / paint over later roads and rails
        string kind = RerunStepsPathKind(e.Type);
        if (kind != null) { int n = RerunStepsPaths(kind); return n > 0 ? ($"{n} {kind.ToLowerInvariant()} path(s)", "skipped, kept") : null; }
        if (e.Type == "GenerateDungeonGrid") return RerunStepsHas(RerunStepsAuto + "tunnel") ? ("train tunnels", "skipped, kept") : null;
        if (e.Type == "GenerateDungeonBase") return RerunStepsHas("underwater-lab") ? ("underwater labs", "skipped, kept") : null;
        string f = RerunStepsFolder(e);
        if (f == null) return null;
        int c = RerunStepsFolderInsts(f).Count;
        if (c == 0) return null;
        bool all = Enumerable.Range(0, pipe.Count).Where(k => RerunStepsFolder(pipe[k]) == f && WGen.WorldGenerator.ComponentTypes.ContainsKey(pipe[k].Type)).All(k => ticked == null || ticked.Contains(k));
        return ($"{c} {f.Split('/').Last().Replace('_', ' ')} prefab(s)", all ? "replaced" : "skipped (another step uses the same prefabs and is not ticked)");
    }

    string RerunStepsStepMark(int i) { var s = GeneratorRampsRocksStepState(i, null); return s == null ? "" : $"  — on this map: {s.Value.have}"; }   // Hook (ProcManager step rows)

    // confirmation text for Rerun Generation Steps
    string RerunStepsRerunWarning(List<int> steps)
    {
        List<WGen.PipelineEntry> pipe; try { pipe = SbsPipe; } catch { return ""; }
        var rows = steps.Select(i => (i, s: GeneratorRampsRocksStepState(i, steps))).Where(t => t.s != null).Select(t => $"{t.i}. {pipe[t.i].Description}: {t.s.Value.have} already on the map, {t.s.Value.action}").ToList();
        return rows.Count == 0 ? "" : "\n\nSteps that already ran on this map:\n" + string.Join("\n", rows.Take(14)) + (rows.Count > 14 ? $"\n… and {rows.Count - 14} more" : "");
    }

    public string RerunStepsRerunNote = ""; bool _rerunStepsRules;
    // Hook (RunProcManagerAsync, before the job is made): skips / clears per the rules; returns the steps to run
    List<int> RerunStepsRerunRules(List<int> order)
    {
        RerunStepsRerunNote = "";
        List<WGen.PipelineEntry> pipe; try { pipe = SbsPipe; } catch { return order; }
        var run = new List<int>(); var skipped = new List<string>(); var cleared = new List<Inst>(); var replaced = new List<string>();
        var states = order.ToDictionary(i => i, i => GeneratorRampsRocksStepState(i, order));   // all decided on the map as it is before the run
        var doneFolders = new HashSet<string>();
        foreach (int i in order)
        {
            var st = states[i];
            if (st == null) { run.Add(i); continue; }
            if (st.Value.action.StartsWith("skipped")) { skipped.Add($"{pipe[i].Description} ({st.Value.have} kept)"); continue; }
            string f = RerunStepsFolder(pipe[i]);
            if (f != null && doneFolders.Add(f)) { cleared.AddRange(RerunStepsFolderInsts(f)); replaced.Add(pipe[i].Description); }
            run.Add(i);
        }
        if (cleared.Count > 0) { _selection.Clear(); _selection.AddRange(cleared); _pmRemoved.Clear(); PmNoteRemoved(cleared); DeleteSelected(); _selection.Clear(); }
        var parts = new List<string>();
        if (skipped.Count > 0) parts.Add("already on the map, not run again: " + string.Join(", ", skipped));
        if (cleared.Count > 0) parts.Add($"{cleared.Count} earlier rock / cliff / decor prefab(s) removed and placed again ({string.Join(", ", replaced)})");
        RerunStepsRerunNote = string.Join("; ", parts);
        if (RerunStepsRerunNote.Length > 0) GD.Print("[rerun] rerun: " + RerunStepsRerunNote);
        return run;
    }
}
