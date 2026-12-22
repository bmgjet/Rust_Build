using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RustBuild;

// Rendering driver fallback. Exported exe only (override.cfg next to the exe picks the driver; Godot reads it before any script).
// Chain: Windows Direct3D 12 → Vulkan → OpenGL (compatibility); Linux Vulkan → OpenGL. Direct3D 12 first
//    (project.godot): some older AMD Vulkan drivers crash inside Godot's start, before any script here can switch.
//  • While a start is not yet confirmed (≥ 15 s and 240 frames drawn), override.cfg already names the NEXT driver, so a
//    crash or hang during start (the user closes a frozen window) makes the next start use it without any extra step.
//    Once confirmed, override.cfg goes back to the chosen driver; a normal quit does the same.
//  • State in <data>/rustbuild_driver.cfg: phase starting/running/clean + pid + process start time. A dead previous
//    process still "starting" = that driver failed to start; "running" twice in a row = crashed twice → next driver.
//  • Godot's own init fallback (driver could not be created) shows as current driver ≠ requested: also counted.
//  • A failed driver is replaced in Preferences (gfx2/driver) so the Graphics page shows what is used; the user is told
//    once (dialog). Choosing a driver in Preferences clears the failure list (the choice is tried again).
//  • If a start keeps using a failed driver (e.g. crash after confirmation), the exe restarts itself once with the next.
// Test flag: RUSTBUILD_CRASH_TEST / user arg --crash-test=<drivers|any>[,late] crashes (OS.Crash) 3 s into a start with
// a listed driver ("late": after the start was confirmed). RUSTBUILD_DRV_GUARD=1 enables the guard in editor runs.
public partial class Main
{
    sealed class DrvState
    {
        public string Phase = "clean", Driver = "", Working = "", Notice = "", Auto = "";
        public int Pid, Crashes;
        public long Start;
        public List<string> Failed = new();
        public List<string> TexBad = new();   // TexCheck.cs: drivers that draw textures wrong on this PC (stay failed although they start fine)
    }

    const string DrvStateName = "rustbuild_driver.cfg";
    const string DrvRelaunchEnv = "RUSTBUILD_DRV_RELAUNCH";
    static string DrvOs => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linuxbsd";
    static string[] DrvChain(string os) => os == "windows" ? new[] { "d3d12", "vulkan", "opengl3" } : os == "macos" ? new[] { "metal", "vulkan", "opengl3" } : new[] { "vulkan", "opengl3" };
    static string DrvName(string d) => d switch { "vulkan" => "Vulkan", "d3d12" => "Direct3D 12", "opengl3" => "OpenGL (compatibility)", "metal" => "Metal", "" => "default", _ => d };
    static string DrvNorm(string d) => string.IsNullOrEmpty(d) ? "" : d.StartsWith("opengl3") ? "opengl3" : d.ToLowerInvariant();

    bool _drvActive;
    DrvState _drv;
    string _drvPath, _drvCur = "";
    int _drvFrames;
    ulong _drvBootMs;
    bool _drvConfirmed, _drvVkRefusedSeen;
    string _drvCrashTest;
    Label _drvStatusNote;

    static bool DrvEnabled => (OS.HasFeature("template") && !OS.HasFeature("editor")) || System.Environment.GetEnvironmentVariable("RUSTBUILD_DRV_GUARD") == "1";

    static string DrvOverridePath => Path.Combine(ExeDir, "override.cfg");

