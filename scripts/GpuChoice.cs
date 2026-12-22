using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace RustBuild;

// Preferences ▸ Graphics ▸ System ▸ Graphics card: laptops with an integrated and a dedicated GPU. Godot picks the
// dedicated one by itself (highest device type score); this lets the user force one. Godot can only choose the device at
// start (--gpu-index N, Vulkan / Direct3D 12; OpenGL leaves it to Windows / the GPU driver's own settings), so a chosen card
// is remembered in the prefs (gfx2/gpuIndex) and the editor restarts itself with --gpu-index once at start when it was
// not started with it. The list of cards is what Godot itself sees: Detect runs this exe with --verbose --gpu-index 999
// --rb-gpu-probe (the engine prints its device list, the probe quits at once) and reads the "#N: vendor name" lines;
// when that prints nothing (no console output), Windows' list of display adapters is shown instead.
// Also "Decode textures on the CPU" (Textures): block-compressed game textures (DXT / BC4-7) are decoded to plain RGBA
// before they reach the GPU, for drivers that draw block-compressed textures as noise (needs much more video memory).
public partial class Main
{
    const string GpuProbeArg = "--rb-gpu-probe";
    static bool DdsCpuDecode;   // TopNavigation.cs DdsLoad: decode block-compressed textures on the CPU

    // Hook (_Ready, first thing): the probe instance only lets the engine print its devices.
    bool GpuProbeQuit()
    {
        if (!OS.GetCmdlineArgs().Contains(GpuProbeArg)) return false;
        GD.Print($"[gpuprobe] in use: {RenderingServer.GetVideoAdapterVendor()} {RenderingServer.GetVideoAdapterName()} ({RenderingServer.GetCurrentRenderingDriverName()})");
        OS.Kill(OS.GetProcessId());
        return true;
    }

    static int GpuPrefIndex()
    {
        var cf = new ConfigFile();
        return cf.Load(PrefsPath) == Error.Ok ? (int)(long)cf.GetValue("gfx2", "gpuIndex", -1L) : -1;
    }
    static bool GpuArgGiven => OS.GetCmdlineArgs().Any(a => a == "--gpu-index" || a.StartsWith("--gpu-index="));
    static bool GpuDriverCanChoose => RenderingServer.GetCurrentRenderingDriverName() is "vulkan" or "d3d12";

    // Hook (_Ready, after the crash marker): a chosen card and no --gpu-index on the command line → restart once with it.
    bool GpuBootRelaunch()
    {
        if (Cli.Active || OS.HasFeature("web") || OS.HasFeature("android")) return false;
        int want = GpuPrefIndex();
        if (want < 0 || GpuArgGiven || !GpuDriverCanChoose) return false;
        var args = GpuRestartArgs(want);
        GD.Print($"[gpu] graphics card #{want} chosen in Preferences: restarting with --gpu-index {want}");
        try { OS.CreateInstance(args); } catch (Exception e) { GD.PrintErr("[gpu] restart: " + e.Message); return false; }
        CrashMarkClean("graphics card restart");
        OS.Kill(OS.GetProcessId());
        return true;
    }

    static string[] GpuRestartArgs(int index)
    {
        var a = CmRestartArgs(null).ToList();
        int cut = a.IndexOf("++"); var user = cut >= 0 ? a.Skip(cut).ToList() : new List<string>();
        if (cut >= 0) a = a.Take(cut).ToList();
        for (int i = a.Count - 1; i >= 0; i--)
        {
            if (a[i] == "--gpu-index") { a.RemoveAt(i); if (i < a.Count) a.RemoveAt(i); }
            else if (a[i].StartsWith("--gpu-index=")) a.RemoveAt(i);
        }
        if (index >= 0) { a.Add("--gpu-index"); a.Add(index.ToString()); }
        a.AddRange(user);
        return a.ToArray();
    }

    // ------------------------------------------------------------------ device list
    sealed class GpuDev { public int Index; public string Name; public string Type; public bool Present = true; }
    List<GpuDev> _gpuDevs; bool _gpuFromWindows; Task<(List<GpuDev>, bool)> _gpuScan;
    static readonly Regex GpuLine = new(@"#(\d+):\s*(.+?)\s+-\s+(Supported|Unsupported),\s*(.+)$", RegexOptions.Compiled);

