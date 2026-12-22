using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using RustBuild.Core;
using RustBuild.Save;

namespace RustBuild;

// Server save (.sav) job types. "sav-regen" = Server Save ▸ Regenerate World without the window: the user's Rust dedicated
// server makes a first start of the edited map (SaveRegenRun.cs: temporary identity, RCON save + quit; or a first-start
// .sav made elsewhere), then SaveRegen.Merge keeps everything players made and takes the fresh world. Runs headless:
// only the prefab string pool is loaded (no editor), the server itself needs its own RAM.
public partial class Main
{
    partial void JobMoreDefs(List<JobDef> defs)
    {
        defs.Add(JobSavRegenDef());
        JobSavWipeAdd(defs);
    }
    partial void JobSavWipeAdd(List<JobDef> defs);

    // the game's prefab id → path table without booting the editor (bundle index + cached / regenerated string pool)
    void JobEnsurePool(JobCtx ctx)
    {
        if (pool != null && pool.Count > 0) return;
        ctx.Report(-1, "reading the Rust client's prefab list");
        if (ClientLayout.IsFerrite(ClientRoot))
        {
            // Ferrite install (data\content\*.fpack): the packs' StringPool table is the same id space as the Unity pool
            if (!FerriteReady && !FerriteOpenStore()) throw new JobException(Cli.ExitInput, "the Ferrite client's content packs (data\\content\\*.fpack) could not be read (check the client folder)");
            pool = FerriteLoadPool();
        }
        else
        {
            if (bundles.FileCount == 0) bundles.LoadBundleDirectory(ClientLayout.ContentDir(ClientRoot));
            pool = LoadOrGenerateStringPool();
        }
        if (pool == null || pool.Count == 0) throw new JobException(Cli.ExitInput, "the Rust client's prefab list could not be read (check the client folder)");
    }

    JobDef JobSavRegenDef()
    {
        var fields = new JF[]
        {
            JFile("sav", "Server save (.sav)", new[] { ".sav" }, "The running server's save: everything players made is kept from it.", "Files", required: true),
            JFile("map", "Edited map (.map)", new[] { ".map" }, "The map the server will run; the dedicated server makes a first start of it. Not needed with first_start.", "Files"),
            JFile("first_start", "First-start save (.sav)", new[] { ".sav" }, "A save a server wrote on a FIRST start of the edited map (no players in it). Given = the server is not run.", "Files"),
            JStr("server", "Rust dedicated server folder", "", "The folder with RustDedicated(.exe); empty = Preferences ▸ Folders, else a Steam Rust Dedicated Server install.", "Server"),
            JInt("timeout_minutes", "Give up after (minutes)", 90, 5, 600, "A big map's first start can take long on a slow PC.", "Server"),
            JBool("keep_wipe_id", "Keep the wipe id", true, "Header (wipe id, discovered livestock) from the original save, else the fresh one.", "Keep"),
            JBool("keep_unspawned_vehicles", "Keep bought / crafted vehicles", true, "Unowned vehicles of kinds the world never spawns (minicopters, subs…).", "Keep"),
            JBool("keep_all_vehicles", "Keep every vehicle", false, "Also unowned vehicles the world spawns (roadside cars, boats, horses).", "Keep"),
            JStr("keep_ids", "Also keep these entity ids", "", "Comma-separated entity ids of the original save to keep (with their children).", "Keep"),
            JStr("min_new_id", "New ids above", "", "New entity ids start above this too (e.g. the highest entity id in the server's sv.files database).", "Keep"),
            JBool("allow_problems", "Write even when the check finds problems", false, "The merged save is checked (ids, parents, counts); problems stop the job unless this is on.", "Keep"),
        };
        return new JobDef
        {
            Type = "sav-regen", Title = "Regenerate a server save", OutExt = ".sav", Fields = fields, Need = _ => JobNeedNone,
            Desc = "Rebuilds the world of a server save for an edited map (monument parts, spawns, world vehicles) while keeping every player base, sleeper, team and owned vehicle; writes a .sav.",
            Run = JobSavRegenRun,
            Check = (m, st) => st["map"] == null && st["first_start"] == null ? "give \"map\" (the server makes a first start of it) or \"first_start\"" : null,
            Sample = new JsonObject { ["type"] = "sav-regen", ["sav"] = "proceduralmap.3500.123.287.sav", ["map"] = "edited.map", ["output"] = "regen.sav" },
        };
    }

