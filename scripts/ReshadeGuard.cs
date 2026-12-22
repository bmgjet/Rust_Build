using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RustBuild;

// ReShade guard (Windows). ReShade's setup registers its Vulkan layer system-wide (HKLM/HKCU\SOFTWARE\Khronos\Vulkan\
// ImplicitLayers → C:\ProgramData\ReShade\ReShade64.json), so the Vulkan loader injects ReShade64.dll into EVERY Vulkan
// program, Rust Build included, even when the user never runs ReShade for it. Old versions (4.x) crash on Godot's device
//. Implicit layers obey the "disable_environment" variables of their
// manifest, but the loader reads them when the process creates its Vulkan instance, before any script runs, so the exe
// restarts itself once with them set (DISABLE_VK_LAYER_reshade_1=1 and VK_LOADER_LAYERS_DISABLE=*reshade*). A ReShade
// copied next to the exe (dxgi.dll / d3d12.dll / opengl32.dll / ReShade*.dll) can't be turned off from inside: a notice
// names the file. A crash during the very first start (before this code runs) is covered by the troubleshooting tip
// (--rendering-driver d3d12: ReShade's system-wide hook is Vulkan only).
public partial class Main
{
    const string ReshadeChildEnv = "RUSTBUILD_RESHADE_OFF";
    string _reshadeNote;

