using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RustBuild.Core;

namespace RustBuild;

// Clear All Data and Settings (Preferences ▸ General, Help menu) + caches that heal themselves.
// User report (0.3): monument parts missing on one PC until %APPDATA%\Godot\app_userdata\RustBuild was deleted; a fresh exe
// folder did not help because the first start copied that folder (every cache included) into RustBuildData, and the engine
// keeps its shader / pipeline caches there for every run. Now:
//  • the clear removes everything the editor created in BOTH folders, engine caches
//    included: a helper script waits for this process to end, deletes, and starts the editor again; whatever the closing
//    editor still wrote is removed by the flag check at the next start (before any other script opens a file);
//  • the first start of a portable exe copies only settings and things the user made (presets, custom prefabs, new maps),
//    never caches;
//  • exported builds stamp the data folder with the build (version + assembly id) and the Rust client files; a different
//    build or client drops the caches derived from them.
public partial class Main
{
    const string WipeFlagName = "rustbuild_clear.flag";
    // made by the user: kept unless "also delete" is ticked
    static readonly string[] DataUserContent = { "newmaps", "customprefabs", "LootPresets", "VendingPresets", "brush_palettes", "procgen_presets", "noise_presets", "groups", "recordings", "terrain_export", "sav_recovery" };
    // derived from the editor build / the client files: dropped when either changes (exported builds)
    static readonly string[] DataCaches = { "stringpool.txt", "stringpool.txt.sig", "stringpool.txt.guids", "library_types.txt", "server_spawners.txt", "server_monument_spawns.txt", "monument_entities.txt", "embedded", "worldgen_cache", "prefab_icons" };
    const string CacheStampName = "cache_stamp.txt";
    static string _dataWipeNote = "";