    // Hook (end of _Ready, before ReadyAsync). true = this process restarts itself with another driver: stop booting.
    bool DrvGuardBoot()
    {
        _drvBootMs = Time.GetTicksMsec();
        _drvCur = DrvNorm(RenderingServer.GetCurrentRenderingDriverName());
        _drvCrashTest = DrvCrashTestArg();
        if (_drvCrashTest != null) RenderingServer.FramePostDraw += DrvCrashTestTick;
        if (!DrvEnabled || IsAndroid) return false;
        var args = OS.GetCmdlineArgs();
        bool forced = (args.Contains("--rendering-driver") || args.Contains("--rendering-method")) && System.Environment.GetEnvironmentVariable(ReshadeChildEnv) == null && System.Environment.GetEnvironmentVariable(DrvRelaunchEnv) == null;
        if (forced) { GD.Print($"[driver] driver forced on the command line ({_drvCur}): fallback off"); return false; }
        try
        {
            _drvPath = UserFile(DrvStateName);
            _drv = DrvLoad(_drvPath);
            var prefsCf = new ConfigFile();
            prefsCf.Load(PrefsPath);
            string pref = DrvNorm((string)prefsCf.GetValue("gfx2", "driver", ""));
            string requested = DrvRequested();
            bool prevAlive = DrvProcessAlive(_drv.Pid, _drv.Start);
            var (newPref, bootOverride, relaunch, log) = DrvDecide(_drv, DrvOs, pref, requested, _drvCur, prevAlive, System.Environment.GetEnvironmentVariable(DrvRelaunchEnv) != null);
            foreach (var l in log) GD.Print("[driver] " + l);
            if (newPref != pref)
            {
                prefsCf.SetValue("gfx2", "driver", newPref);   // LoadPrefs (ReadyInner) reads it
                prefsCf.Save(PrefsPath);
            }
            string ow = DrvWriteOverride(bootOverride);
            if (relaunch)
            {
                _drv.Phase = "clean";
                DrvSave();
                if (ow == null && DrvRelaunch(bootOverride)) { GD.Print($"[driver] restarting with {DrvName(bootOverride)}"); OS.Kill(OS.GetProcessId()); return true; }
            }
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            _drv.Phase = "starting"; _drv.Pid = me.Id; _drv.Start = me.StartTime.ToUniversalTime().Ticks; _drv.Driver = _drvCur;
            DrvSave();
            _drvActive = true;
            GD.Print($"[driver] start with {DrvName(_drvCur)} (requested {DrvName(requested)}, preference {DrvName(newPref)}); until confirmed the next start uses {DrvName(bootOverride)}{(ow != null ? " — " + ow : "")}");
            RenderingServer.FramePostDraw += DrvFrameTick;
            AppDomain.CurrentDomain.ProcessExit += (s, e) => DrvGuardExit();
        }
        catch (Exception e) { GD.Print("[driver] guard off: " + e.Message); }
        return false;
    }

    // Pure decision: updates s (failures, notice, crash count); returns the preference to store, the override to write
    // while this start is unconfirmed, and whether to restart now with that driver.
    static (string pref, string bootOverride, bool relaunch, List<string> log) DrvDecide(DrvState s, string os, string pref, string requested, string cur, bool prevAlive, bool isRelaunch)
    {
        var log = new List<string>();
        var chain = DrvChain(os);
        string failedNow = null, why = null, whyShort = null;
        void Fail(string d, string w, string shortW)
        {
            if (string.IsNullOrEmpty(d)) return;
            if (!s.Failed.Contains(d)) s.Failed.Add(d);
            failedNow = d; why = w; whyShort = shortW;
            log.Add($"{DrvName(d)} {w}");
        }
        bool prevDead = (s.Phase == "starting" || s.Phase == "running") && !prevAlive;
        if (prevDead && s.Phase == "starting") { Fail(s.Driver, "did not start (the last start crashed or was closed before it was ready)", "did not start"); s.Crashes = 0; }
        else if (prevDead)
        {
            s.Crashes++;
            log.Add($"last session with {DrvName(s.Driver)} ended without quitting ({s.Crashes} in a row)");
            if (s.Crashes >= 2) { Fail(s.Driver, "crashed twice in a row", "crashed twice in a row"); s.Crashes = 0; }
        }
        if (!string.IsNullOrEmpty(requested) && requested != cur && chain.Contains(requested)) Fail(requested, "could not be started on this graphics card", "could not start");
        string prefD = string.IsNullOrEmpty(pref) ? chain[0] : pref;
        string target = DrvResolve(chain, prefD, s.Failed);
        string newPref = pref;
        if (target != prefD)
        {
            newPref = target;
            string from = failedNow ?? prefD;
            s.Auto = $"{DrvName(target)} was chosen automatically: {DrvName(from)} {whyShort ?? "failed before"} ({DateTime.Now:yyyy-MM-dd}).";
            if (failedNow != null)
                s.Notice = $"Rust Build {whyShort} with the {string.Join(" or ", s.Failed.Where(d => d != target).Select(DrvName))} rendering driver, so it now uses {DrvName(target)}."
                    + (target == "opengl3" ? " OpenGL works on almost every PC but is slower." : "")
                    + "\n\nYou can change the driver in Preferences ▸ Graphics ▸ Rendering driver.";
            log.Add($"preference {DrvName(prefD)} → {DrvName(target)}");
        }
        bool relaunch = !isRelaunch && s.Failed.Contains(cur) && target != cur;
        string next = relaunch ? target : DrvNext(chain, cur, s.Failed) ?? target;
        return (newPref, next, relaunch, log);
    }

    // The preferred driver, or the next one in the chain (wrapping) that has not failed; all failed → the last (OpenGL).
    static string DrvResolve(string[] chain, string prefD, List<string> failed)
    {
        if (!failed.Contains(prefD)) return prefD;
        return DrvNext(chain, prefD, failed) ?? chain[^1];
    }

