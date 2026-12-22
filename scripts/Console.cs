using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Messages are pop-up notices only: one stack of non-blocking
// toasts at the top centre (stacking, auto-fade, never takes input). Everything that used to write status text into the
// Prefab Library's label (_status, ~100 call sites) is picked up here and shown as a notice; MemCap and co-op join/leave
// popups use the same stack. Help ▸ Console keeps a capped log of every notice plus every GD.Print / error / warning
// (an OS logger, thread-safe queue drained on the main thread) with level + text filter, copy and clear.
public partial class Main
{
    // ---------------------------------------------------------------- log capture
    public const int LogInfo = 0, LogNotice = 1, LogWarn = 2, LogError = 3;
    const int LogCap = 5000;
    sealed class LogEntry { public string Time; public int Level; public string Text; }
    static readonly ConcurrentQueue<LogEntry> _logQueue = new();
    readonly List<LogEntry> _log = new();
    static ConsoleLogger _consoleLogger;
    ServerSpawnsTicker _ntTicker;

    internal static void EnqueueLog(int level, string msg)
    {
        if (string.IsNullOrEmpty(msg)) return;
        msg = msg.TrimEnd('\n', '\r');
        if (msg.StartsWith("[notice")) { int e = msg.IndexOf("] "); if (e > 0) { level = msg[7] != '!' ? LogNotice : msg[8] == '!' ? LogError : LogWarn; msg = msg[(e + 2)..]; } }
        _logQueue.Enqueue(new LogEntry { Time = DateTime.Now.ToString("HH:mm:ss"), Level = level, Text = msg });
    }

    // ReadyInner hook: start capturing before anything else prints.
    void ConsoleInit()
    {
        if (_consoleLogger == null) { _consoleLogger = new ConsoleLogger(); OS.AddLogger(_consoleLogger); }
        if (_ntTicker == null) { _ntTicker = new ServerSpawnsTicker { Name = "NoticeTicker", OnTick = NoticeTick }; AddChild(_ntTicker); }
    }

    void DrainLog()
    {
        List<LogEntry> fresh = null;
        while (_logQueue.TryDequeue(out var e)) (fresh ??= new()).Add(e);
        if (fresh == null) return;
        _log.AddRange(fresh);
        if (_log.Count > LogCap + 500) { _log.RemoveRange(0, _log.Count - LogCap); _conDirty = true; }   // trimmed in chunks: one console rebuild per 500 lines
        if (_conWin != null && _conWin.Visible) { if (_conDirty) ConRebuild(); else foreach (var e in fresh) ConAppend(e); }
        else if (fresh.Count > 0) _conDirty = true;
    }

    // ---------------------------------------------------------------- notices (toasts)
    sealed class Toast { public PanelContainer P; public Label L; public double Born, Until; public string Text; public bool Status; }
    CanvasLayer _ntLayer; VBoxContainer _ntStack;
    readonly List<Toast> _toasts = new();
    string _statusLast = "";   // last text routed from the library's old status label (verifiers read it)
    static double NowS => Time.GetTicksMsec() / 1000.0;
    static readonly Color[] NoticeColors = { new(0.55f, 0.72f, 0.95f), new(0.45f, 0.8f, 0.55f), new(0.95f, 0.7f, 0.25f), new(0.95f, 0.38f, 0.32f) };