    async Task<JobResult> JobSavRegenRun(JobCtx ctx, JsonObject st, string outPath)
    {
        var f = JobDefOf("sav-regen").Fields;
        string savPath = JobFile(ctx, st["sav"], "sav", new[] { ".sav" });
        JobEnsurePool(ctx);
        ctx.Report(0.02f, "reading " + Path.GetFileName(savPath));
        SavFile orig;
        try { orig = await Task.Run(() => SavFile.Load(savPath)); } catch (Exception e) { throw new JobException(Cli.ExitInput, $"{Path.GetFileName(savPath)} is not a readable server save: {e.Message}"); }
        orig.PrefabPath = id => pool?.TryGet(id);
        orig.Classify();
        var res = new JobResult();
        string freshPath;
        if (st["first_start"] != null) freshPath = JobFile(ctx, st["first_start"], "first_start", new[] { ".sav" });
        else
        {
            string map = JobFile(ctx, st["map"], "map", new[] { ".map" });
            string srv = JobStrV(st, f, "server");
            string root = srv.Length > 0 ? JobAbs(ctx, srv, ctx.BaseDir) : RegenServerRoot();
            if (root == null || RegenServerExe(root) == null) throw new JobException(Cli.ExitInput, srv.Length > 0 ? $"no RustDedicated in {root}" : "no Rust dedicated server folder: set \"server\" or Preferences ▸ Folders");
            RegenTimeoutMin = (int)JobIntV(st, f, "timeout_minutes", 90);
            RegenRun run;
            try { run = RegenPrepare(root, map); } catch (Exception e) { throw new JobException(Cli.ExitFailed, "could not prepare the server run: " + e.Message); }
            ctx.Log($"first start of {Path.GetFileName(map)} on the dedicated server in {root}");
            var t = new System.Threading.Thread(() => RegenServerThread(run)) { IsBackground = true, Name = "regen-server" };
            t.Start();
            try
            {
                await JobWait(ctx, () => run.Done, () => { string ph; float p; lock (run.Lock) { ph = run.Phase; p = run.Progress; } return (0.05f + 0.8f * p, ph + (run.RamNow > 0 ? $" (server memory {run.RamNow / 1073741824.0:F1} GB)" : "")); });
            }
            catch (OperationCanceledException)
            {
                run.Cancel = true;
                while (!run.Done) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);   // the server is stopped and its identity folder deleted
                throw;
            }
            if (run.Error != null) throw new JobException(Cli.ExitFailed, "first start: " + run.Error);
            freshPath = run.FreshCopy;
            res.Info["server_seconds"] = Math.Round(run.Clock.Elapsed.TotalSeconds, 1); res.Info["server_ram_peak_gb"] = Math.Round(run.RamPeak / 1073741824.0, 1);
            ctx.Log($"first start done in {run.Clock.Elapsed.TotalSeconds:F0} s ({run.SavedEnts:N0} entities)");
        }
        ctx.Report(0.87f, "merging the saves");
        var fresh = SavFile.Load(freshPath);
        fresh.PrefabPath = id => pool?.TryGet(id);
        fresh.Classify();
        if (fresh.Entities.Any(e => e.Ownership == SaveOwnership.Player && e.Category == SaveCategory.Player))
            throw new JobException(Cli.ExitInput, "the first-start save has players in it: it is not a first start");
        var o = new SaveRegenOptions { KeepWipeId = JobBoolV(st, f, "keep_wipe_id"), KeepUnspawnedVehicles = JobBoolV(st, f, "keep_unspawned_vehicles"), KeepAllVehicles = JobBoolV(st, f, "keep_all_vehicles") };
        foreach (var s in JobStrV(st, f, "keep_ids").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (ulong.TryParse(s, out ulong u)) o.KeepUids.Add(u); else throw new JobException(Cli.ExitBadJob, $"keep_ids: '{s}' is not an entity id");
        if (JobStrV(st, f, "min_new_id") is string mn && mn.Length > 0) { if (ulong.TryParse(mn, out ulong m)) o.MinNewUid = m; else throw new JobException(Cli.ExitBadJob, "min_new_id: not a number"); }
        var r = await Task.Run(() => SaveRegen.Merge(orig, fresh, o));
        ctx.Check();
        ctx.Report(0.95f, "checking the result");
        var merged = SavFile.Parse(r.Bytes);
        var bad = SaveRegen.Validate(merged, orig, fresh, r);
        foreach (var b in bad) ctx.Log("check: " + b, "warning");
        if (bad.Count > 0 && !JobBoolV(st, f, "allow_problems")) throw new JobException(Cli.ExitFailed, "the merged save failed its check: " + string.Join("; ", bad.Take(5)));
        outPath ??= Path.Combine(ctx.OutDir, Path.GetFileNameWithoutExtension(savPath) + ".regen.sav");
        if (string.Equals(Path.GetFullPath(outPath), Path.GetFullPath(savPath), StringComparison.OrdinalIgnoreCase)) throw new JobException(Cli.ExitInput, "the output would overwrite the original save");
        File.WriteAllBytes(outPath + ".tmp", r.Bytes);
        File.Move(outPath + ".tmp", outPath, true);
        res.Path = outPath;
        res.Info["kept"] = r.KeptTotal; res.Info["dropped"] = r.DroppedTotal; res.Info["added"] = r.AddedTotal; res.Info["entities"] = r.KeptTotal + r.AddedTotal;
        res.Info["save_version"] = r.Version; res.Info["wipe_id"] = r.WipeId ?? ""; res.Info["unparented"] = r.Unparented.Count;
        if (bad.Count > 0) res.Info["problems"] = new JsonArray(bad.Select(b => (JsonNode)b).ToArray());
        ctx.Log($"kept {r.KeptTotal:N0}, dropped {r.DroppedTotal:N0}, added {r.AddedTotal:N0}");
        return res;
    }
}
