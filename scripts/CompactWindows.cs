using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace RustBuild;

// Compact windows (ui41): every floating window (MakeFloating) is tidied once it is built.
//   • Status lines (the window's status / message label): only a one-line summary stays in the window (first line, cut at a
//     sentence or word near 110 characters, "(see console)" when something was left out). The full text goes to the console
//     (Help ▸ Console) when the window had not printed it already, and is the label's tooltip; clicking the line opens the console.
//   • Long help paragraphs (wrapped labels over 150 characters when the window opens, or when a mode switch rewrites them): the first
//     sentence stays, the whole text becomes the tooltip (ⓘ marks it).
// Content windows (console, statistics, help, logs, previews) are left alone.
public partial class Main
{
    sealed class CompactLabel { public Label L; public bool Help; public string Tag, Shown, Full, Tip0; }
    readonly List<CompactLabel> _compactWindowsLbls = new();
    bool _compactWindowsTickOn, _compactWindowsOff;   // _compactWindowsOff: verifier shows the original texts (before / after sizes)
    static FieldInfo[] _compactWindowsStatusFields;
    const int CompactWindowsStatusMax = 110, CompactWindowsHelpMin = 150;
    static readonly HashSet<string> CompactWindowsSkipWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        "Console", "Map Statistics", "How To", "What's New", "Keyboard Shortcuts", "AI Assistant Activity", "Undo History", "Benchmark results",
        "Map Data", "Prefab ID History", "Compare Bundles", "Job Editor",
    };
    static readonly HashSet<string> CompactWindowsSkipFields = new() { "_status", "_upStatus", "_jeStatus" };

    static FieldInfo[] CompactWindowsStatusFields() => _compactWindowsStatusFields ??= typeof(Main)
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .Where(f => f.FieldType == typeof(Label) && !CompactWindowsSkipFields.Contains(f.Name) && System.Text.RegularExpressions.Regex.IsMatch(f.Name, "(?i)status|msg|verdict|stats$|warn$|^_nzList$|^_(sk|spr|spr40|skPub)Note$|^_demNoteLbl$"))
        .ToArray();

    // MakeFloating hook (deferred: some windows add their content after MakeFloating). Windows that rebuild their content are
    // scanned again every half second while open.
    readonly List<(PanelContainer p, string title)> _compactWindowsWins = new();
    double _compactWindowsScanAt;
    void CompactWindowsTidyWindow(PanelContainer panel, string title)
    {
        if (panel == null || !IsInstanceValid(panel) || CompactWindowsSkipWindows.Contains(title ?? "")) return;
        _compactWindowsWins.Add((panel, title));
        CompactWindowsScan(panel, title);
        if (!_compactWindowsTickOn) { _compactWindowsTickOn = true; GetTree().ProcessFrame += CompactWindowsTick; }
        CompactWindowsTick();
    }

    void CompactWindowsScan(PanelContainer panel, string title)
    {
        var mine = new HashSet<Label>();
        foreach (var f in CompactWindowsStatusFields())
            if (f.GetValue(this) is Label l && IsInstanceValid(l) && !l.HasMeta("ui41") && panel.IsAncestorOf(l)) { l.SetMeta("ui41", 1); CompactWindowsTrack(l, false, title); mine.Add(l); }
        foreach (var l in panel.FindChildren("*", "Label", true, false).OfType<Label>())
        {
            if (l.HasMeta("ui41")) continue;
            l.SetMeta("ui41", 0);
            if (l.AutowrapMode == TextServer.AutowrapMode.Off || (l.Text ?? "").Length < CompactWindowsHelpMin) continue;
            if (l.GetParent() is Container c && c.Name == "TitleBar") continue;
            l.SetMeta("ui41", 2);
            CompactWindowsTrack(l, true, title);
        }
    }

    void CompactWindowsTrack(Label l, bool help, string tag) => _compactWindowsLbls.Add(new CompactLabel { L = l, Help = help, Tag = tag, Shown = null, Tip0 = l.TooltipText ?? "" });

    void CompactWindowsTick()
    {
        double now = NowS;
        if (now >= _compactWindowsScanAt)
        {
            _compactWindowsScanAt = now + 0.5;
            _compactWindowsWins.RemoveAll(w => !IsInstanceValid(w.p));
            foreach (var (p, t) in _compactWindowsWins) if (p.IsVisibleInTree()) CompactWindowsScan(p, t);
        }
        CompactWindowsHold();
        for (int i = _compactWindowsLbls.Count - 1; i >= 0; i--)
        {
            var e = _compactWindowsLbls[i];
            if (!IsInstanceValid(e.L)) { _compactWindowsLbls.RemoveAt(i); continue; }
            if (_compactWindowsOff) { if (e.Full != null && e.L.Text == e.Shown) e.L.Text = e.Full; e.Shown = null; continue; }
            string t = e.L.Text ?? "";
            if (!e.Help)
            {
                // window status / debug text: the console only, so the window never changes size
                if (e.L.Visible) e.L.Visible = false;
                if (t == e.Full) continue;
                e.Full = t;
                if (t.Trim().Length > 0 && !CompactWindowsLogged(t)) GD.Print($"[{e.Tag}] {t}");
                continue;
            }
            if (t == e.Shown) continue;
            e.Full = t;
            string s = e.Help ? CompactWindowsHelpShort(t) : CompactWindowsStatusShort(t);
            if (s == t) { e.Shown = t; if (!e.Help) { e.L.TooltipText = e.Tip0; e.L.MouseDefaultCursorShape = Control.CursorShape.Arrow; } continue; }
            if (!e.Help && !CompactWindowsLogged(t)) GD.Print($"[{e.Tag}] {t}");
            e.L.Text = e.Shown = s;
            e.L.TooltipText = e.Help ? t : t + "\n\n(click: open the console)";
            if (e.L.MouseFilter == Control.MouseFilterEnum.Ignore) e.L.MouseFilter = Control.MouseFilterEnum.Pass;
            if (!e.Help && !e.L.HasMeta("ui41click"))
            {
                e.L.SetMeta("ui41click", true);
                e.L.MouseFilter = Control.MouseFilterEnum.Stop;
                var lbl = e.L;
                lbl.GuiInput += ev => { if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left && lbl.Text.EndsWith("(see console)")) { if (_conWin == null || !_conWin.Visible) ToggleConsole(); else _conWin.MoveToFront(); } };
            }
            if (!e.Help) e.L.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
        }
    }

    // Windows never shrink while open: text that comes and goes, rows shown for
    // a moment, ResetSize calls: the window keeps the biggest size it had since it opened; closing or rolling it up lets
    // it fit its content again. The Inspector follows its selection on purpose and is left alone.
    readonly Dictionary<PanelContainer, Vector2> _winHold = new();
    void CompactWindowsHold()
    {
        foreach (var (p, _) in _compactWindowsWins)
        {
            if (!IsInstanceValid(p) || p == _insp) continue;
            if (!p.IsVisibleInTree() || RollIs(p)) { _winHold.Remove(p); continue; }
            var sz = p.Size;
            // a size the user dragged (WindowResize.cs) is theirs: follow it
            if (_winResizing == p || (_winSize != null && _winSize.ContainsKey(p.Name))) { _winHold[p] = sz; continue; }
            if (!_winHold.TryGetValue(p, out var h)) { _winHold[p] = sz; continue; }
            // never hold a window above the caps (WindowCaps.cs): CapWindowHeight shrank it and this grew it back every
            // 4th frame, so a window over 85 % of the canvas height flickered between the two sizes (UiFitScreen.cs)
            h = new Vector2(Mathf.Min(h.X, MaxWinW(p)), Mathf.Min(h.Y, MaxWinH()));
            var want = new Vector2(Mathf.Max(h.X, sz.X), Mathf.Max(h.Y, sz.Y));
            if (want != sz) p.Size = want;
            _winHold[p] = want;
        }
    }

    // Was this text (or a line holding it) printed in the last moments? Then the console already has it.
    bool CompactWindowsLogged(string t)
    {
        string key = t.Trim(); if (key.Length > 400) key = key[..400];
        foreach (var q in _logQueue) if (q.Text.Contains(key)) return true;
        for (int i = _log.Count - 1, n = 0; i >= 0 && n < 60; i--, n++) if (_log[i].Text.Contains(key)) return true;
        return false;
    }

    static string CompactWindowsCut(string s, int max)
    {
        if (s.Length <= max) return s;
        int cut = -1;
        foreach (var sep in new[] { " | ", ". ", "; ", " — ", ": ", ", " }) { int k = s.LastIndexOf(sep, max - 1, StringComparison.Ordinal); if (k > max / 2) { cut = k + (sep == ". " || sep == "; " ? 1 : 0); break; } }
        if (cut < 0) { cut = s.LastIndexOf(' ', max - 1); if (cut < max / 2) cut = max - 1; }
        return s[..cut].TrimEnd(',', ';', ':', ' ', '—') + (s[cut - 1] == '.' ? "" : "…");
    }

    static string CompactWindowsStatusShort(string t)
    {
        t = (t ?? "").Trim();
        if (t.Length == 0) return "";
        var lines = t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string first = lines.Length > 0 ? lines[0] : t;
        if (lines.Length == 1 && first.Length <= CompactWindowsStatusMax + 15) return t;
        return CompactWindowsCut(first, CompactWindowsStatusMax) + " (see console)";
    }

    static string CompactWindowsHelpShort(string t)
    {
        t = (t ?? "").Trim();
        if (t.Length < CompactWindowsHelpMin) return t;
        string first = t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? t;
        int dot = -1;
        for (int k = first.IndexOf(". ", StringComparison.Ordinal); k >= 0; k = first.IndexOf(". ", k + 1, StringComparison.Ordinal)) { if (k >= 25) { dot = k + 1; break; } }
        string s = dot > 0 ? first[..dot] : first;
        if (s.Length > 120) s = CompactWindowsCut(s, 120);
        return s.TrimEnd() + "  ⓘ";
    }

    // Verifier: minimum size of some windows with the original texts and with the tidied ones (windows stay open).
    string _compactWindowsCmp = "idle";
    async System.Threading.Tasks.Task CompactWindowsSizeCmp(string keys)
    {
        var lines = new List<string>();
        async System.Threading.Tasks.Task Frames(int n) { for (int f = 0; f < n; f++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
        foreach (var key in keys.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var before = new HashSet<Control>(WindowTourOpenWindows());
            var r = DebugUiOpen(key);
            await Frames(4);
            var p = WindowTourOpenWindows().FirstOrDefault(x => !before.Contains(x)) ?? WindowTourOpenWindows().FirstOrDefault(x => WindowTourTitle(x).Contains(key, StringComparison.OrdinalIgnoreCase));
            if (p == null) { lines.Add($"{key}: no window ({r})"); continue; }
            int Chars() => p.FindChildren("*", "Label", true, false).OfType<Label>().Where(l => l.IsVisibleInTree()).Sum(l => (l.Text ?? "").Length);
            float TextH() => p.FindChildren("*", "Label", true, false).OfType<Label>().Where(l => l.IsVisibleInTree() && l.HasMeta("ui41") && (int)l.GetMeta("ui41") > 0).Sum(l => l.Size.Y);
            _compactWindowsOff = true; CompactWindowsTick(); await Frames(3);
            var a = p.GetCombinedMinimumSize(); int ca = Chars(); float ha = TextH();
            _compactWindowsOff = false; CompactWindowsTick(); await Frames(3);
            var b = p.GetCombinedMinimumSize(); int cb = Chars(); float hb = TextH();
            lines.Add($"{WindowTourTitle(p)}: min {a.X:0}x{a.Y:0} -> {b.X:0}x{b.Y:0}, text {ca} -> {cb} chars, tidied lines {ha:0} -> {hb:0} px");
        }
        _compactWindowsCmp = "done | " + string.Join(" | ", lines);
        GD.Print("[compactui] sizes " + _compactWindowsCmp);
    }

}