    // level: LogInfo / LogNotice (default) / LogWarn / LogError. status: from the old status label (fast updates replace
    // the newest status notice instead of stacking).
    void Notify(string text, int level = LogNotice, Color? accent = null, bool status = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        text = text.Trim();
        double now = NowS;
        var last = _toasts.Count > 0 ? _toasts[^1] : null;
        if (last != null && last.Text == text) { last.Until = now + ToastLife(level, text); last.P.Modulate = Colors.White; return; }   // same message again: keep it up
        GD.Print((level >= LogError ? "[notice!!] " : level == LogWarn ? "[notice!] " : "[notice] ") + text);
        if (status && last != null && last.Status && (now - last.Born < 0.25 || (now - last.Born < 1.5 && SharedPrefix(last.Text, text) >= 8)))
        {   // rapid status updates (progress counters, hover hints): update in place
            last.Text = text; last.L.Text = text; last.Born = now; last.Until = now + ToastLife(level, text);
            ToastSize(last); return;
        }
        if (!EnsureNoticeLayer()) return;
        var col = accent ?? NoticeColors[Mathf.Clamp(level, 0, 3)];
        var p = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        p.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.07f, 0.085f, 0.11f, 0.94f), BorderColor = col, BorderWidthLeft = 4,
            ContentMarginLeft = 12, ContentMarginRight = 12, ContentMarginTop = 6, ContentMarginBottom = 6,
            CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4,
            ShadowColor = new Color(0, 0, 0, 0.35f), ShadowSize = 4,
        });
        var l = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = Control.MouseFilterEnum.Ignore };
        l.AddThemeFontSizeOverride("font_size", 14);
        l.AddThemeColorOverride("font_color", level >= LogWarn ? col.Lightened(0.45f) : new Color(0.9f, 0.93f, 0.97f));
        p.AddChild(l);
        _ntStack.AddChild(p);
        var t = new Toast { P = p, L = l, Born = now, Until = now + ToastLife(level, text), Text = text, Status = status };
        ToastSize(t);
        _toasts.Add(t);
        while (_toasts.Count > 6) DropToast(_toasts[0]);
    }

    static int SharedPrefix(string a, string b) { int n = 0; while (n < a.Length && n < b.Length && a[n] == b[n]) n++; return n; }
    static double ToastLife(int level, string text) => (level >= LogError ? 8.0 : level == LogWarn ? 6.0 : 4.0) + Math.Min(4.0, text.Length / 40.0);

    void ToastSize(Toast t)
    {
        var f = t.L.GetThemeFont("font");
        float w = f != null ? f.GetStringSize(t.Text, HorizontalAlignment.Left, -1, 14).X + 4f : 400f;
        float max = Mathf.Min(620f, GetViewport().GetVisibleRect().Size.X - 60f);
        t.L.CustomMinimumSize = new Vector2(Mathf.Clamp(w, 60f, max), 0);
    }

    void DropToast(Toast t) { _toasts.Remove(t); if (GodotObject.IsInstanceValid(t.P)) t.P.QueueFree(); }

    bool EnsureNoticeLayer()
    {
        if (_ntStack != null && GodotObject.IsInstanceValid(_ntStack)) return true;
        _ntLayer = new CanvasLayer { Name = "Notices", Layer = 12 };
        AddChild(_ntLayer);
        _ntStack = new VBoxContainer { Name = "NoticeStack", MouseFilter = Control.MouseFilterEnum.Ignore };
        _ntStack.AddThemeConstantOverride("separation", 6);
        _ntStack.SetAnchorsPreset(Control.LayoutPreset.CenterTop);
        _ntStack.GrowHorizontal = Control.GrowDirection.Both;
        _ntStack.OffsetTop = 58;
        _ntLayer.AddChild(_ntStack);
        return true;
    }

    void NoticeTick(double delta)
    {
        DrainLog();
        if (_status != null && _status.Text.Length > 0)
        {   // old status label (hidden): every write becomes a notice; cleared so a repeat of the same text shows again
            _statusLast = _status.Text;
            _status.Text = "";
            bool err = _statusLast.StartsWith("Can't") || _statusLast.Contains("failed") || _statusLast.StartsWith("cannot") || _statusLast.Contains("ERROR");
            Notify(_statusLast, err ? LogWarn : LogNotice, null, true);
        }
        double now = NowS;
        for (int i = _toasts.Count - 1; i >= 0; i--)
        {
            var t = _toasts[i];
            if (!GodotObject.IsInstanceValid(t.P)) { _toasts.RemoveAt(i); continue; }
            double left = t.Until - now;
            if (left <= 0) { DropToast(t); continue; }
            t.P.Modulate = new Color(1, 1, 1, (float)Math.Clamp(left / 0.6, 0, 1));
        }
        if (_ntLayer != null && GodotObject.IsInstanceValid(_ntLayer)) _ntLayer.Visible = _toasts.Count > 0;
        PlayCoordTick();   // ToolReadout.cs
        WinResizeTick();   // WindowResize.cs
    }

    // ---------------------------------------------------------------- Help ▸ Console
    PanelContainer _conWin; RichTextLabel _conText; OptionButton _conLevel; LineEdit _conFilter; CheckBox _conFollow; Label _conCount;
    bool _conDirty;
    static readonly string[] ConLevelNames = { "All messages", "Notices", "Warnings + errors", "Errors only" };
    static readonly string[] ConLevelTags = { "", "notice", "warn", "error" };
    static readonly string[] ConLevelColors = { "#c9d3df", "#8fe0a0", "#ffc566", "#ff7a6e" };

    void ToggleConsole()
    {
        if (_conWin == null) BuildConsole();
        _conWin.Visible = !_conWin.Visible;
        if (_conWin.Visible) { _conWin.MoveToFront(); ConRebuild(); }
    }

    void BuildConsole()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _conWin = new PanelContainer { Name = "ConsoleWin", Visible = false, Position = new Vector2(Mathf.Max(8, vs.X * 0.5f - 380), Mathf.Max(60, vs.Y - 520)) };
        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 6);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        _conLevel = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Which messages to list" };
        foreach (var n in ConLevelNames) _conLevel.AddItem(n);
        _conLevel.ItemSelected += _ => ConRebuild();
        _conFilter = new LineEdit { PlaceholderText = "Filter text…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClearButtonEnabled = true };
        _conFilter.TextChanged += _ => ConRebuild();
        _conFollow = new CheckBox { Text = "Follow", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Keep scrolled to the newest message" };
        var copy = new Button { Text = "Copy", FocusMode = Control.FocusModeEnum.None, TooltipText = "Copy the listed messages to the clipboard" };
        copy.Pressed += () => { DisplayServer.ClipboardSet(string.Join("\n", ConVisible().Select(e => $"{e.Time} {(e.Level > 0 ? ConLevelTags[e.Level] + ": " : "")}{e.Text}"))); Notify("Console copied to the clipboard"); };
        var clear = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Empty the log" };
        clear.Pressed += () => { _log.Clear(); ConRebuild(); };
        row.AddChild(_conLevel); row.AddChild(_conFilter); row.AddChild(_conFollow); row.AddChild(copy); row.AddChild(clear);
        v.AddChild(row);
        _conText = new RichTextLabel
        {
            Name = "ConsoleText", BbcodeEnabled = true, ScrollActive = true, ScrollFollowing = true, SelectionEnabled = true, ContextMenuEnabled = true,
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(740, Mathf.Clamp(vs.Y - 300, 220, 420)), SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        _conText.AddThemeFontSizeOverride("normal_font_size", 13);
        _conText.AddThemeFontSizeOverride("mono_font_size", 13);
        _conFollow.Toggled += on => _conText.ScrollFollowing = on;
        v.AddChild(_conText);
        _conCount = new Label { Modulate = new Color(1, 1, 1, 0.6f) };
        _conCount.AddThemeFontSizeOverride("font_size", 12);
        v.AddChild(_conCount);
        _conWin.AddChild(v);
        MakeFloating(_conWin, "Console", 760, 0);
    }

    bool ConShows(LogEntry e)
    {
        int lv = _conLevel?.Selected ?? 0;
        if (lv == 1 && e.Level != LogNotice) return false;
        if (lv == 2 && e.Level < LogWarn) return false;
        if (lv == 3 && e.Level < LogError) return false;
        var f = (_conFilter?.Text ?? "").Trim();
        return f.Length == 0 || SearchMatch(e.Text, SearchTokens(f));
    }
    IEnumerable<LogEntry> ConVisible() => _log.Where(ConShows);

    string ConLine(LogEntry e)
    {
        string txt = e.Text.Replace("[", "[lb]");
        string tag = e.Level > 0 ? $"{ConLevelTags[e.Level].ToUpperInvariant()}  " : "";
        return $"[color=#6f7a88]{e.Time}[/color]  [color={ConLevelColors[e.Level]}]{tag}{txt}[/color]\n";
    }

    void ConAppend(LogEntry e)
    {
        if (_conText == null || !ConShows(e)) return;
        _conText.AppendText(ConLine(e));
        ConCount();
    }

    void ConRebuild()
    {
        _conDirty = false;
        if (_conText == null) return;
        var sb = new System.Text.StringBuilder();
        foreach (var e in ConVisible()) sb.Append(ConLine(e));
        _conText.Clear();
        _conText.AppendText(sb.ToString());
        if (_conFollow?.ButtonPressed != false) _conText.ScrollToLine(Math.Max(0, _conText.GetLineCount() - 1));
        ConCount();
    }

    void ConCount() { if (_conCount != null) _conCount.Text = $"{_conText.GetParagraphCount() - 1} shown · {_log.Count} kept (newest {LogCap})"; }

    // ---------------------------------------------------------------- multi-word search ("generator static" = both words, any order)
    static string[] SearchTokens(string f) => (f ?? "").ToLowerInvariant().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
    static bool SearchMatch(string hay, string[] tokens)
    {
        if (tokens == null || tokens.Length == 0) return true;
        if (string.IsNullOrEmpty(hay)) return false;
        foreach (var t in tokens) if (hay.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    // ---------------------------------------------------------------- Help ▸ How To
    const string HowToUrl = "https://bmgjet.com/rustbuild/";
    void OpenHowTo() => HowToOpen(null);   // HowToUi.cs: built-in, works offline


}

// OS logger feeding Help ▸ Console (called from any thread: only enqueues).
public partial class ConsoleLogger : Logger
{
    public override void _LogMessage(string message, bool error) => Main.EnqueueLog(error ? Main.LogError : Main.LogInfo, message);
    public override void _LogError(string function, string file, int line, string code, string rationale, bool editorNotify, int errorType, Godot.Collections.Array<ScriptBacktrace> scriptBacktraces)
    {
        string msg = string.IsNullOrEmpty(rationale) ? code : rationale;
        if (!string.IsNullOrEmpty(file)) msg += $"  ({System.IO.Path.GetFileName(file)}:{line})";
        Main.EnqueueLog(errorType == (int)ErrorType.Warning ? Main.LogWarn : Main.LogError, msg);
    }
}