    // Hook (first line of _Ready). True = a restarted copy was launched; this process is ending, the caller returns.
    bool ReshadeGuard()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var layers = ReshadeVkLayers(out var envs);
            var mods = ReshadeModules();
            string drv = RenderingServer.GetCurrentRenderingDriverName();
            bool child = System.Environment.GetEnvironmentVariable(ReshadeChildEnv) == "1";
            if (layers.Count > 0 || mods.Count > 0)
                ReshadeLog($"[reshade] vulkan layers: {(layers.Count == 0 ? "none" : string.Join("; ", layers))} | loaded: {(mods.Count == 0 ? "none" : string.Join("; ", mods))} | driver={drv} restarted={child}");
            if (layers.Count > 0 && drv == "vulkan" && !child && OS.HasFeature("template") && ReshadeRelaunch(envs, drv))
            {
                ReshadeLog("[reshade] restarting with the ReShade Vulkan layer turned off");
                OS.Kill(OS.GetProcessId());   // nothing is loaded yet; the restarted copy takes over
                return true;
            }
            var injected = mods.Where(m => !IsSystemLayerPath(m)).ToList();
            if (injected.Count > 0)
                _reshadeNote = $"ReShade is loaded into Rust Build from {injected[0]}. Rust Build does not support ReShade and may crash: delete or rename that file (it was copied there by ReShade's setup).";
            else if (mods.Count > 0)
                _reshadeNote = "ReShade (installed for another game) is still hooked into Rust Build. If Rust Build crashes, use ReShade's setup to remove its Vulkan support, or choose Direct3D 12 in Preferences ▸ Graphics.";
            else if (child)
                ReshadeLog("[reshade] ReShade's Vulkan layer is off for this session");
            if (_reshadeNote != null)
            {
                ReshadeLog("[reshade] " + _reshadeNote);
                GetTree().CreateTimer(6.0).Timeout += () => { if (_reshadeNote != null) Notify(_reshadeNote, LogWarn); };
            }
        }
        catch (Exception e) { GD.Print("[reshade] check skipped: " + e.Message); }
        return false;
    }

    // ReShade Vulkan implicit layers registered on this PC; envs = every variable that turns them off.
    // RUSTBUILD_RESHADE_TEST_LAYER (manifest path) adds a fake entry for tests.
    static List<string> ReshadeVkLayers(out Dictionary<string, string> envs)
    {
        envs = new Dictionary<string, string>();
        var found = new List<string>();
        var manifests = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
                foreach (var sub in new[] { @"SOFTWARE\Khronos\Vulkan\ImplicitLayers", @"SOFTWARE\WOW6432Node\Khronos\Vulkan\ImplicitLayers" })
                    try
                    {
                        using var k = hive.OpenSubKey(sub);
                        if (k == null) continue;
                        foreach (var name in k.GetValueNames())
                            if (k.GetValue(name) is int v && v == 0) manifests.Add(name);   // 0 = enabled
                    }
                    catch { }
        }
        string test = System.Environment.GetEnvironmentVariable("RUSTBUILD_RESHADE_TEST_LAYER");
        if (!string.IsNullOrEmpty(test)) manifests.Add(test);
        foreach (var path in manifests.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (isReshade, dis) = ReshadeManifest(path);
            if (!isReshade) continue;
            found.Add(path);
            foreach (var kv in dis) envs[kv.Key] = kv.Value;
        }
        if (found.Count > 0)
        {
            envs.TryAdd("DISABLE_VK_LAYER_reshade_1", "1");
            string cur = System.Environment.GetEnvironmentVariable("VK_LOADER_LAYERS_DISABLE");
            envs["VK_LOADER_LAYERS_DISABLE"] = string.IsNullOrEmpty(cur) ? "*reshade*" : cur + ",*reshade*";
        }
        return found;
    }

    // Is this layer manifest ReShade's, and which variables disable it ("layer" or "layers" form of the JSON).
    static (bool, Dictionary<string, string>) ReshadeManifest(string path)
    {
        var dis = new Dictionary<string, string>();
        bool rs = path.Contains("reshade", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path)) return (rs, dis);
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            IEnumerable<System.Text.Json.JsonElement> layers =
                root.TryGetProperty("layers", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array ? arr.EnumerateArray()
                : root.TryGetProperty("layer", out var one) ? new[] { one } : Array.Empty<System.Text.Json.JsonElement>();
            foreach (var l in layers)
            {
                string name = l.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string lib = l.TryGetProperty("library_path", out var lp) ? lp.GetString() ?? "" : "";
                if (!(rs || name.Contains("reshade", StringComparison.OrdinalIgnoreCase) || lib.Contains("reshade", StringComparison.OrdinalIgnoreCase))) continue;
                rs = true;
                if (l.TryGetProperty("disable_environment", out var de) && de.ValueKind == System.Text.Json.JsonValueKind.Object)
                    foreach (var p in de.EnumerateObject()) dis[p.Name] = p.Value.ValueKind == System.Text.Json.JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
            }
        }
        catch { }
        return (rs, dis);
    }

    // ReShade DLLs loaded in this process (by name), plus proxy DLLs (dxgi/d3d*/opengl32/dinput8) sitting next to the exe.
    static List<string> ReshadeModules()
    {
        var hits = new List<string>();
        string exeDir = Path.GetDirectoryName(OS.GetExecutablePath()) ?? "";
        var proxies = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dxgi.dll", "d3d11.dll", "d3d12.dll", "opengl32.dll", "dinput8.dll", "vulkan-1.dll" };
        try
        {
            foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
            {
                string f = m.FileName ?? "", n = Path.GetFileName(f);
                bool local = string.Equals(Path.GetDirectoryName(f), exeDir, StringComparison.OrdinalIgnoreCase);
                if (n.Contains("reshade", StringComparison.OrdinalIgnoreCase) || (local && proxies.Contains(n))) hits.Add(f);
            }
        }
        catch { }
        return hits;
    }

    // Before Main's file logger exists: print, and append to the boot logger's rustbuild.log so bug reports show it.
    void ReshadeLog(string line)
    {
        GD.Print(line);
        try
        {
            string p = GetNodeOrNull("/root/BootLogger")?.Get("LogPath").AsString();
            if (!string.IsNullOrEmpty(p)) File.AppendAllText(p, line + "\n");
        }
        catch { }
    }

    static bool IsSystemLayerPath(string f) => f.Contains(@"\ProgramData\ReShade\", StringComparison.OrdinalIgnoreCase);

    // Start this exe again with the same arguments and the layer-disabling variables.
    static bool ReshadeRelaunch(Dictionary<string, string> envs, string driver)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(OS.GetExecutablePath()) { UseShellExecute = false, WorkingDirectory = System.Environment.CurrentDirectory };
            var args = OS.GetCmdlineArgs();
            foreach (var a in args) psi.ArgumentList.Add(a);
            if (!args.Any(a => a.StartsWith("--rendering-driver"))) { psi.ArgumentList.Add("--rendering-driver"); psi.ArgumentList.Add(driver); }   // same driver as this copy
            var user = OS.GetCmdlineUserArgs();
            if (user.Length > 0) { psi.ArgumentList.Add("++"); foreach (var a in user) psi.ArgumentList.Add(a); }
            foreach (var kv in envs) psi.Environment[kv.Key] = kv.Value;
            psi.Environment[ReshadeChildEnv] = "1";
            return System.Diagnostics.Process.Start(psi) != null;
        }
        catch (Exception e) { GD.Print("[reshade] restart failed: " + e.Message); return false; }
    }

}
