using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using RustBuild.Core;

namespace RustBuild;

// Per-OS differences (mostly for the Linux / Android exports):
//  • native libraries: RustNative (procgen noise) and FMOD (Vorbis sound decode) are Windows DLLs in the Rust client.
//    Linux loads libRustNative.so from a Linux dedicated server install (SteamCMD app 258550, RustDedicated_Data/Plugins)
//    and libfmod.so from next to the binary / RUSTBUILD_FMOD; Android has neither, so procgen and Vorbis sounds report
//    "not available" and everything else keeps working. RustNative exists only for x86_64 (Windows and Linux), so the
//    ARM64 desktop builds (Windows on ARM, Linux ARM64) don't look for it and say procgen needs an x86_64 PC.
//  • ExeDir: Android has no writable folder next to the binary — logs/exports go to user://.
//  • RAM probe: /proc/meminfo on Linux/Android (GlobalMemoryStatusEx is Windows only).
//  • Client folder auto-detect: Steam library folders (registry + libraryfolders.vdf) on Windows, Steam (Proton) library
//    folders on Linux, shared storage on Android. A folder is a Rust install when it has Bundles\ (Unity) or
//    data\content\ (Ferrite) — ClientLayout.cs.
//  • Android: asks for "All files access" so the Rust client folder copied to the device can be read.
public partial class Main
{
    static bool IsAndroid => OperatingSystem.IsAndroid() || OS.GetName() == "Android";
    static bool IsLinux => OperatingSystem.IsLinux() && !IsAndroid;
    static bool IsArmDesktop => !IsAndroid && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;

    static string PlatformExeDir()
    {
        if (IsAndroid) return OS.GetUserDataDir();
        string d = null;
        try { d = Path.GetDirectoryName(OS.GetExecutablePath()); } catch { }
        return string.IsNullOrEmpty(d) ? OS.GetUserDataDir() : d;
    }

    // File names of a native library on this OS (Unity's Linux players ship lib<name>.so).
    static IEnumerable<string> NativeLibFileNames(string name)
    {
        if (OperatingSystem.IsWindows()) { yield return name + ".dll"; yield break; }
        if (IsAndroid) yield break;
        if (OperatingSystem.IsMacOS()) { yield return "lib" + name + ".dylib"; yield return name + ".bundle"; yield break; }
        yield return "lib" + name + ".so";
        yield return name + ".so";
    }

    // RustNative candidates: next to the binary, then the client and server installs (Plugins/x86_64 or Plugins/).
    internal static IEnumerable<string> RustNativeCandidates(string serverRoot, string clientRoot)
    {
        if (IsArmDesktop) yield break;   // an ARM64 process can't load the x86_64-only library
        foreach (var f in NativeLibFileNames("RustNative"))
        {
            yield return Path.Combine(PlatformExeDir(), f);
    foreach (var (root, data) in new[] { (clientRoot, "RustClient_Data"), (serverRoot, "RustDedicated_Data") })
    {
        if (string.IsNullOrEmpty(root)) continue;
        yield return Path.Combine(root, data, "Plugins", "x86_64", f);
        yield return Path.Combine(root, data, "Plugins", f);
        // ferrite installs keep the native next to their binaries (bin\<rid> / bin)
        foreach (var rid in new[] { "win-x64", "linux-x64" })
            yield return Path.Combine(root, "bin", rid, f);
        yield return Path.Combine(root, "bin", f);
    }
        }
    }

    static string FindRustNative(string serverRoot, string clientRoot)
    {
        foreach (var p in RustNativeCandidates(serverRoot, clientRoot))
            if (File.Exists(p)) return p;
        return null;
    }

    static string RustNativeHint => IsAndroid ? "the procedural generator is not available on Android"
        : IsArmDesktop ? "procedural generation (and river shaping) needs an x86_64 (Intel/AMD) PC — Rust's terrain generator library only exists for x86_64, not ARM. Maps generated on a PC open and edit normally here"
        : OperatingSystem.IsWindows() ? "RustNative.dll not found in the client folder"
        : "libRustNative.so not found — set a Linux Rust dedicated server folder (Preferences ▸ Folders) or copy libRustNative.so next to RustBuild";

    // Linux server binary has no .exe suffix.
    static bool IsServerFolder(string dir) => !string.IsNullOrEmpty(dir)
        && (File.Exists(Path.Combine(dir, "RustDedicated.exe")) || File.Exists(Path.Combine(dir, "RustDedicated")));

