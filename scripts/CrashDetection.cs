using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RustBuild;

// Crash detection (coop48). Every run writes <data>/crash/running_<pid>.lock (time, version, graphics engine, RAM, map,
// what it was doing — loading a co-op map, downloading it, editing… — updated as that changes). Every clean exit deletes
// it (FastQuit: menu, window ✕, title bar, start screen, graphics / engine restarts; GetTree().Quit paths through
// ProcessExit). At the next start a lock whose process is gone = that run crashed (a lock of a copy that still runs is
// left alone: two editors at once are fine). Its marker is kept as crash/last_crash.txt with its part of rustbuild.log
// (crash/last_crash_log.txt) and a dialog asks: "Rust Build closed unexpectedly last time (while …). Try another graphics
// engine?" with the engines it is not on now (Windows: DirectX 12 / Vulkan / OpenGL; Linux: Vulkan / OpenGL), Keep and
// Open the log folder. A choice is saved like Preferences ▸ Graphics ▸ Rendering driver (exported exe: override.cfg;
// Godot editor runs: --rendering-driver on the restart's command line) and the editor restarts with it.
// Exported exe only; editor runs with RUSTBUILD_CRASH48=1 (test runs share user:// and are stopped by killing them).
public partial class Main
{
    static bool CrashMarkEnabled => (OS.HasFeature("template") && !OS.HasFeature("editor")) || System.Environment.GetEnvironmentVariable("RUSTBUILD_CRASH48") == "1";
    static string CrashDir => UserFile("crash");
    bool _cmOn; string _cmFile, _cmStep = "starting", _cmDetail = "", _cmCoop = ""; long _cmLogOff, _cmStartTicks; ulong _cmLastWrite;
    Dictionary<string, string> _cmLast; bool _cmDlgDone; AcceptDialog _cmDlg; string _cmLastPick = "";
    string[] _quitRestartArgs;   // FastQuit restart: this command line instead of the current one
    Godot.Timer _cmTimer;

