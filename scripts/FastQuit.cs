using Godot;
using System;
using System.Linq;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Quit closes at once. GetTree().Quit() freed the whole scene
// tree node by node (~87k nodes with a few monuments, meshes, materials, bundle caches) and then shut .NET down: 10.5 s
// on a 1000 map with 18 monuments. Nothing in that teardown needs to run — the OS reclaims the memory — so Quit (menu,
// window ✕, start screen) saves the prefs (window layout, keys), sends the co-op Bye, writes the log line and ends the
// process. Also: the start screen's Settings… button and the About credit line.
public partial class Main
{
    bool _quitting;

    public void FastQuit(string why, bool restart = false)
    {
        if (_quitting) return;
        _quitting = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { SavePrefs(); } catch (Exception e) { GD.PrintErr("[quit] prefs: " + e.Message); }
        try
        {
            if (CoopActive) CoopStop(_coopHost ? "the host closed the editor" : "left");
            while (_coopLinger.Count > 0 && sw.ElapsedMilliseconds < 400) { CoopLingerTick(); if (_coopLinger.Count > 0) OS.DelayMsec(10); }   // Bye frames on the wire
            foreach (var (t, _) in _coopLinger) try { t.DisconnectFromHost(); } catch { }
            _coopLinger.Clear();
        }
        catch (Exception e) { GD.PrintErr("[quit] co-op: " + e.Message); }
        GD.Print($"[quit] fast exit ({why}{(restart ? ", restart" : "")}): prefs + co-op {sw.ElapsedMilliseconds} ms; scene teardown skipped");
        try { if (LogFilePath != null) System.IO.File.AppendAllText(LogFilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] process exit (fast quit: {why})\n"); } catch { }
        DrvGuardExit();   // DriverGuard.cs: clean exit, next start uses the chosen driver
        CrashMarkClean(why);   // CrashDetection.cs: not a crash
        if (restart) RestartSelf(_quitRestartArgs ?? FullArgs());
        if (OS.HasFeature("web")) { GetTree().Quit(); return; }
        OS.Kill(OS.GetProcessId());
    }

    // The whole command line this copy was started with. (OS.GetCmdlineArgs leaves out what the engine used itself, --path too.)
    static string[] FullArgs()
    {
        var all = System.Environment.GetCommandLineArgs();
        return all.Length > 1 ? all[1..] : OS.GetCmdlineArgs();
    }

    static void RestartSelf(string[] args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(OS.GetExecutablePath()) { UseShellExecute = false, WorkingDirectory = System.Environment.CurrentDirectory };
            foreach (var a in args) psi.ArgumentList.Add(a);
            var p = System.Diagnostics.Process.Start(psi);
            GD.Print($"[quit] restarted as process {p?.Id}: {string.Join(" ", args)}");
            if (p != null) return;
        }
        catch (Exception e) { GD.PrintErr("[quit] restart: " + e.Message); }
        try { OS.CreateInstance(args); } catch (Exception e) { GD.PrintErr("[quit] restart: " + e.Message); }
    }

    // ---------------- start screen: Settings… ----------------
    CanvasLayer _prefsTopLayer;
    const float StartFootW = 150f;   // the start screen's bottom buttons share one width (Set Client Folder, Settings, Upload Map)
    void StartSettingsButton(HBoxContainer foot)
    {
        var b = new Button { Text = "Settings…", CustomMinimumSize = new Vector2(StartFootW, 0), TooltipText = "Preferences: Rust client folder, graphics, keys, camera, co-op…" };
        b.Pressed += OpenSettingsFromStart;
        foot.AddChild(b);
        var up = new Button { Text = "Upload Map…", CustomMinimumSize = new Vector2(StartFootW, 0), TooltipText = "Upload a .map file to the custom map hosting and get its download URL; the list of your uploaded maps" };
        up.Pressed += OpenUploadFromStart;
        foot.AddChild(up);
    }

    // Upload Map window over the start screen (the same layer as Preferences); back to the UI layer when the start screen closes.
    public void OpenUploadFromStart()
    {
        if (_upWin == null) UpBuildWindow();
        if (_prefsTopLayer == null) { _prefsTopLayer = new CanvasLayer { Name = "PrefsOverStart", Layer = 11 }; AddChild(_prefsTopLayer); }
        if (_upWin.GetParent() != _prefsTopLayer) _upWin.Reparent(_prefsTopLayer, false);
        if (_world == null) _upSrc.Selected = 1;   // no open map: upload a file
        _upWin.Visible = true; _upWin.MoveToFront(); UpUiRefresh();
        var vs = GetViewport().GetVisibleRect().Size;
        var sz = _upWin.GetCombinedMinimumSize();
        _upWin.Position = new Vector2(Mathf.Round(Mathf.Max(0, (vs.X - sz.X) * 0.5f)), Mathf.Round(Mathf.Max(32, (vs.Y - sz.Y) * 0.5f)));
        GD.Print("[start] upload map opened");
    }

    // The start screen is CanvasLayer 9, tool windows live on the UI layer (3): while it is up the Preferences window moves
    // to a layer above it, and back when the start screen closes.
    public void OpenSettingsFromStart()
    {
        if (_prefsPanel == null) BuildPreferencesPanel();
        if (_prefsTopLayer == null) { _prefsTopLayer = new CanvasLayer { Name = "PrefsOverStart", Layer = 11 }; AddChild(_prefsTopLayer); }
        if (_prefsPanel.GetParent() != _prefsTopLayer) _prefsPanel.Reparent(_prefsTopLayer, false);
        if (!_prefsPanel.Visible) OpenSettings(null);
        _prefsPanel.MoveToFront();
        var vs = GetViewport().GetVisibleRect().Size;
        var sz = _prefsPanel.GetCombinedMinimumSize();
        _prefsPanel.Position = new Vector2(Mathf.Round(Mathf.Max(0, (vs.X - sz.X) * 0.5f)), Mathf.Round(Mathf.Max(32, (vs.Y - sz.Y) * 0.5f)));
        GD.Print("[start] settings opened");
    }

    void PrefsLayerTick()
    {
        if (_prefsTopLayer == null || StartMenuVisible) return;
        if (_prefsPanel != null && _prefsPanel.GetParent() == _prefsTopLayer) _prefsPanel.Reparent(_uiLayer, false);   // start screen closed (map created / opened)
        if (_updWin != null && IsInstanceValid(_updWin) && _updWin.GetParent() == _prefsTopLayer) _updWin.Reparent(_uiLayer, false);
        if (_upWin != null && IsInstanceValid(_upWin) && _upWin.GetParent() == _prefsTopLayer) _upWin.Reparent(_uiLayer, false);
    }

    // ---------------- Help ▸ About ----------------
    const string BmgjetGitHub = "https://github.com/bmgjet";
    static void AboutCredits(System.Text.StringBuilder sb)
    {
        sb.Append($"  [color=#b9c7d6]Reference material is also taken from bmgjet's GitHub:[/color] [url={BmgjetGitHub}][color=#8fd1ff][u]{BmgjetGitHub}[/u][/color][/url]\n");
    }

}