    static List<string> DataDirs()
    {
        var l = new List<string>();
        void Add(string d) { if (string.IsNullOrEmpty(d)) return; d = Path.GetFullPath(d).TrimEnd('\\', '/'); if (!l.Any(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase))) l.Add(d); }
        if (DataDirOverride() is { Length: > 0 } own) { Add(own); return l; }   // a separate data folder (tests): never the real one
        Add(OS.GetUserDataDir());
        if (OS.HasFeature("template") && !OS.HasFeature("editor") && !IsAndroid) Add(Path.Combine(Path.GetDirectoryName(OS.GetExecutablePath()) ?? "", PortableDirName));
        return l;
    }

    static bool MigrateSkipEngine(string name) => name.Equals("shader_cache", StringComparison.OrdinalIgnoreCase) || name.Equals("vulkan", StringComparison.OrdinalIgnoreCase) || name.Equals("logs", StringComparison.OrdinalIgnoreCase);
    static bool DataKept(string name, bool keepUser) => keepUser && DataUserContent.Any(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));

    static int DataWipeDir(string dir, bool keepUser, List<string> failed, bool engineToo)
    {
        int n = 0;
        if (!Directory.Exists(dir)) return 0;
        foreach (var e in Directory.EnumerateFileSystemEntries(dir).ToList())
        {
            string name = Path.GetFileName(e);
            if (DataKept(name, keepUser) || (!engineToo && MigrateSkipEngine(name))) continue;
            try { if (Directory.Exists(e)) Directory.Delete(e, true); else File.Delete(e); n++; }
            catch { failed?.Add(e); }
        }
        return n;
    }

    // CliBoot constructor (first autoload): a clear requested by the last run finishes here, before anything reads the folders.
    public static void DataWipeAtStart()
    {
        try
        {
            var dirs = DataDirs();
            string flag = dirs.Select(d => Path.Combine(d, WipeFlagName)).FirstOrDefault(File.Exists);
            if (flag == null) return;
            var lines = File.ReadAllLines(flag);
            bool keepUser = !lines.Contains("all");
            int pid = lines.Select(l => l.StartsWith("pid=") && int.TryParse(l[4..], out int p) ? p : 0).FirstOrDefault(p => p > 0);
            if (pid > 0 && pid != System.Environment.ProcessId)
                try { using var old = System.Diagnostics.Process.GetProcessById(pid); old.WaitForExit(20000); } catch { }   // the old editor is gone (or never was)
            int n = 0; var failed = new List<string>();
            foreach (var d in dirs) n += DataWipeDir(d, keepUser, failed, false);   // engine caches: removed by the helper before this start; Godot has its new ones open now
            _dataWipeNote = $"cleared {n} item(s) in {string.Join(", ", dirs)}" + (failed.Count > 0 ? $"; in use: {string.Join(", ", failed.Select(Path.GetFileName).Distinct())}" : "");
            foreach (var d in dirs) try { File.Delete(Path.Combine(d, WipeFlagName)); } catch { }
            Console.Error.WriteLine("[data] " + _dataWipeNote);
        }
        catch (Exception e) { _dataWipeNote = "clear failed: " + e.Message; }
    }

    // Portable first start (PortableData.cs MigrateUserData): settings files and the user's own things only.
    static bool MigrateWanted(string name, bool isDir) =>
        isDir ? DataUserContent.Any(k => k.Equals(name, StringComparison.OrdinalIgnoreCase))
              : MigrateCfgKeep(name) || name.Equals("procgen_settings.json", StringComparison.OrdinalIgnoreCase) || name.Equals("prefab_sockets.json", StringComparison.OrdinalIgnoreCase);

    // PerfBootPrefetch hook (client folder known, nothing read yet): exported builds drop caches made by another build or
    // from other client files.
    void CacheStampCheck()
    {
        if (!OS.HasFeature("template") || Cli.Active) return;
        try
        {
            string want = $"build {AppVersion} {typeof(Main).Assembly.ManifestModule.ModuleVersionId}\nclient {FilesSignature(ClientLayout.ContentDir(ClientRoot))}";
            string path = UserFile(CacheStampName);
            string have = File.Exists(path) ? File.ReadAllText(path).Trim().Replace("\r", "") : "";
            if (have == want) return;
            int n = 0;
            foreach (var c in DataCaches)
            {
                string p = UserFile(c);
                try { if (Directory.Exists(p)) { Directory.Delete(p, true); n++; } else if (File.Exists(p)) { File.Delete(p); n++; } } catch { }
            }
            File.WriteAllText(path, want + "\n");
            GD.Print($"[data] {(have == "" ? "no cache stamp" : "editor build or Rust client changed")}: {n} cache file(s) dropped");
        }
        catch (Exception e) { GD.Print("[data] cache stamp: " + e.Message); }
    }

    // ---------------------------------------------------------------- UI
    void DataResetSettingsRows(VBoxContainer g)
    {
        SHead(g, "Reset");
        SNote(g, "Deletes every setting and every cached file Rust Build made on this computer, then restarts it like a first start. Your maps are never touched.");
        SButton(g, "Clear all data and settings…", ConfirmDataReset);
    }

    void ConfirmDataReset()
    {
        var dirs = DataDirs();
        var dlg = new ConfirmationDialog { Title = "Clear All Data and Settings", OkButtonText = "Clear and restart", Exclusive = true };
        var vb = new VBoxContainer { CustomMinimumSize = new Vector2(640, 0) };
        vb.AddChild(new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(640, 0),
            Text = "Rust Build closes, deletes everything it created and starts again like the very first time:\n\n" +
                   "• all settings (graphics, keys, folders, co-op, AI assistant, window positions, recent files)\n" +
                   "• all cached data (prefab lists, game data read from the Rust files, shader caches, logs)\n\n" +
                   "Folders:\n" + string.Join("\n", dirs.Select(d => "  " + d)) + "\n\n" +
                   "Map files you saved elsewhere and their autosaves are not touched. Unsaved changes to the open map are lost.",
        });
        var all = new CheckBox { Text = "Also delete my presets, custom prefabs and new maps kept in these folders", FocusMode = Control.FocusModeEnum.None };
        vb.AddChild(all);
        dlg.AddChild(vb);
        dlg.Confirmed += () => { dlg.QueueFree(); DataResetRun(all.ButtonPressed); };
        dlg.Canceled += () => dlg.QueueFree();
        AddChild(dlg);
        dlg.PopupCentered(new Vector2I(680, 500));   // fixed size: the wrapping label otherwise measures itself screen-tall
    }

    // Writes the flag, starts the helper that waits for this process, deletes and relaunches; then quits.
    void DataResetRun(bool deleteUser)
    {
        var dirs = DataDirs();
        int pid = System.Environment.ProcessId;
        string flagText = $"pid={pid}\n{(deleteUser ? "all" : "keep")}\n";
        foreach (var d in dirs) try { Directory.CreateDirectory(d); File.WriteAllText(Path.Combine(d, WipeFlagName), flagText); } catch { }
        string exe = OS.GetExecutablePath();
        var args = OS.GetCmdlineArgs();
        // everything there now (engine caches too, which only a stopped editor can give up); the flag file itself is left
        // for the next start, which then also removes what the closing editor writes
        var targets = new List<string>();
        foreach (var d in dirs)
            if (Directory.Exists(d))
                foreach (var e in Directory.EnumerateFileSystemEntries(d))
                    if (Path.GetFileName(e) != WipeFlagName && !DataKept(Path.GetFileName(e), !deleteUser)) targets.Add(e);
        bool started = false;
        try { started = DataResetHelper(pid, targets, exe, args); }
        catch (Exception e) { GD.PrintErr("[data] clear helper: " + e.Message); }
        if (!started)
        {
            ShowNotice("Clear All Data and Settings", "Close Rust Build and start it again: everything is cleared at the next start.");
            return;
        }
        GD.Print($"[data] clearing {targets.Count} item(s) after exit, then restarting");
        GetTree().Quit();
    }

    static string _dataResetScript;   // verifier: last helper script
    static bool DataResetHelper(int pid, List<string> targets, string exe, string[] args)
    {
        if (IsAndroid) return false;
        string tmp = Path.Combine(Path.GetTempPath(), $"rustbuild_clear_{pid}" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        var sb = new System.Text.StringBuilder();
        if (OperatingSystem.IsWindows())
        {
            // PowerShell through ShellExecute: no inherited handles (a child started with them kept this editor's listening
            // sockets and files open after it exited)
            string P(string s) => "'" + s.Replace("'", "''") + "'";
            sb.Append($"Wait-Process -Id {pid} -Timeout 60 -ErrorAction SilentlyContinue\r\n");
            foreach (var t in targets) sb.Append($"Remove-Item -LiteralPath {P(t)} -Recurse -Force -ErrorAction SilentlyContinue\r\n");
            sb.Append($"Start-Process -FilePath {P(exe)} -WorkingDirectory {P(Directory.GetCurrentDirectory())}"
                      + (args.Length > 0 ? $" -ArgumentList @({string.Join(",", args.Select(a => P(a.Contains(' ') ? "\"" + a + "\"" : a)))})" : "") + "\r\n");
            sb.Append("Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue\r\n");
            File.WriteAllText(tmp, sb.ToString());
            _dataResetScript = tmp;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{tmp}\"") { UseShellExecute = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden });
            return true;
        }
        string Sq(string s) => "'" + s.Replace("'", "'\\''") + "'";
        sb.Append("#!/bin/sh\n");
        sb.Append("for fd in $(ls /proc/$$/fd 2>/dev/null); do [ \"$fd\" -gt 2 ] 2>/dev/null && eval \"exec $fd>&-\" 2>/dev/null; done\n");   // no inherited sockets / files
        sb.Append($"while kill -0 {pid} 2>/dev/null; do sleep 1; done\n");
        foreach (var t in targets) sb.Append($"rm -rf {Sq(t)}\n");
        sb.Append($"nohup {Sq(exe)} {string.Join(" ", args.Select(Sq))} >/dev/null 2>&1 &\n");
        sb.Append("rm -f \"$0\"\n");
        File.WriteAllText(tmp, sb.ToString());
        _dataResetScript = tmp;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", Sq(tmp)) { UseShellExecute = false });
        return true;
    }

}

public partial class Main
{
    // Every nested entity of the monuments (silo hatch, turrets, SAM sites, pump jacks, cranes, horses, palm trees) missing
    // while static parts draw is what other Rust files (another branch / an old install picked earlier and remembered in
    // rustbuild_client.cfg) look like; the folder in use is logged, and a Staging Branch install is pointed out.
    static bool ClientLooksStaging(string root) =>
        !string.IsNullOrEmpty(root) && root.Replace('\\', '/').TrimEnd('/').Split('/').Any(p => p.Contains("staging", StringComparison.OrdinalIgnoreCase));

    // PerfBootDone hook
    void ClientBranchCheck()
    {
        if (Cli.Active || string.IsNullOrEmpty(ClientRoot)) return;
        bool staging = ClientLooksStaging(ClientRoot);
        GD.Print($"[client] Rust files: {ClientRoot}{(staging ? " (Staging Branch)" : "")}");
        if (staging)
            ShowNotice("Rust Staging Branch files", $"Rust Build is reading the Rust files in\n{ClientRoot}\n\nThis looks like the Staging Branch: its monuments and prefabs can differ from the live game " +
                       "(parts missing or moved). To use the live game's files: Set Client Folder… on the start screen.");
    }
}