    static IEnumerable<string> FmodCandidates()
    {
        if (OperatingSystem.IsWindows()) { yield return Path.Combine(PlatformExeDir(), "fmod.dll"); yield break; }
        if (IsAndroid) yield break;
        foreach (var f in new[] { "libfmod.so", "libfmod.so.13", "libfmod.so.14" })
        {
            yield return Path.Combine(PlatformExeDir(), f);
            yield return Path.Combine("/usr/lib", f);
            yield return Path.Combine("/usr/local/lib", f);
        }
    }

    static (ulong avail, ulong total) PlatformMemory()
    {
        try
        {
            if (!File.Exists("/proc/meminfo")) return (0, 0);
            ulong total = 0, avail = 0, free = 0; bool known = false;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !ulong.TryParse(parts[1], out var kb)) continue;
                if (parts[0] == "MemTotal:") total = kb * 1024;
                else if (parts[0] == "MemAvailable:") { avail = kb * 1024; known = true; }
                else if (parts[0] is "MemFree:" or "Buffers:" or "Cached:") free += kb * 1024;   // systems without MemAvailable (WSL 1)
            }
            return (known ? avail : free, total);
        }
        catch { return (0, 0); }
    }

    // Rust client folders worth trying when none is configured (first run).
    static IEnumerable<string> PlatformClientRootCandidates()
    {
        if (IsAndroid)
        {
            foreach (var b in new[] { "/storage/emulated/0", "/sdcard" })
            {
                yield return Path.Combine(b, "Rust");
                yield return Path.Combine(b, "RustBuild", "Rust");
                yield return Path.Combine(b, "Download", "Rust");
            }
            yield break;
        }
        var libs = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            // Windows Steam: install path from the registry (HKCU SteamPath / HKLM InstallPath), else the default folder
            try { if (Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") is string sp) libs.Add(sp.Replace('/', '\\')); } catch { }
            try { if (Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")?.GetValue("InstallPath") is string ip) libs.Add(ip); } catch { }
            string pf86 = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(pf86)) libs.Add(Path.Combine(pf86, "Steam"));
        }
        else if (IsLinux)
        {
            string home = System.Environment.GetEnvironmentVariable("HOME") ?? "";
            libs.AddRange(new[]
            {
                Path.Combine(home, ".steam", "steam"), Path.Combine(home, ".local", "share", "Steam"),
                Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
            });
        }
        else yield break;
        // extra Steam library folders: libraryfolders.vdf  "path"  "/mnt/games/SteamLibrary"
        foreach (var s in libs.ToArray())
        {
            string vdf = Path.Combine(s, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (var line in File.ReadLines(vdf))
                {
                    var t = line.Trim();
                    if (!t.StartsWith("\"path\"")) continue;
                    var q = t.Split('"', StringSplitOptions.RemoveEmptyEntries);
                    if (q.Length >= 3) libs.Add(OperatingSystem.IsWindows() ? q[^1].Replace("\\\\", "\\") : q[^1].Replace("\\\\", "/"));
                }
            }
            catch { }
        }
        foreach (var l in libs) yield return Path.Combine(l, "steamapps", "common", "Rust");
    }

    static string PlatformClientRoot()
    {
        // A Unity install (Bundles\) is preferred — its content can be read; a Ferrite install (data\content\)
        // is detected too, so the editor boots and explains that .fpack content is not supported yet. (ClientLayout.cs)
        foreach (var c in PlatformClientRootCandidates())
            if (ClientLayout.IsUnity(c)) return c;
        foreach (var c in PlatformClientRootCandidates())
            if (ClientLayout.IsFerrite(c)) return c;
        return null;
    }

    // Start of _Ready. Android: request the manifest's dangerous permissions (MANAGE_EXTERNAL_STORAGE opens the
    // "All files access" screen) so the Rust client folder on shared storage can be read.
    void PlatformInit()
    {
        if (!IsAndroid) return;
        try
        {
            var granted = OS.GetGrantedPermissions();
            GD.Print($"[platform] android granted: {string.Join(",", granted)}");
            if (Array.IndexOf(granted, "android.permission.MANAGE_EXTERNAL_STORAGE") < 0) OS.RequestPermissions();
        }
        catch (Exception e) { GD.Print($"[platform] permission request failed: {e.Message}"); }
    }

}