    void CrashMarkBoot()
    {
        if (!CrashMarkEnabled) return;
        try
        {
            Directory.CreateDirectory(CrashDir);
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            _cmStartTicks = me.StartTime.ToUniversalTime().Ticks;
            string found = null; DateTime foundAt = DateTime.MinValue;
            var dead = new List<string>();
            foreach (var f in Directory.GetFiles(CrashDir, "running_*.lock"))
            {
                var kv = CmRead(f);
                int.TryParse(kv.GetValueOrDefault("pid"), out int pid); long.TryParse(kv.GetValueOrDefault("start"), out long st);
                if (DrvProcessAlive(pid, st)) continue;   // DriverGuard.cs: another copy is running
                dead.Add(f);
                var at = File.GetLastWriteTimeUtc(f);
                if (found == null || at > foundAt) { found = f; foundAt = at; }
            }
            if (found != null)
            {
                _cmLast = CmRead(found);
                _cmLast["detected"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                File.WriteAllLines(Path.Combine(CrashDir, "last_crash.txt"), _cmLast.Select(kv => $"{kv.Key}={kv.Value}"));
                CmKeepLog(_cmLast);
            }
            foreach (var f in dead) try { File.Delete(f); } catch { }
            _cmFile = Path.Combine(CrashDir, $"running_{me.Id}.lock");
            try { _cmLogOff = LogFilePath != null && File.Exists(LogFilePath) ? new FileInfo(LogFilePath).Length : 0; } catch { }
            _cmOn = true;
            CmWrite();
            AppDomain.CurrentDomain.ProcessExit += (s, e) => CrashMarkClean("process exit");
            _cmTimer = new Godot.Timer { WaitTime = 0.25, Autostart = true, ProcessMode = ProcessModeEnum.Always, Name = "CrashMark48" };
            _cmTimer.Timeout += CrashMarkTick;
            AddChild(_cmTimer);
            GD.Print($"[crash] run marker {_cmFile}: engine={RenderingServer.GetCurrentRenderingDriverName()} method={CmMethod()} pid={me.Id}"
                + (_cmLast != null ? $"; the last run (pid {_cmLast.GetValueOrDefault("pid")}, {_cmLast.GetValueOrDefault("driver")}) closed unexpectedly while {_cmLast.GetValueOrDefault("step")}" : "; the last run ended cleanly"));
        }
        catch (Exception e) { GD.Print("[crash] off: " + e.Message); _cmOn = false; }
    }

    static string CmMethod() { try { return RenderingServer.GetCurrentRenderingMethod(); } catch { return "?"; } }

    static Dictionary<string, string> CmRead(string f)
    {
        var d = new Dictionary<string, string>();
        try { foreach (var l in File.ReadAllLines(f)) { int i = l.IndexOf('='); if (i > 0) d[l[..i]] = l[(i + 1)..]; } } catch { }
        return d;
    }

    void CmWrite()
    {
        if (!_cmOn || _cmFile == null) return;
        try
        {
            var (avail, total) = Win32Native.PhysicalMemory();
            File.WriteAllText(_cmFile, string.Join("\n",
                $"version={AppVersion}", $"pid={System.Environment.ProcessId}", $"start={_cmStartTicks}", $"started={new DateTime(_cmStartTicks, DateTimeKind.Utc).ToLocalTime():yyyy-MM-dd HH:mm:ss}",
                $"updated={DateTime.Now:yyyy-MM-dd HH:mm:ss}", $"os={OS.GetName()}", $"driver={DrvNorm(RenderingServer.GetCurrentRenderingDriverName())}", $"method={CmMethod()}",
                $"ram={total / 1073741824.0:0.#} GB ({avail / 1073741824.0:0.#} GB free)", $"map={(string.IsNullOrEmpty(MapFile) ? "" : Path.GetFileName(MapFile))}",
                $"step={_cmStep}", $"detail={_cmDetail}", $"coop={_cmCoop}", $"log={LogFilePath}", $"logoff={_cmLogOff}") + "\n");
            _cmLastWrite = Time.GetTicksMsec();
        }
        catch { }
    }

    // The crashed run's part of rustbuild.log (from its start to the next start), at most the last 16 MB.
    static void CmKeepLog(Dictionary<string, string> m)
    {
        try
        {
            string log = m.GetValueOrDefault("log"), dst = Path.Combine(CrashDir, "last_crash_log.txt");
            long.TryParse(m.GetValueOrDefault("logoff"), out long off);
            if (string.IsNullOrEmpty(log) || !File.Exists(log)) { File.WriteAllText(dst, "(no log file found)\n"); return; }
            using var fs = new FileStream(log, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long end = fs.Length; off = Math.Clamp(off - 4096, 0, end);
            if (end - off > 16 << 20) off = end - (16 << 20);
            var buf = new byte[end - off]; fs.Position = off; int got = 0; while (got < buf.Length) { int n = fs.Read(buf, got, buf.Length - got); if (n <= 0) break; got += n; }
            string text = System.Text.Encoding.UTF8.GetString(buf, 0, got);
            int next = text.Length > 4200 ? text.IndexOf("[log] === RustBuild start", 4200, StringComparison.Ordinal) : -1;   // the following run's lines are not part of it
            if (next > 0) text = text[..next];
            File.WriteAllText(dst, $"Rust Build log of the run that closed unexpectedly (pid {m.GetValueOrDefault("pid")}, started {m.GetValueOrDefault("started")}, last step: {m.GetValueOrDefault("step")})\n\n" + text);
        }
        catch (Exception e) { GD.Print("[crash] log copy: " + e.Message); }
    }

    void CrashMarkClean(string why)
    {
        if (!_cmOn) return;
        _cmOn = false;
        try { if (_cmFile != null) File.Delete(_cmFile); } catch { }
        try { GD.Print($"[crash] clean exit ({why}): marker removed"); } catch { }
    }

    // ---------------------------------------------------------------- what this run is doing
    void CrashMarkStepNow() { if (_cmOn) { CmStep(out _cmStep, out _cmDetail, out _cmCoop); CmWrite(); } }

    void CmStep(out string step, out string detail, out string coop)
    {
        string map = string.IsNullOrEmpty(MapFile) ? "" : Path.GetFileName(MapFile);
        string host = _coopNames.TryGetValue(0, out var hn) ? hn : "the host";
        bool loadVisible = _loadLayer != null && _loadLayer.Visible;
        detail = loadVisible ? (_loadLabel?.Text ?? "") + (string.IsNullOrEmpty(_loadSub?.Text) ? "" : " — " + _loadSub.Text) : "";
        coop = _coopHost ? $"hosting, {_coopPeers.Count(p => p.Authed)} joined" : _coopClient ? $"joined {host}" : "";
        if (_coopClient && (_coopLoading || (MapLoading && _coopSnapIds != null))) step = $"loading a co-op map from {host}";
        else if (_coopClient && _coopSnapIds == null) step = $"downloading a co-op map from {host}";
        else if (MapLoading) step = "loading a map" + (string.IsNullOrEmpty(_loadSub?.Text) ? "" : $" ({_loadSub.Text})");
        else if (_genRunning) step = "generating a procedural map";
        else if (CoopActive) step = $"in a co-op session{(map.Length > 0 ? " on " + map : "")}";
        else if (StartMenuVisible) step = "on the start screen";
        else if (map.Length > 0) step = "editing " + map;
        else step = "running";
        if (detail.Length > 160) detail = detail[..160];
    }

    void CrashMarkTick()
    {
        if (!_cmOn) return;
        try
        {
            CmStep(out var step, out var detail, out var coop);
            ulong now = Time.GetTicksMsec();
            if (step != _cmStep || coop != _cmCoop || (detail != _cmDetail && now - _cmLastWrite > 1000) || now - _cmLastWrite > 60000) { _cmStep = step; _cmDetail = detail; _cmCoop = coop; CmWrite(); }
            if (_cmLast != null && !_cmDlgDone && (StartMenuVisible || (_world != null && !MapLoading))) { _cmDlgDone = true; CrashMarkDialog(); }
        }
        catch (Exception e) { GD.Print("[crash] tick: " + e.Message); }
    }

    // ---------------------------------------------------------------- the dialog
    static string CmEngineName(string d) => DrvNorm(d) switch { "d3d12" => "DirectX 12", "vulkan" => "Vulkan", "opengl3" => "OpenGL", "metal" => "Metal", "" => "the default engine", var x => x };

    // Engines this build can switch to on this OS, current one first.
    static string[] CrashEngines(string os) => os == "windows" ? new[] { "d3d12", "vulkan", "opengl3" } : os == "android" ? new[] { "vulkan", "opengl3" } : new[] { "vulkan", "opengl3" };
    static string CmOs => IsAndroid ? "android" : DrvOs;
    static bool CmCanSwitch => !IsAndroid && !OS.HasFeature("web");

    void CrashMarkDialog()
    {
        var m = _cmLast;
        string cur = DrvNorm(RenderingServer.GetCurrentRenderingDriverName()), was = m.GetValueOrDefault("driver") ?? "";
        string step = m.GetValueOrDefault("step"); if (string.IsNullOrEmpty(step)) step = "running";
        string detail = m.GetValueOrDefault("detail") ?? "";
        var others = CmCanSwitch ? CrashEngines(CmOs).Where(e => e != cur).ToArray() : Array.Empty<string>();
        var sb = new System.Text.StringBuilder($"Rust Build closed unexpectedly last time (while {step}).");
        sb.Append(others.Length > 0 ? " Try another graphics engine?" : "");
        sb.Append($"\n\nLast time: version {m.GetValueOrDefault("version")}, {CmEngineName(was)}, RAM {m.GetValueOrDefault("ram")}{(detail.Length > 0 ? $", last step: {detail}" : "")}.");
        if (was != "" && was != cur) sb.Append($"\nNow running on {CmEngineName(cur)}.");
        if (_drv != null && !string.IsNullOrEmpty(_drv.Notice)) { sb.Append("\n" + _drv.Notice.Split('\n')[0]); _drv.Notice = ""; DrvSave(); }   // DriverGuard.cs: one dialog, not two
        if (_drvNoticeDlg != null && IsInstanceValid(_drvNoticeDlg)) _drvNoticeDlg.QueueFree();
        if (others.Length > 0) sb.Append($"\n\n{CmEngineName(cur)} is used now. Another engine can fix crashes with some graphics cards and drivers (OpenGL works on almost every PC but is slower). You can change it later in Preferences ▸ Graphics ▸ Rendering driver.");
        else if (IsAndroid) sb.Append("\n\nOn Android the graphics engine is fixed when the app is built.");
        sb.Append("\n\nThe log of that run is kept as last_crash_log.txt in the log folder, so you can send it with a bug report.");
        GD.Print("[crash] dialog: " + sb.ToString().Replace("\n\n", " ").Replace('\n', ' '));
        Notify($"Rust Build closed unexpectedly last time (while {step}).", LogWarn);
        try
        {
            var dlg = new AcceptDialog { Title = "Rust Build closed unexpectedly", DialogText = sb.ToString(), OkButtonText = $"Keep {CmEngineName(cur)}", Exclusive = false, DialogAutowrap = true };
            foreach (var e in others.Reverse()) dlg.AddButton($"Use {CmEngineName(e)}", false, "eng:" + e);
            dlg.AddButton("Open the log folder", true, "log");
            dlg.CustomAction += a =>
            {
                string s = a.ToString();
                if (s == "log") { _cmLastPick = "log"; var err = OS.ShellOpen(CrashDir); GD.Print($"[crash] open the log folder {CrashDir}: {err}"); return; }
                if (s.StartsWith("eng:")) { dlg.Hide(); CrashSwitchEngine(s[4..]); }
            };
            dlg.Confirmed += () => { _cmLastPick = "keep"; GD.Print($"[crash] kept {cur}"); dlg.QueueFree(); };
            dlg.Canceled += () => { if (_cmLastPick == "") _cmLastPick = "closed"; dlg.QueueFree(); };
            dlg.GetLabel().CustomMinimumSize = new Vector2(560, 0);
            AddChild(dlg);
            dlg.PopupCentered(new Vector2I(600, 0));
            _cmDlg = dlg;
        }
        catch (Exception e) { GD.Print("[crash] dialog failed: " + e.Message); }
    }

    // Save the engine like Preferences ▸ Graphics and restart with it ("" = the default engine).
    void CrashSwitchEngine(string d)
    {
        d = DrvNorm(d ?? "");
        _cmLastPick = "engine:" + d;
        string note;
        bool cmdLine = !OS.HasFeature("template");
        if (cmdLine) { _gfx.Driver = d; SavePrefs(); DrvUserChose(d); note = "editor run: on the command line"; }
        else { note = GfxWriteDriver(d); cmdLine = !note.StartsWith("Saved"); }   // GraphicsSettings.cs: prefs + override.cfg
        _quitRestartArgs = CmRestartArgs(cmdLine ? d : null);
        GD.Print($"[crash] graphics engine → {CmEngineName(d)} ({note}); restarting: {string.Join(" ", _quitRestartArgs)}");
        if (_crashDetectionNoRestart) return;
        CrashMarkClean("engine restart");
        FastQuit("graphics engine " + (d == "" ? "default" : d), true);
    }
    bool _crashDetectionNoRestart;

    // This process's command line without driver / method options (+ the chosen engine when it has to be given there).
    static string[] CmRestartArgs(string driver)
    {
        var all = System.Environment.GetCommandLineArgs().Skip(1).TakeWhile(x => x != "--" && x != "++").ToList();
        if (all.Count == 0) all = OS.GetCmdlineArgs().ToList();
        var a = new List<string>();
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i] is "--rendering-driver" or "--rendering-method") { i++; continue; }
            if (all[i].StartsWith("--rendering-driver=") || all[i].StartsWith("--rendering-method=")) continue;
            a.Add(all[i]);
        }
        if (!string.IsNullOrEmpty(driver))
        {
            a.Add("--rendering-driver"); a.Add(driver);
            a.Add("--rendering-method"); a.Add(driver == "opengl3" ? "gl_compatibility" : "forward_plus");
        }
        var user = OS.GetCmdlineUserArgs();
        if (user.Length > 0) { a.Add("++"); a.AddRange(user); }
        return a.ToArray();
    }

    // Preferences ▸ Graphics ▸ System (GraphicsSettings.cs hook): restart now with the chosen engine.
    void CrashMarkPrefsRows(Action<string, Control, string> row, Func<string> chosen)
    {
        if (!CmCanSwitch) return;
        var b = new Button { Text = "Restart now with this driver", FocusMode = Control.FocusModeEnum.None };
        b.Pressed += () => CrashSwitchEngine(chosen() ?? "");
        row("", b, "Saves the rendering driver chosen above and restarts Rust Build with it (unsaved map changes are lost).");
    }

    string CrashMarkInfo() => !_cmOn ? (CrashMarkEnabled ? "off (stopped)" : "off") : $"{_cmStep}" + (_cmLast != null ? $" | last crash: {_cmLast.GetValueOrDefault("step")} on {_cmLast.GetValueOrDefault("driver")}" : "");

}