    static (List<GpuDev>, bool fromWindows) GpuDetect(string driver)
    {
        var list = new List<GpuDev>();
        try
        {
            string exe = OS.GetExecutablePath();
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (!OS.HasFeature("template")) { psi.ArgumentList.Add("--path"); psi.ArgumentList.Add(ProjectSettings.GlobalizePath("res://")); }
            foreach (var x in new[] { "--verbose", "--gpu-index", "999", "--rendering-driver", driver, "--rendering-method", "forward_plus", GpuProbeArg }) psi.ArgumentList.Add(x);
            using var p = System.Diagnostics.Process.Start(psi);
            var outT = p.StandardOutput.ReadToEndAsync(); var errT = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(45000)) { try { p.Kill(true); } catch { } }
            foreach (var line in (outT.Result + "\n" + errT.Result).Split('\n'))
            {
                var m = GpuLine.Match(line.Trim());
                if (m.Success && !m.Groups[4].Value.Contains("CPU") && !list.Any(d => d.Index == int.Parse(m.Groups[1].Value)))   // not Windows' software renderer
                    list.Add(new GpuDev { Index = int.Parse(m.Groups[1].Value), Name = m.Groups[2].Value.Trim(), Present = m.Groups[3].Value == "Supported", Type = m.Groups[4].Value.Trim() });
            }
        }
        catch (Exception e) { GD.Print("[gpu] probe: " + e.Message); }
        if (list.Count > 0) return (list, false);
        // fallback: Windows' display adapters (their order may differ from the engine's)
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var psi = new System.Diagnostics.ProcessStartInfo("powershell") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                foreach (var x in new[] { "-NoProfile", "-Command", "Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name }" }) psi.ArgumentList.Add(x);
                using var p = System.Diagnostics.Process.Start(psi);
                var txt = p.StandardOutput.ReadToEnd(); p.WaitForExit(15000);
                int i = 0;
                foreach (var n in txt.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0)) list.Add(new GpuDev { Index = i++, Name = n, Type = "" });
            }
        }
        catch { }
        return (list, true);
    }

    // ------------------------------------------------------------------ Preferences ▸ Graphics rows (GraphicsSettings.cs hook)
    OptionButton _gpuOpt; Label _gpuNote;
    void GpuPrefsRows(Action<string, Control, string> row, Func<Label> note)
    {
        var hb = new HBoxContainer(); hb.AddThemeConstantOverride("separation", 6);
        _gpuOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        hb.AddChild(_gpuOpt);
        var det = new Button { Text = "Detect", TooltipText = "List the graphics cards the engine can use (starts a hidden copy of Rust Build for a few seconds)" };
        det.Pressed += GpuStartDetect;
        hb.AddChild(det);
        row("Graphics card", hb, "Laptops with two GPUs: Automatic uses the dedicated one. Pick another to force it; Rust Build restarts with it (Vulkan and Direct3D 12; with OpenGL, Windows' graphics settings decide).");
        _gpuNote = note();
        var restart = new Button { Text = "Restart now with this card", FocusMode = Control.FocusModeEnum.None };
        restart.Pressed += () => { GpuSave(GpuSelected()); _quitRestartArgs = GpuRestartArgs(GpuSelected()); CrashMarkClean("graphics card restart"); FastQuit("graphics card", true); };
        row("", restart, "Saves the card chosen above and restarts Rust Build with it (unsaved map changes are lost).");
        _gpuOpt.ItemSelected += _ => { GpuSave(GpuSelected()); GpuFill(); };
        GpuFill();
    }

    // item ids are the card's index + 1 (0 = Automatic): an item added with id -1 gets its position as id instead
    int GpuSelected() => _gpuOpt == null || _gpuOpt.Selected < 0 ? -1 : (int)_gpuOpt.GetItemId(_gpuOpt.Selected) - 1;

    void GpuSave(int index)
    {
        var cf = new ConfigFile(); cf.Load(PrefsPath);
        cf.SetValue("gfx2", "gpuIndex", (long)index);
        cf.Save(PrefsPath);
        GD.Print($"[gpu] graphics card preference: {(index < 0 ? "automatic" : "#" + index)}");
    }

    void GpuFill()
    {
        if (_gpuOpt == null) return;
        int want = GpuPrefIndex();
        _gpuOpt.Clear();
        _gpuOpt.AddItem("Automatic (dedicated GPU first)", 0);
        if (_gpuDevs != null)
            foreach (var d in _gpuDevs) _gpuOpt.AddItem($"#{d.Index}: {d.Name}" + (d.Type.Length > 0 ? $" ({d.Type})" : "") + (d.Present ? "" : " — cannot show this window"), d.Index + 1);
        else if (want >= 0) _gpuOpt.AddItem($"#{want}", want + 1);
        int sel = 0;
        for (int i = 0; i < _gpuOpt.ItemCount; i++) if (_gpuOpt.GetItemId(i) == want + 1) sel = i;
        _gpuOpt.Select(sel);
        string now = $"In use: {RenderingServer.GetVideoAdapterVendor()} {RenderingServer.GetVideoAdapterName()} ({RenderingServer.GetCurrentRenderingDriverName()}, {(GpuArgGiven ? "chosen" : "automatic")}).";
        string drv = GpuDriverCanChoose ? "" : " With OpenGL the card cannot be chosen here: use Windows Settings ▸ Display ▸ Graphics, or switch the driver to Vulkan or Direct3D 12.";
        string src = _gpuDevs == null ? " Press Detect to list the cards." : _gpuFromWindows ? " (Windows' list: the numbers may not match the engine's order.)" : "";
        if (_gpuNote != null) _gpuNote.Text = now + drv + src + (want >= 0 && !GpuArgGiven ? " The chosen card is used from the next start." : "");
    }

    void GpuStartDetect()
    {
        if (_gpuScan != null) return;
        if (_gpuNote != null) _gpuNote.Text = "Detecting graphics cards…";
        string drv = RenderingServer.GetCurrentRenderingDriverName() is "d3d12" ? "d3d12" : "vulkan";
        _gpuScan = Task.Run(() => GpuDetect(drv));
        _gpuScan.ContinueWith(t => Callable.From(() =>
        {
            (_gpuDevs, _gpuFromWindows) = t.IsCompletedSuccessfully ? t.Result : (new List<GpuDev>(), true);
            _gpuScan = null;
            GD.Print($"[gpu] cards{(_gpuFromWindows ? " (Windows)" : "")}: " + string.Join("; ", _gpuDevs.Select(d => $"#{d.Index} {d.Name} {d.Type}")));
            GpuFill();
        }).CallDeferred());
    }

}
