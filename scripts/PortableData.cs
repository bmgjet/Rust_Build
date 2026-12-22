using Godot;
using System;
using System.IO;
using System.Linq;

namespace RustBuild;

// Portable data folder: every file the editor writes for itself (prefs, client cfg, caches, worldgen_cache, pool
// snapshots, prefab id history, coop downloads, newmaps, brush palettes, embedded copies…) goes through UserDataDir.
//  • exported exe ("template" feature): <exe dir>\RustBuildData. First run copies the old
//    %APPDATA%\Godot\app_userdata\RustBuild files over when that folder is empty. Falls back to user:// when the exe
//    folder is not writable (Program Files).
//  • Godot editor binary (`Godot --path .`): user:// as before, so the shared caches keep working.
//  • override for tests: env RUSTBUILD_DATA_DIR=<dir> or user arg `++ --data-dir=<dir>` (forces portable mode there);
//    RUSTBUILD_MIGRATE_FROM=<dir> replaces the %APPDATA% migration source.
// Engine-owned files (shader_cache, vulkan pipeline cache) stay under user://; Godot opens them before any script runs.
public partial class Main
{
    const string PortableDirName = "RustBuildData";
    static string _userDataDir;
    static string _userDataNote = "";
    static string UserDataDir => _userDataDir ??= ResolveUserDataDir();
    static string UserFile(string name) => Path.Combine(UserDataDir, name);
    static bool UserDataPortable => !string.Equals(Path.GetFullPath(UserDataDir).TrimEnd('\\', '/'), Path.GetFullPath(OS.GetUserDataDir()).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    static string DataDirOverride()
    {
        foreach (var a in OS.GetCmdlineUserArgs())
            if (a.StartsWith("--data-dir=")) return a.Substring(11).Trim('"');
        var env = System.Environment.GetEnvironmentVariable("RUSTBUILD_DATA_DIR");
        return string.IsNullOrWhiteSpace(env) ? null : env;
    }

    static string ResolveUserDataDir()
    {
        string godotDir = OS.GetUserDataDir();
        string want = DataDirOverride();
        if (want == null && OS.HasFeature("template") && !OS.HasFeature("editor") && !IsAndroid)
            want = Path.Combine(Path.GetDirectoryName(OS.GetExecutablePath()) ?? "", PortableDirName);
        if (want == null) { _userDataNote = "user:// (editor run)"; return godotDir; }
        try
        {
            want = Path.GetFullPath(want);
            Directory.CreateDirectory(want);
            string probe = Path.Combine(want, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception e)
        {
            _userDataNote = $"user:// ('{want}' not writable: {e.Message})";
            GD.Print($"[data] portable folder not writable — using {godotDir}");
            return godotDir;
        }
        string src = System.Environment.GetEnvironmentVariable("RUSTBUILD_MIGRATE_FROM");
        if (string.IsNullOrWhiteSpace(src)) src = godotDir;
        _userDataNote = "portable" + MigrateUserData(src, want);
        GD.Print($"[data] user data folder = {want} ({_userDataNote})");
        return want;
    }

    // Engine-owned or throwaway entries are not copied.
    static readonly string[] MigrateSkip = { "shader_cache", "vulkan", "logs", "embedded", "rustbuild.log", ".write_test" };

    // Top-level settings files this editor reads: rustbuild_*.cfg plus a few named ones.
    static bool MigrateCfgKeep(string name) =>
        name.StartsWith("rustbuild_", StringComparison.OrdinalIgnoreCase) || name.Equals("compare_bundles.cfg", StringComparison.OrdinalIgnoreCase) || name.Equals("coop_bans.cfg", StringComparison.OrdinalIgnoreCase) || name.Equals("session.cfg", StringComparison.OrdinalIgnoreCase);

    static string MigrateUserData(string src, string dst)
    {
        try
        {
            if (!Directory.Exists(src) || Directory.EnumerateFileSystemEntries(dst).Any()) return "";
            if (string.Equals(Path.GetFullPath(src).TrimEnd('\\', '/'), dst.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return "";
            int files = 0; long bytes = 0;
            foreach (var e in Directory.EnumerateFileSystemEntries(src))
            {
                string name = Path.GetFileName(e);
                if (MigrateSkip.Any(s => s.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                if (!MigrateWanted(name, Directory.Exists(e))) continue;   // DataReset.cs: settings + the user's own things, never caches
                try
                {
                    if (Directory.Exists(e))
                        foreach (var f in Directory.EnumerateFiles(e, "*", SearchOption.AllDirectories))
                        {
                            string t = Path.Combine(dst, Path.GetRelativePath(src, f));
                            Directory.CreateDirectory(Path.GetDirectoryName(t));
                            File.Copy(f, t, false); files++; bytes += new FileInfo(f).Length;
                        }
                    else { File.Copy(e, Path.Combine(dst, name), false); files++; bytes += new FileInfo(e).Length; }
                }
                catch (Exception ex) { GD.Print($"[data] migrate {name}: {ex.Message}"); }
            }
            File.WriteAllText(Path.Combine(dst, "migrated_from.txt"), $"{src}\n{System.DateTime.Now:yyyy-MM-dd HH:mm:ss} {files} files {bytes / 1048576.0:F1} MB\n");
            GD.Print($"[data] migrated {files} files ({bytes / 1048576.0:F1} MB) from {src}");
            return $", migrated {files} files from {src}";
        }
        catch (Exception e) { GD.Print($"[data] migration failed: {e.Message}"); return ", migration failed"; }
    }

}