    static string DrvNext(string[] chain, string cur, List<string> failed)
    {
        int i = Array.IndexOf(chain, cur);
        for (int k = 1; k < chain.Length; k++)
        {
            string d = chain[((i < 0 ? -1 : i) + k + chain.Length) % chain.Length];
            if (d != cur && !failed.Contains(d)) return d;
        }
        return null;
    }

    // Driver Godot was asked for (command line, override.cfg / project settings).
    static string DrvRequested()
    {
        var a = OS.GetCmdlineArgs();
        int ix = Array.IndexOf(a, "--rendering-driver");
        if (ix >= 0 && ix + 1 < a.Length) return DrvNorm(a[ix + 1]);
        string method = ProjectSettings.GetSettingWithOverride("rendering/renderer/rendering_method").AsString();
        if (method == "gl_compatibility") return "opengl3";
        return DrvNorm(ProjectSettings.GetSettingWithOverride("rendering/rendering_device/driver").AsString());
    }

    static bool DrvProcessAlive(int pid, long startTicks)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            if (p.HasExited) return false;
            return Math.Abs(p.StartTime.ToUniversalTime().Ticks - startTicks) < TimeSpan.TicksPerSecond * 2;
        }
        catch { return false; }
    }

    // override.cfg next to the exe: other keys kept. null = written, else the problem.
    static string DrvWriteOverride(string driver)
    {
        if (!OS.HasFeature("template") && System.Environment.GetEnvironmentVariable("RUSTBUILD_DRV_GUARD") != "1") return "editor run (no override.cfg)";
        string path = DrvOverridePath;
        try
        {
            var cf = new ConfigFile();
            if (File.Exists(path)) cf.Load(path);
            foreach (var k in new[] { "rendering_device/driver.windows", "rendering_device/driver.linuxbsd", "rendering_device/driver.macos", "rendering_device/driver", "renderer/rendering_method" })
                if (cf.HasSectionKey("rendering", k)) cf.EraseSectionKey("rendering", k);
            if (driver == "opengl3") cf.SetValue("rendering", "renderer/rendering_method", "gl_compatibility");
            else if (!string.IsNullOrEmpty(driver)) cf.SetValue("rendering", "rendering_device/driver." + DrvOs, driver);
            if (cf.GetSections().Length == 0) { if (File.Exists(path)) File.Delete(path); return null; }
            return cf.Save(path) == Error.Ok ? null : $"could not write {path}";
        }
        catch (Exception e) { return $"could not write {path} ({e.Message})"; }
    }

    static bool DrvRelaunch(string driver)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(OS.GetExecutablePath()) { UseShellExecute = false, WorkingDirectory = System.Environment.CurrentDirectory };
            var args = OS.GetCmdlineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--rendering-driver" || args[i] == "--rendering-method") { i++; continue; }
                psi.ArgumentList.Add(args[i]);
            }
            var user = OS.GetCmdlineUserArgs();
            if (user.Length > 0) { psi.ArgumentList.Add("++"); foreach (var a in user) psi.ArgumentList.Add(a); }
            psi.Environment[DrvRelaunchEnv] = driver;
            return System.Diagnostics.Process.Start(psi) != null;
        }
        catch (Exception e) { GD.Print("[driver] restart failed: " + e.Message); return false; }
    }

    // Preferred driver resolved against the failure list (what the next start should use).
    string DrvTargetNow()
    {
        var chain = DrvChain(DrvOs);
        string p = DrvNorm(_gfx.Driver);
        return DrvResolve(chain, string.IsNullOrEmpty(p) ? chain[0] : p, _drv?.Failed ?? new List<string>());
    }

    void DrvFrameTick()
    {
        if (_drvConfirmed) return;
        _drvFrames++;
        if (_drvFrames < 240 || Time.GetTicksMsec() - _drvBootMs < 15000) return;
        _drvConfirmed = true;
        RenderingServer.FramePostDraw -= DrvFrameTick;
        Callable.From(DrvConfirm).CallDeferred();
    }

    void DrvConfirm()
    {
        if (!_drvActive || _drv == null) return;
        _drv.Phase = "running"; _drv.Working = _drvCur;
        if (!_drv.TexBad.Contains(_drvCur)) _drv.Failed.Remove(_drvCur);
        string ow = DrvWriteOverride(DrvTargetNow());
        string notice = _drv.Notice;
        _drv.Notice = "";
        DrvSave();
        GD.Print($"[driver] {DrvName(_drvCur)} confirmed working ({_drvFrames} frames, {(Time.GetTicksMsec() - _drvBootMs) / 1000.0:F1} s); next start: {DrvName(DrvTargetNow())}{(ow != null ? " — " + ow : "")}");
        if (!string.IsNullOrEmpty(notice)) DrvShowNotice(notice);
        _drvStatusNote?.SetDeferred("text", DrvStatusText());
    }

    void DrvShowNotice(string text)
    {
        GD.Print("[driver] notice: " + text.Replace("\n\n", " "));
        try
        {
            var dlg = new AcceptDialog { Title = "Rendering driver changed", DialogText = text, OkButtonText = "OK", Exclusive = false };
            dlg.AddButton("Open Graphics Settings", true, "gfx");
            dlg.CustomAction += a =>
            {
                if (a.ToString() != "gfx") return;
                dlg.Hide();
                if (StartMenuVisible) { OpenSettingsFromStart(); SelectSettingsTab("Graphics"); }   // FastQuit.cs: Preferences above the start screen
                else OpenSettings("Graphics");
            };
            dlg.Confirmed += () => dlg.QueueFree();
            dlg.Canceled += () => dlg.QueueFree();
            dlg.GetLabel().AutowrapMode = TextServer.AutowrapMode.WordSmart;
            dlg.GetLabel().CustomMinimumSize = new Vector2(520, 0);
            AddChild(dlg);
            dlg.PopupCentered(new Vector2I(560, 0));
            _drvNoticeDlg = dlg;
        }
        catch (Exception e) { GD.Print("[driver] notice dialog failed: " + e.Message); }
        Notify(text.Split('\n')[0], LogWarn);
    }
    AcceptDialog _drvNoticeDlg;

    // ---------- Vulkan out of allocations (Vram.cs VramTick, main thread, once a second) ----------
    // A graphics card's Vulkan driver allows a fixed number of memory allocations (4096 on AMD's Windows drivers). On an
    // integrated GPU with a small device heap (256 MB) Godot's allocator gives buffers their own allocations once that heap
    // is full, so a big map uses them all up within seconds: every further mesh or texture fails (VkResult -10,
    // VK_ERROR_TOO_MANY_OBJECTS), parts of the map stay missing, and reading such a mesh back crashed the editor (now
    // guarded, Vram.cs MeshArrays). Direct3D 12 on the same card uses shared memory and loads the map. Vulkan is marked as
    // failed on this PC (kept failed like a driver that draws textures wrong, until the user picks it again in Preferences),
    // the next start uses Direct3D 12, and the user is told (no dialog: see below).
    void DrvVulkanRefusedCheck()
    {
        if (_drvVkRefusedSeen || _drvCur != "vulkan" || Volatile.Read(ref _vramTooMany) == 0 || !OperatingSystem.IsWindows()) return;
        _drvVkRefusedSeen = true;
        GD.Print($"[driver] Vulkan used up this graphics card's memory allocations ({Volatile.Read(ref _vramTooMany)} VkResult -10 so far): the next start uses Direct3D 12");
        if (DrvEnabled && _drv != null)
        {
            if (!_drv.Failed.Contains("vulkan")) _drv.Failed.Add("vulkan");
            if (!_drv.TexBad.Contains("vulkan")) _drv.TexBad.Add("vulkan");   // stays failed although it starts fine
            _drv.Auto = $"Direct3D 12 was chosen automatically: Vulkan ran out of this graphics card's memory allocations ({DateTime.Now:yyyy-MM-dd}).";
            DrvSave();
            _gfx.Driver = "d3d12"; SavePrefs();
            string ow = DrvWriteOverride("d3d12");
            if (ow != null) GD.Print("[driver] " + ow);
            if (_drvStatusNote != null && GodotObject.IsInstanceValid(_drvStatusNote)) _drvStatusNote.Text = DrvStatusText();
        }
        // No dialog: right after the refusal Godot cannot safely create anything new on the GPU (a dialog is a window with
        // its own viewport; creating one crashed). A map load is cancelled with the message (LowMemGuard.cs VkLoadCheck,
        // shown once the previous map / start screen is back); outside a load a notice says it.
        if (_ld == null || !_ld.Armed)
            Notify("This graphics card ran out of room for graphics data with the Vulkan rendering driver. Rust Build uses Direct3D 12 from the next start: save your map and restart Rust Build.", LogWarn);
    }


    // FastQuit (before a restart starts the next copy) and normal process exit.
    void DrvGuardExit()
    {
        if (!_drvActive || _drv == null || _drv.Phase == "clean") return;
        try
        {
            _drv.Phase = "clean"; _drv.Crashes = 0;
            DrvWriteOverride(DrvTargetNow());
            DrvSave();
        }
        catch { }
    }

    // Preferences ▸ Graphics Apply wrote a driver: the user's choice is tried again from now on.
    void DrvUserChose(string driver)
    {
        if (_drv == null) return;
        _drv.Failed.Clear(); _drv.TexBad.Clear(); _drv.Auto = ""; _drv.Crashes = 0;
        DrvSave();
        if (_drvStatusNote != null) _drvStatusNote.Text = DrvStatusText();
    }

    string DrvStatusText()
    {
        string s = $"In use now: {DrvName(_drvCur)}.";
        if (!DrvEnabled) return s;
        if (_drv != null && !string.IsNullOrEmpty(_drv.Auto)) s += " " + _drv.Auto;
        if (_drv != null && _drv.Failed.Count > 0) s += $" Failed on this PC: {string.Join(", ", _drv.Failed.Select(DrvName))}.";
        return s + " If Rust Build crashes or freezes while starting, the next start tries the next driver (OpenGL last).";
    }

    // Graphics page "System" rows (GraphicsSettings.cs hook): status line + title bar option.
    void DrvGuardRows(Action<string, Control, string> row, Func<Label> note)
    {
        _drvStatusNote = note();
        _drvStatusNote.Text = DrvStatusText();
        _gfxRefresh.Add(() => { if (_drvStatusNote != null) _drvStatusNote.Text = DrvStatusText(); });
        TitleBarRows(row);   // OwnTitleBar.cs
    }

    void DrvSave()
    {
        if (_drv == null || _drvPath == null) return;
        var cf = new ConfigFile();
        cf.SetValue("driver", "phase", _drv.Phase);
        cf.SetValue("driver", "pid", (long)_drv.Pid);
        cf.SetValue("driver", "start", _drv.Start.ToString());
        cf.SetValue("driver", "driver", _drv.Driver);
        cf.SetValue("driver", "working", _drv.Working);
        cf.SetValue("driver", "failed", string.Join(",", _drv.Failed));
        cf.SetValue("driver", "texbad", string.Join(",", _drv.TexBad));
        cf.SetValue("driver", "crashes", (long)_drv.Crashes);
        cf.SetValue("driver", "notice", _drv.Notice);
        cf.SetValue("driver", "auto", _drv.Auto);
        cf.Save(_drvPath);
    }

    static DrvState DrvLoad(string path)
    {
        var s = new DrvState();
        var cf = new ConfigFile();
        if (cf.Load(path) != Error.Ok) return s;
        s.Phase = (string)cf.GetValue("driver", "phase", "clean");
        s.Pid = (int)(long)cf.GetValue("driver", "pid", 0L);
        long.TryParse((string)cf.GetValue("driver", "start", "0"), out s.Start);
        s.Driver = (string)cf.GetValue("driver", "driver", "");
        s.Working = (string)cf.GetValue("driver", "working", "");
        s.Failed = ((string)cf.GetValue("driver", "failed", "")).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        s.TexBad = ((string)cf.GetValue("driver", "texbad", "")).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var d in s.TexBad) if (!s.Failed.Contains(d)) s.Failed.Add(d);
        s.Crashes = (int)(long)cf.GetValue("driver", "crashes", 0L);
        s.Notice = (string)cf.GetValue("driver", "notice", "");
        s.Auto = (string)cf.GetValue("driver", "auto", "");
        return s;
    }

    // ---------- crash test ----------
    static string DrvCrashTestArg()
    {
        foreach (var a in OS.GetCmdlineUserArgs()) if (a.StartsWith("--crash-test=")) return a.Substring(13);
        var env = System.Environment.GetEnvironmentVariable("RUSTBUILD_CRASH_TEST");
        return string.IsNullOrWhiteSpace(env) ? null : env;
    }

    void DrvCrashTestTick()
    {
        var parts = _drvCrashTest.ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool late = parts.Contains("late");
        bool match = parts.Contains("any") || parts.Contains(_drvCur);
        if (!match) { RenderingServer.FramePostDraw -= DrvCrashTestTick; return; }
        if (late ? !_drvConfirmed || Time.GetTicksMsec() - _drvBootMs < 20000 : Time.GetTicksMsec() - _drvBootMs < 3000) return;
        RenderingServer.FramePostDraw -= DrvCrashTestTick;
        GD.Print($"[driver] crash test: crashing now with {DrvName(_drvCur)}{(late ? " (after start)" : " (during start)")}");
        OS.Crash($"crash test ({_drvCur})");
    }

}
