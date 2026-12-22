using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using RustBuild.Core;

namespace RustBuild;

// Command-line mode for bots (CliBoot.cs decides it before anything prints):
//   RustBuildEditor.exe --headless -- --job job.json      (Linux: ./RustBuild.x86_64 --headless -- --job job.json)
// --job <file|->, --job-base64 <text>, --validate <file|->, --schema [type], --sample [type], --version, --help;
// options --client <folder>, --out-dir <folder>, --cancel-file <file>, --progress-ms <n>. stdout = JSON lines only
// (start / step / progress / log / done / error), exit codes 0 ok, 2 bad job, 3 input error, 4 failed, 5 cancelled.
// Jobs that only need the generator run without booting the editor; jobs that open maps boot it (headless works);
// demo-mp4 needs a window — started with --headless the process reopens itself with a small window and relays its lines.
public partial class Main
{
    bool _cliBooted; string _cliBootError;
    static string CliClientOverride;   // --client / job "client": ResolveClientRoot uses it first

    // Main._Ready hook: true = command-line mode took over (the editor UI is not built unless a job needs it)
    bool CliStart()
    {
        if (!Cli.Active) return false;
        try
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) => WriteCrashLog("UnhandledException (cli)", e.ExceptionObject as Exception);
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) => { WriteCrashLog("UnobservedTaskException (cli)", e.Exception); e.SetObserved(); };
            string log = null;
            try { log = GetNodeOrNull("/root/BootLogger")?.Get("LogPath").AsString(); } catch { }
            if (string.IsNullOrEmpty(log)) log = Path.Combine(ExeDir, "rustbuild.log");
            OS.AddLogger(new FileLogger(log));
            LogFilePath = log;
            GD.Print($"[cli] === RustBuild command line {DateTime.Now:yyyy-MM-dd HH:mm:ss} | args: {string.Join(" ", Cli.Args)} | display={DisplayServer.GetName()} ===");
        }
        catch { }
        PlatformInit();
        Engine.MaxFps = 120;   // headless would spin a core between frames
        _ = CliMainAsync();
        return true;
    }

    async Task CliMainAsync()
    {
        int code;
        try { code = await CliRun(); }
        catch (JobException e) { CliError(e.Code, e.Message); code = e.Code; }
        catch (Exception e) { GD.PrintErr("[cli] " + e); CliError(Cli.ExitFailed, e.GetBaseException().Message); code = Cli.ExitFailed; }
        GD.Print($"[cli] exit {code}");
        try { if (LogFilePath != null) File.AppendAllText(LogFilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] process exit (command line, code {code})\n"); } catch { }
        Cli.HardExit(code);
    }

    static void CliError(int code, string msg, IEnumerable<string> errors = null)
    {
        var o = new JsonObject { ["event"] = "error", ["code"] = code, ["msg"] = msg };
        if (errors != null) o["errors"] = new JsonArray(errors.Select(e => (JsonNode)e).ToArray());
        Cli.Emit(o);
    }

    static string CliOpt(string name)
    {
        var a = Cli.Args;
        int i = a.IndexOf(name);
        if (i < 0 || i + 1 >= a.Count) return null;
        string v = a[i + 1];
        return v.StartsWith("--") ? null : v;
    }
    static bool CliHas(string name) => Cli.Args.Contains(name) || (name == "--help" && Cli.Args.Contains("-h"));

    async Task<int> CliRun()
    {
        if (CliHas("--help")) { Cli.WriteText(CliHelp()); return Cli.ExitOk; }
        if (CliHas("--version"))
        {
            Cli.Emit(new JsonObject { ["event"] = "version", ["app"] = "Rust Build", ["version"] = AppVersion, ["job_format"] = JobFormat, ["job_types"] = new JsonArray(JobDefs.Select(d => (JsonNode)d.Type).ToArray()), ["os"] = OS.GetName() });
            return Cli.ExitOk;
        }
        if (CliHas("--schema"))
        {
            string t = CliOpt("--schema");
            var s = JobSchema(t);
            if (s == null) { CliError(Cli.ExitBadJob, $"unknown job type '{t}' (types: {string.Join(", ", JobDefs.Select(d => d.Type))})"); return Cli.ExitBadJob; }
            Cli.WriteText(s.ToJsonString(JobPretty) + "\n");
            return Cli.ExitOk;
        }
        if (CliHas("--sample"))
        {
            string t = CliOpt("--sample");
            var s = JobSample(t);
            if (s == null) { CliError(Cli.ExitBadJob, $"unknown job type '{t}'"); return Cli.ExitBadJob; }
            Cli.WriteText(s.ToJsonString(JobPretty) + "\n");
            return Cli.ExitOk;
        }
        if (CliOpt("--progress-ms") is string pm && int.TryParse(pm, out int pmi)) _cliInterval = Math.Clamp(pmi, 0, 60000);
        Cli.CancelFile = CliOpt("--cancel-file") is string cf ? Path.GetFullPath(cf) : null;
        bool validateOnly = CliHas("--validate");
        string src = validateOnly ? CliOpt("--validate") : CliOpt("--job");
        string text, baseDir = CliOpt("--base-dir") ?? System.Environment.CurrentDirectory;
        if (CliHas("--job-base64") && !validateOnly)
        {
            var b = CommandLinePayload(CliOpt("--job-base64") ?? "");
            if (b == null) { CliError(Cli.ExitBadJob, "--job-base64: not valid base64"); return Cli.ExitBadJob; }
            text = Encoding.UTF8.GetString(b);
        }
        else if (src == "-") { using var r = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8); text = await r.ReadToEndAsync(); }
        else if (src != null)
        {
            string p = Path.GetFullPath(src);
            if (!File.Exists(p)) { CliError(Cli.ExitInput, "job file not found: " + p); return Cli.ExitInput; }
            text = File.ReadAllText(p);
            if (CliOpt("--base-dir") == null) baseDir = Path.GetDirectoryName(p);
        }
        else { CliError(Cli.ExitBadJob, (validateOnly ? "--validate" : "--job") + " needs a file (or - for stdin). See --help."); return Cli.ExitBadJob; }

        var errs = new List<string>();
        var root = JobParseText(text, errs);
        var spec = root == null ? null : JobValidate(root, errs);
        if (spec == null) { CliError(Cli.ExitBadJob, errs.FirstOrDefault() ?? "bad job", errs); return Cli.ExitBadJob; }
        int need = JobNeedOf(spec);
        if (validateOnly)
        {
            Cli.Emit(new JsonObject { ["event"] = "valid", ["ok"] = true, ["job"] = spec.Name, ["steps"] = spec.Steps.Count, ["types"] = new JsonArray(spec.Defs.Select(d => (JsonNode)d.Type).ToArray()), ["needs"] = JobNeedNames[need] });
            return Cli.ExitOk;
        }
        spec.BaseDir = baseDir;
        string outDir = CliOpt("--out-dir") is string od ? Path.GetFullPath(od) : spec.OutDir is string jod && jod.Length > 0 ? Path.GetFullPath(Path.IsPathRooted(jod) ? jod : Path.Combine(baseDir, jod)) : baseDir;
        Cli.Emit(new JsonObject { ["event"] = "start", ["job"] = spec.Name, ["steps"] = spec.Steps.Count, ["types"] = new JsonArray(spec.Defs.Select(d => (JsonNode)d.Type).ToArray()), ["needs"] = JobNeedNames[need], ["app"] = "Rust Build", ["version"] = AppVersion, ["pid"] = System.Environment.ProcessId });
        bool headless = DisplayServer.GetName() == "headless";
        if (need >= JobNeedRender && headless)
        {
            if (Cli.Args.Contains("--cli-child")) { CliError(Cli.ExitFailed, "no window could be opened for demo-mp4"); return Cli.ExitFailed; }
            return await CliRelaunchWindowed(text, baseDir, outDir);
        }
        var win = GetWindow();
        if (!headless && win != null)
        {
            win.Title = $"Rust Build {AppVersion} — running {spec.Name}";
            if (need >= JobNeedRender) { win.Mode = Window.ModeEnum.Windowed; win.Size = new Vector2I(960, 540); }
            else win.Mode = Window.ModeEnum.Minimized;
        }
        string client = CliOpt("--client") ?? spec.Client;
        if (!string.IsNullOrWhiteSpace(client))
        {
            client = Path.GetFullPath(client.Trim().Trim('"'));
            if (!ClientLayout.IsClientRoot(client)) { CliError(Cli.ExitInput, $"--client: {ClientLayout.MissingHint} in {client}"); return Cli.ExitInput; }
            CliClientOverride = client;
        }
        if (need >= JobNeedEditor)
        {
            Cli.Emit(new JsonObject { ["event"] = "progress", ["job"] = spec.Name, ["step"] = 0, ["steps"] = spec.Steps.Count, ["type"] = "boot", ["pct"] = 0.0, ["step_pct"] = 0.0, ["msg"] = "starting the editor (loading the Rust client's bundles)" });
            await ReadyInner();
            if (_cliBootError != null) { CliError(_cliBootError.Contains("client folder") ? Cli.ExitInput : Cli.ExitFailed, _cliBootError); return _cliBootError.Contains("client folder") ? Cli.ExitInput : Cli.ExitFailed; }
            if (pool == null || _world == null) { CliError(Cli.ExitFailed, "the editor did not start (see rustbuild.log)"); return Cli.ExitFailed; }
            _cliBooted = true;
        }
        else
        {
            SetProcess(false); SetPhysicsProcess(false);
            LoadPrefs();
            if (!ResolveClientRoot(out string reason)) { CliError(Cli.ExitInput, $"Rust client folder not found ({reason}); pass --client <folder>"); return Cli.ExitInput; }
            RustNative.ClientRoot = ClientRoot;
        }
        var ctx = new JobCtx { BaseDir = baseDir, OutDir = outDir, Sink = Cli.Emit, IntervalMs = _cliInterval };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (code, msg, outs) = await JobRunAll(spec, ctx);
        if (code == Cli.ExitOk) Cli.Emit(new JsonObject { ["event"] = "done", ["ok"] = true, ["job"] = spec.Name, ["outputs"] = outs, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1) });
        else Cli.Emit(new JsonObject { ["event"] = "error", ["code"] = code, ["msg"] = msg, ["job"] = spec.Name, ["step"] = ctx.Index + 1, ["type"] = ctx.StepType, ["outputs"] = outs, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1) });
        return code;
    }
    int _cliInterval = 250;

    // demo-mp4 started with --headless: the same program again with a window; its JSON lines are passed through.
    async Task<int> CliRelaunchWindowed(string jobText, string baseDir, string outDir)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"rustbuild_cli_{System.Environment.ProcessId}_{Random.Shared.Next(1000, 9999)}");
        Directory.CreateDirectory(tmp);
        string jobFile = Path.Combine(tmp, "job.json"), cancelFile = Path.Combine(tmp, "cancel");
        File.WriteAllText(jobFile, jobText);
        var engine = new List<string>();
        // engine options the engine consumed (e.g. --rendering-driver) are only in the process's own command line
        var all = System.Environment.GetCommandLineArgs().Skip(1).TakeWhile(x => x != "--" && x != "++").ToArray();
        if (all.Length == 0) all = OS.GetCmdlineArgs();
        string[] keepWithValue = { "--path", "--rendering-driver", "--rendering-method", "--gpu-index", "--display-driver" };
        for (int i = 0; i < all.Length; i++)
        {
            if (keepWithValue.Contains(all[i]) && i + 1 < all.Length) { if (!(all[i] == "--display-driver" && all[i + 1] == "headless")) { engine.Add(all[i]); engine.Add(all[i + 1]); } i++; }
            else if (all[i] is "--verbose" or "-v") engine.Add(all[i]);
        }
        engine.AddRange(new[] { "--windowed", "--resolution", "960x540" });
        var user = new List<string> { "--job", jobFile, "--cli-child", "--base-dir", baseDir, "--out-dir", outDir, "--cancel-file", cancelFile, "--progress-ms", _cliInterval.ToString() };
        if (CliOpt("--client") is string c) { user.Add("--client"); user.Add(Path.GetFullPath(c)); }
        user.AddRange(Cli.Args.Where(x => x.StartsWith("--data-dir=")));
        var psi = new System.Diagnostics.ProcessStartInfo(OS.GetExecutablePath()) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = new UTF8Encoding(false) };
        foreach (var x in engine) psi.ArgumentList.Add(x);
        psi.ArgumentList.Add("--");
        foreach (var x in user) psi.ArgumentList.Add(x);
        GD.Print($"[cli] demo-mp4 needs a window: starting {psi.FileName} {string.Join(" ", psi.ArgumentList)}");
        Cli.Emit(new JsonObject { ["event"] = "log", ["level"] = "info", ["msg"] = "this job needs a window: continuing in a windowed process" });
        bool final = false;
        System.Diagnostics.Process p;
        try { p = System.Diagnostics.Process.Start(psi); }
        catch (Exception e) { CliError(Cli.ExitFailed, "could not start the windowed process: " + e.Message); return Cli.ExitFailed; }
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (e.Data.Contains("\"event\":\"start\"")) return;   // already announced
            if (e.Data.Contains("\"event\":\"done\"") || e.Data.Contains("\"event\":\"error\"")) final = true;
            Cli.WriteLine(e.Data);
        };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) try { Console.Error.WriteLine(e.Data); } catch { } };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        bool sent = false;
        while (!p.HasExited)
        {
            if (!sent && Cli.PollCancel()) { try { File.WriteAllText(cancelFile, "cancel"); } catch { } sent = true; }
            await Task.Delay(100);
        }
        p.WaitForExit();
        int code = p.ExitCode;
        try { Directory.Delete(tmp, true); } catch { }
        if (!final) { CliError(code is >= 2 and <= 5 ? code : Cli.ExitFailed, $"the windowed process ended without a result (exit code {code}); on Linux it needs a display (e.g. xvfb-run)"); if (code is < 2 or > 5) code = Cli.ExitFailed; }
        return code;
    }

    JsonObject JobSample(string type)
    {
        if (type != null) { var d = JobDefOf(type); return d?.Sample?.DeepClone() as JsonObject; }
        return new JsonObject
        {
            ["name"] = "sample",
            ["steps"] = new JsonArray(
                new JsonObject { ["type"] = "procgen", ["id"] = "map", ["output"] = "sample.map", ["size"] = 2000, ["seed"] = 0, ["find_land_seed"] = true, ["settings"] = new JsonObject { ["wc.rivers"] = true } },
                new JsonObject { ["type"] = "map-render", ["map"] = new JsonObject { ["step"] = "map" }, ["output"] = "sample.png", ["size"] = 1024 }),
        };
    }

    string CliHelp()
    {
        bool win = OperatingSystem.IsWindows();
        string exe = win ? "RustBuildEditor.exe" : "./RustBuild.x86_64";
        var sb = new StringBuilder();
        sb.AppendLine($"Rust Build {AppVersion} — command line jobs");
        sb.AppendLine();
        sb.AppendLine($"  {exe} --headless -- --job job.json");
        sb.AppendLine();
        sb.AppendLine("Everything after \"--\" belongs to Rust Build; engine options such as --headless go before it.");
        sb.AppendLine("Use full paths on the command line (relative ones count from the program's folder); paths inside a job count from the job file's folder.");
        sb.AppendLine();
        sb.AppendLine("Commands:");
        sb.AppendLine("  --job <file>          run a job file (\"-\" = read the job from stdin)");
        sb.AppendLine("  --job-base64 <text>   run a job given as base64 text");
        sb.AppendLine("  --validate <file|->   check a job without running it");
        sb.AppendLine("  --schema [type]       print the JSON Schema of the job format (or of one job type)");
        sb.AppendLine("  --sample [type]       print a sample job");
        sb.AppendLine("  --version             print the version (JSON)");
        sb.AppendLine("  --help                this text");
        sb.AppendLine("Options:");
        sb.AppendLine("  --client <folder>     Rust client folder (the one with Bundles)");
        sb.AppendLine("  --out-dir <folder>    folder for relative and default output names");
        sb.AppendLine("  --cancel-file <file>  cancel the job as soon as this file exists");
        sb.AppendLine("  --progress-ms <n>     at most one progress line every n ms (default 250)");
        sb.AppendLine();
        sb.AppendLine("Job types:");
        foreach (var d in JobDefs) sb.AppendLine($"  {d.Type,-12} {d.Desc}");
        sb.AppendLine();
        sb.AppendLine("Files in a job: a path, {\"path\": …}, {\"base64\": …, \"name\": …} or {\"step\": \"<id>\"}; \"output\": a path or \"base64\".");
        sb.AppendLine("stdout: one JSON object per line — start, step, progress, log, then done (outputs) or error.");
        sb.AppendLine("Exit codes: 0 ok, 2 bad job, 3 input error (missing file, client folder…), 4 failed, 5 cancelled.");
        sb.AppendLine("Ctrl-C, Ctrl-Break, SIGTERM or the cancel file cancel cleanly (exit code 5).");
        sb.AppendLine("demo-mp4 records video and needs a window: with --headless it reopens itself with a small window.");
        if (!win) sb.AppendLine("On a Linux server without a screen run it under a virtual display: xvfb-run -a " + exe + " -- --job job.json");
        sb.AppendLine("The Job Editor (Tools ▸ Utilities ▸ Job Editor…) creates job files with every setting.");
        return sb.ToString();
    }
}
