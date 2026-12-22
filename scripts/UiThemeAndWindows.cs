using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Batch 5 UI fixes (0.1 test build):
//  • version: one source (project.godot application/config/version) for the title bar, start screen and About
//  • theme: visible unticked check boxes / radio buttons / toggles everywhere (the default icons are dark grey on the
//    dark window background); patched into the default theme so every Control, popup menu and Tree uses them
//  • windows wide enough: a window whose scroll area needs to scroll sideways is widened to fit (up to the screen);
//    DebugWindowOverflow opens every window (all menu items, every tab) and reports any horizontal overflow
//  • View ▸ Overlays ▸ World Origin Marker: small unshaded red sphere at Vector3.zero (must stay under the terrain)
public partial class Main
{
    const string AppVersionDefault = "1.0.0-beta";
    public static bool ShotNoVersion;   // ShotsCapture.cs: website pictures show no version number
    public static string AppVersion
    {
        get
        {
            try { var v = ProjectSettings.GetSetting("application/config/version").AsString(); return string.IsNullOrWhiteSpace(v) ? AppVersionDefault : v; }
            catch { return AppVersionDefault; }
        }
    }
    // Edition: sent with the update check; EditionShown / EditionNote can name a custom build in the UI.
    public const string Edition = "Free", EditionShown = "";
    public const string EditionNote = "";
    public static string AppTitle => ShotNoVersion ? "Rust Build" : $"Rust Build {AppVersion}";

    // ================= theme: check boxes / radios / toggles =================
    const string UiBoxFill = "#161a20", UiBoxLine = "#b4c0d0", UiAccent = "#3b8de0", UiAccentLine = "#8cc0f2";
    static string Svg(int w, int h, string body, bool disabled) =>
        $"<svg xmlns='http://www.w3.org/2000/svg' width='{w}' height='{h}' viewBox='0 0 {w} {h}'><g opacity='{(disabled ? "0.45" : "1")}'>{body}</g></svg>";
    static string BoxOff => $"<rect x='1.75' y='1.75' width='12.5' height='12.5' rx='2.5' fill='{UiBoxFill}' stroke='{UiBoxLine}' stroke-width='1.5'/>";
    static string BoxOn => $"<rect x='1.75' y='1.75' width='12.5' height='12.5' rx='2.5' fill='{UiAccent}' stroke='{UiAccentLine}' stroke-width='1.5'/>" +
        "<path d='M4.4 8.2l2.4 2.5 4.9-5.3' fill='none' stroke='#ffffff' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/>";
    static string BoxMixed => $"<rect x='1.75' y='1.75' width='12.5' height='12.5' rx='2.5' fill='{UiAccent}' stroke='{UiAccentLine}' stroke-width='1.5'/>" +
        "<path d='M4.5 8h7' stroke='#ffffff' stroke-width='2' stroke-linecap='round'/>";
    static string RadioOff => $"<circle cx='8' cy='8' r='6.25' fill='{UiBoxFill}' stroke='{UiBoxLine}' stroke-width='1.5'/>";
    static string RadioOn => $"<circle cx='8' cy='8' r='6.25' fill='{UiBoxFill}' stroke='{UiAccentLine}' stroke-width='1.5'/><circle cx='8' cy='8' r='3.4' fill='{UiAccentLine}'/>";
    static string Toggle(bool on, bool knobRight) =>
        $"<rect x='1.75' y='1.75' width='30.5' height='14.5' rx='7.25' fill='{(on ? UiAccent : UiBoxFill)}' stroke='{(on ? UiAccentLine : UiBoxLine)}' stroke-width='1.5'/>" +
        $"<circle cx='{(knobRight ? 25 : 9)}' cy='9' r='4.6' fill='{(on ? "#ffffff" : UiBoxLine)}'/>";

    bool _uiThemeApplied;
    void ApplyUiTheme()
    {
        if (_uiThemeApplied) return;
        ModernThemeApply();   // InspectorModern.cs: rounded modern styles
        try
        {
            var th = ThemeDB.GetDefaultTheme();
            if (th == null) return;
            Texture2D T(string svg) => DpiTexture.CreateFromString(svg, 1f, 1f, new Godot.Collections.Dictionary());
            foreach (var type in new[] { "CheckBox", "PopupMenu" })
            {
                th.SetIcon("unchecked", type, T(Svg(16, 16, BoxOff, false)));
                th.SetIcon("checked", type, T(Svg(16, 16, BoxOn, false)));
                th.SetIcon("unchecked_disabled", type, T(Svg(16, 16, BoxOff, true)));
                th.SetIcon("checked_disabled", type, T(Svg(16, 16, BoxOn, true)));
                th.SetIcon("radio_unchecked", type, T(Svg(16, 16, RadioOff, false)));
                th.SetIcon("radio_checked", type, T(Svg(16, 16, RadioOn, false)));
                th.SetIcon("radio_unchecked_disabled", type, T(Svg(16, 16, RadioOff, true)));
                th.SetIcon("radio_checked_disabled", type, T(Svg(16, 16, RadioOn, true)));
            }
            th.SetIcon("unchecked", "Tree", T(Svg(16, 16, BoxOff, false)));
            th.SetIcon("checked", "Tree", T(Svg(16, 16, BoxOn, false)));
            th.SetIcon("indeterminate", "Tree", T(Svg(16, 16, BoxMixed, false)));
            th.SetIcon("unchecked_disabled", "Tree", T(Svg(16, 16, BoxOff, true)));
            th.SetIcon("checked_disabled", "Tree", T(Svg(16, 16, BoxOn, true)));
            th.SetIcon("indeterminate_disabled", "Tree", T(Svg(16, 16, BoxMixed, true)));
            foreach (var (suf, mir) in new[] { ("", false), ("_mirrored", true) })
            {
                th.SetIcon("unchecked" + suf, "CheckButton", T(Svg(34, 18, Toggle(false, mir), false)));
                th.SetIcon("checked" + suf, "CheckButton", T(Svg(34, 18, Toggle(true, !mir), false)));
                th.SetIcon("unchecked_disabled" + suf, "CheckButton", T(Svg(34, 18, Toggle(false, mir), true)));
                th.SetIcon("checked_disabled" + suf, "CheckButton", T(Svg(34, 18, Toggle(true, !mir), true)));
            }
            _uiThemeApplied = true;
        }
        catch (Exception ex) { GD.PrintErr($"[theme] check box icons not applied: {ex.Message}"); }
    }


    // ================= world origin marker =================
    bool _originMarkerOn = true;
    MeshInstance3D _originMarker;

    void SetOriginMarker(bool on)
    {
        _originMarkerOn = on;
        UpdateOriginMarker();
        GD.Print($"[view] world origin marker={on}");
        SavePrefs();
    }

    void UpdateOriginMarker()
    {
        bool want = _originMarkerOn && _world != null;
        if (want && _originMarker == null)
        {
            var mat = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                AlbedoColor = new Color(1f, 0.08f, 0.06f),
                DisableReceiveShadows = true,
            };
            _originMarker = new MeshInstance3D
            {
                Name = "WorldOriginMarker",
                Mesh = new SphereMesh { Radius = 2f, Height = 4f, RadialSegments = 24, Rings = 12, Material = mat },
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Position = Vector3.Zero,   // Unity (0,0,0) = Godot (0,0,0) (z-negation keeps the origin)
            };
            AddChild(_originMarker);   // not under the world / an instance: never picked, saved or box-selected
        }
        if (_originMarker != null && _originMarker.Visible != want) _originMarker.Visible = want;
    }


    float SampleTerrainHeightAt(float x, float z)
    {
        if (_cam == null) return float.NaN;
        return RayTerrain(new Vector3(x, 2000f, z), Vector3.Down, out var hit) ? hit.Y : float.NaN;
    }

    // ================= windows: no sideways scrolling =================
    // A window's scroll area that needs to scroll sideways widens its window by the overflow (capped at the screen width).
    // If widening does not make the scroll area wider (fixed-size layouts) it gives up on that one.

    readonly Dictionary<ScrollContainer, float> _hsLastW = new();
    readonly HashSet<ScrollContainer> _hsGiveUp = new();

    ulong _uiFitMs;
    void UiThemeAndWindowsTick()
    {
        UpdateOriginMarker();
        PrefsLayerTick();   // FastQuit.cs: Preferences opened over the start screen go back to the UI layer
        ulong fitNow = Time.GetTicksMsec();
        if (fitNow - _uiFitMs < 90) return;   // window fitting about 10 times a second (it was every 4th frame: 36 times at 144 fps)
        _uiFitMs = fitNow;
        foreach (var p in _floatPanels)
            if (GodotObject.IsInstanceValid(p) && p.Visible) { WinFlexOnOpen(p, fitNow); if (!_shrunk.Contains(p)) FitWindowWidth(p); CapWindowWidth(p); CapWindowHeight(p); }   // WindowCaps.cs; WindowShrinkReset.cs: a shrunk window scrolls sideways on purpose
        if (_prefsPanel != null && GodotObject.IsInstanceValid(_prefsPanel) && _prefsPanel.Visible && !_floatPanels.Contains(_prefsPanel)) FitWindowWidth(_prefsPanel);
    }

    static void WalkAll(Node n, Action<Node> f)
    {
        f(n);
        foreach (var c in n.GetChildren(true)) WalkAll(c, f);
    }

    // FitWindowWidth ran WalkAll over the whole window 10 times a second: the scroll areas and the labels in a VBoxContainer
    // of a window are listed once (in walk order) and listed again when the window's descendant count changes, a listed
    // node was freed, or 2 s passed (a label moved to another parent).
    sealed class Pf2FitCache { public int Count = -1; public ulong Ms; public readonly List<Control> Nodes = new(); }
    readonly Dictionary<PanelContainer, Pf2FitCache> _pf2Fit = new();
    List<Control> Pf2FitNodes(PanelContainer p)
    {
        if (!_pf2Fit.TryGetValue(p, out var pf2c)) { pf2c = new Pf2FitCache(); _pf2Fit[p] = pf2c; }
        var pf2Cache = pf2c;
        ulong now = Time.GetTicksMsec();
        int cnt = p.FindChildren("*", "", true, false).Count;   // one native call (internal children included, as in WalkAll)
        bool stale = cnt != pf2Cache.Count || now - pf2Cache.Ms >= 2000;
        if (!stale)
            foreach (var n in pf2Cache.Nodes) if (!GodotObject.IsInstanceValid(n)) { stale = true; break; }
        if (stale)
        {
            pf2Cache.Nodes.Clear();
            WalkAll(p, n => { if (n is ScrollContainer || (n is Label && n.GetParent() is VBoxContainer)) pf2Cache.Nodes.Add((Control)n); });
            pf2Cache.Count = cnt; pf2Cache.Ms = now;
        }
        return pf2Cache.Nodes;
    }

    const float WrapLabelAbove = 620f, WrapLabelWidth = 480f;
    void FitWindowWidth(PanelContainer p)
    {
        var vs = GetViewport().GetVisibleRect().Size;
        float maxW = MaxWinW(p);   // WindowCaps.cs: non-modal windows stop at 45 % of the screen (Bundle Explorer: 90 %)
        float grow = 0;
        bool wrapped = false;
        Action<Node> pf2Test = n =>
        {
            // a long one-line sentence in a full-width row made the whole window as wide as the sentence (Capture Region
            // was 1370 px): wrap it instead (Pf2FitNodes only lists the labels whose parent is a VBoxContainer)
            if (n is Label wl && wl.AutowrapMode == TextServer.AutowrapMode.Off && !wl.ClipText
                && wl.Text.Length > 60 && wl.IsVisibleInTree() && wl.GetCombinedMinimumSize().X > WrapLabelAbove)
            {
                wl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
                wl.CustomMinimumSize = new Vector2(WrapLabelWidth, wl.CustomMinimumSize.Y);
                wrapped = true;
                return;
            }
            if (n is not ScrollContainer sc || !sc.IsVisibleInTree() || _hsGiveUp.Contains(sc)) return;
            if (sc.HorizontalScrollMode != ScrollContainer.ScrollMode.Auto) return;
            var hb = sc.GetHScrollBar();
            if (hb == null || !hb.Visible) { _hsLastW.Remove(sc); return; }
            float over = (float)(hb.MaxValue - hb.Page);
            if (over < 1f) return;
            if (_hsLastW.TryGetValue(sc, out var lw) && sc.Size.X <= lw + 0.5f)
            {
                _hsGiveUp.Add(sc);
                GD.Print($"[ui] window '{p.Name}': scroll area {sc.Name} does not widen with its window (overflow {over:F0}px)");
                return;
            }
            _hsLastW[sc] = sc.Size.X;
            grow = Mathf.Max(grow, over + 2f);
        };
        foreach (var pf2n in Pf2FitNodes(p)) pf2Test(pf2n);
        if (wrapped) { p.Size = new Vector2(Mathf.Max(p.CustomMinimumSize.X, 1f), p.Size.Y); GD.Print($"[ui] window '{p.Name}': long text wrapped"); return; }   // shrinks back to its minimum
        if (grow <= 0 || p.Size.X >= maxW - 0.5f) return;
        float nw = Mathf.Min(p.Size.X + grow, maxW);
        p.CustomMinimumSize = new Vector2(nw, p.CustomMinimumSize.Y);
        p.Size = new Vector2(nw, p.Size.Y);
        if (p.Position.X + nw > vs.X) p.Position = new Vector2(Mathf.Max(0, vs.X - nw), p.Position.Y);
        GD.Print($"[ui] window '{p.Name}' widened to {nw:F0}px (no sideways scrolling)");
    }

    // ---- verifier: open every window (all menu items, every tab) and report horizontal overflow ----
    readonly List<string> _ovLog = new();
    bool _ovRunning;
    string _ovSummary = "";



    async System.Threading.Tasks.Task Frames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }

    // Issues of one open window: visible horizontal scroll bars (scroll areas, lists, trees, text boxes), window wider
    // than the screen or off its right edge, controls sticking out of the window, labels / buttons cut off with "…".
    List<string> WindowOverflowIssues(Node win)
    {
        var res = new List<string>();
        var vr = GetViewport().GetVisibleRect();
        Rect2 wr;
        if (win is Window gw)
        {
            if (!gw.Visible) return res;
            var mainSz = GetWindow().Size;
            var min = gw.GetContentsMinimumSize();
            if (gw.Size.X + 0.5f < min.X) res.Add($"dialog narrower than its contents ({gw.Size.X} < {min.X:F0})");
            wr = new Rect2(Vector2.Zero, gw.Size);
        }
        else if (win is Control wc)
        {
            wr = wc.GetGlobalRect();
            if (wr.Size.X > vr.Size.X + 1) res.Add($"wider than the screen ({wr.Size.X:F0} > {vr.Size.X:F0})");
            else if (wr.Size.X > 1240) res.Add($"very wide ({wr.Size.X:F0}px: needs scrolling at 125 % UI scale on 1366x768)");
            else if (wr.End.X > vr.End.X + 1 || wr.Position.X < vr.Position.X - 1) res.Add($"off screen x {wr.Position.X:F0}..{wr.End.X:F0}");
            WindowCapIssues(wc, wr, res);   // WindowCaps.cs
        }
        else return res;
        string Where(Node n)
        {
            var parts = new List<string>();
            for (var x = n; x != null && x != win && parts.Count < 4; x = x.GetParent()) parts.Add(x.Name);
            parts.Reverse();
            return string.Join("/", parts);
        }
        WalkAll(win, n =>
        {
            if (n is HScrollBar hb && hb.IsVisibleInTree() && hb.MaxValue - hb.Page > 1)
            {
                var owner = hb.GetParent();
                res.Add($"hscroll {(int)(hb.MaxValue - hb.Page)}px in {owner?.GetType().Name} {Where(owner)}");
            }
            else if (n is Label l && l.IsVisibleInTree() && l.AutowrapMode == TextServer.AutowrapMode.Off && (l.ClipText || l.TextOverrunBehavior != TextServer.OverrunBehavior.NoTrimming) && l.Text.Length > 0)
            {
                var f = l.GetThemeFont("font"); int fs = l.GetThemeFontSize("font_size");
                float tw = 0; foreach (var line in l.Text.Split('\n')) tw = Mathf.Max(tw, f.GetStringSize(line, HorizontalAlignment.Left, -1, fs).X);
                if (tw > l.Size.X + 1) res.Add($"label cut '{Trunc(l.Text)}' ({tw:F0}>{l.Size.X:F0}) {Where(l)}");
            }
            else if (n is Button b && b.IsVisibleInTree() && (b.ClipText || b.TextOverrunBehavior != TextServer.OverrunBehavior.NoTrimming) && b.Text.Length > 0 && b is not OptionButton)
            {
                var f = b.GetThemeFont("font"); int fs = b.GetThemeFontSize("font_size");
                float tw = f.GetStringSize(b.Text, HorizontalAlignment.Left, -1, fs).X + (b.Icon != null ? b.Icon.GetWidth() + 4 : 0);
                var st = b.GetThemeStylebox("normal");
                float avail = b.Size.X - (st != null ? st.GetMinimumSize().X : 0);
                if (tw > avail + 1) res.Add($"button cut '{Trunc(b.Text)}' {Where(b)}");
            }
            if (n is Control c && c != win && c.IsVisibleInTree() && win is Control && !InsideClip(c, win))
            {
                var r = c.GetGlobalRect();
                if (r.Size.X > 0 && r.End.X > wr.End.X + 1 && (c is Label || c is BaseButton || c is LineEdit || c is Godot.Range || c is OptionButton))
                    res.Add($"sticks out {r.End.X - wr.End.X:F0}px: {c.GetType().Name} {Where(c)}");
            }
        });
        return res.Distinct().Take(12).ToList();
    }

    static string Trunc(string s) { s = s.Replace("\n", " "); return s.Length > 40 ? s[..40] + "…" : s; }
    static bool InsideClip(Node c, Node stop)
    {
        for (var x = c.GetParent(); x != null && x != stop; x = x.GetParent())
            if (x is ScrollContainer || (x is Control xc && xc.ClipContents)) return true;
        return false;
    }

    async System.Threading.Tasks.Task<List<string>> MeasureWindowAllTabs(Node win)
    {
        await Frames(10);   // UiFixTick widens every 4th frame
        var issues = new List<string>();
        void AddAll(string tag, List<string> l) { foreach (var s in l) issues.Add(tag + s); }
        AddAll("", WindowOverflowIssues(win));
        var tabsList = new List<TabContainer>();
        WalkAll(win, n => { if (n is TabContainer tc && tc.IsVisibleInTree()) tabsList.Add(tc); });
        foreach (var tc in tabsList)
        {
            if (!GodotObject.IsInstanceValid(tc)) continue;
            int cur = tc.CurrentTab;
            for (int t = 0; t < tc.GetTabCount(); t++)
            {
                if (t == cur) continue;
                tc.CurrentTab = t;
                await Frames(10);
                AddAll($"[tab {tc.GetTabTitle(t)}] ", WindowOverflowIssues(win));
            }
            if (GodotObject.IsInstanceValid(tc)) tc.CurrentTab = cur;
        }
        return issues.Distinct().ToList();
    }

    async void RunOverflowSweep(List<(string path, MenuEntry e)> items)
    {
        int windows = 0, bad = 0;
        var seen = new HashSet<Node>();
        try
        {
            await Frames(3);
            foreach (var (path, e) in items)
            {
                ClearSelection(); SetSelectMode();
                await Frames(1);
                var before = SweepVisible();
                bool? chk0 = null; try { chk0 = e.Checked?.Invoke(); } catch { }
                string exc = "";
                try { e.Run(); } catch (Exception ex) { exc = $" EXC {ex.GetType().Name}: {ex.Message}"; }
                await Frames(2);
                var opened = SweepVisible().Where(n => !before.Contains(n)).ToList();
                foreach (var w in opened)
                {
                    if (!GodotObject.IsInstanceValid(w) || w is FileDialog || !seen.Add(w)) continue;
                    windows++;
                    var iss = await MeasureWindowAllTabs(w);
                    if (iss.Count > 0) bad++;
                    _ovLog.Add($"{path} -> {SweepName(w)}: " + (iss.Count == 0 ? "fits" : "OVERFLOW " + string.Join(" | ", iss)));
                }
                if (exc != "") _ovLog.Add($"{path}:{exc}");
                bool? chk1 = null; try { chk1 = e.Checked?.Invoke(); } catch { }
                if (chk0 != null && chk1 != null && chk0 != chk1) { try { e.Run(); } catch { } }
                foreach (var n in opened)
                {
                    if (!GodotObject.IsInstanceValid(n)) continue;
                    if (n is Window w) w.Hide(); else if (n is CanvasItem ci) ci.Visible = false;
                }
                if (_coopPanel != null && opened.Contains(_coopPanel)) _coopPanel.Visible = false;
                if (_newPathMode) CancelNewPath();
                _customMode = false; if (_placePath != null) CancelPlace();
                for (int k = 0; k < 8 && _layerViewOn; k++) OnMenuView(11);
                SetSelectMode();
                await Frames(1);
            }
            // windows that follow the selection
            var ins = instances.FirstOrDefault(i => !i.Deleted && GodotObject.IsInstanceValid(i.Node) && i.Node.IsInsideTree());
            if (ins != null && _insp != null)
            {
                Select(ins);
                await Frames(3);
                if (_insp.Visible)
                {
                    windows++;
                    var iss = await MeasureWindowAllTabs(_insp);
                    if (iss.Count > 0) bad++;
                    _ovLog.Add($"(selection) -> 'Inspector': " + (iss.Count == 0 ? "fits" : "OVERFLOW " + string.Join(" | ", iss)));
                    ToggleComponentsWindow();   // InspectorWin.cs
                    if (_compPanel != null && _compPanel.Visible)
                    {
                        windows++;
                        var cis = await MeasureWindowAllTabs(_compPanel);
                        if (cis.Count > 0) bad++;
                        _ovLog.Add($"(selection) -> 'Components': " + (cis.Count == 0 ? "fits" : "OVERFLOW " + string.Join(" | ", cis)));
                        _compPanel.Visible = false;
                    }
                }
                ClearSelection();
            }
        }
        catch (Exception ex) { _ovLog.Add("ABORTED EXC " + ex.Message); }
        finally
        {
            var vr = GetViewport().GetVisibleRect().Size;
            _ovSummary = $"{windows} windows, {bad} with overflow, screen {GetWindow().Size.X}x{GetWindow().Size.Y} (ui {vr.X:F0}x{vr.Y:F0})";
            _ovRunning = false; ClearSelection(); SetSelectMode();
            GD.Print("[overflow] done " + _ovSummary);
            foreach (var l in _ovLog) GD.Print("[overflow] " + l);
        }
    }


    // ================= Help ▸ About additions =================
    void AboutBugReport(System.Text.StringBuilder sb)
    {
        string log = LogFilePath ?? System.IO.Path.Combine(ExeDir, "rustbuild.log");
        sb.Append("\n[b][color=#8fd1ff]Report a bug[/color][/b]\n");
        sb.Append($"  [color=#b9c7d6]{AppTitle} is a test build. If something goes wrong, send a short description of what you did ");
        sb.Append("(and the map, if you can) together with the log file. The log is written next to the exe:[/color]\n");
        sb.Append($"  [color=#ffd479]{log}[/color]\n");
        sb.Append("  [color=#b9c7d6]A crash also writes rustbuild_crash.log there.[/color]  [url=openlog][color=#8fd1ff][u]Open the log folder[/u][/color][/url]\n");
        sb.Append($"  [color=#b9c7d6]Report bugs on the Discord:[/color] [url={DiscordUrl}][color=#8fd1ff][u]{DiscordUrl}[/u][/color][/url]\n");
    }
    public const string DiscordUrl = "https://discord.gg/ucs5r5mGhd";

    void AboutMetaClicked(Variant meta)
    {
        if (meta.AsString().StartsWith("https://")) { OS.ShellOpen(meta.AsString()); return; }   // About credit link
        if (meta.AsString() != "openlog") return;
        string log = LogFilePath ?? System.IO.Path.Combine(ExeDir, "rustbuild.log");
        string dir = System.IO.Path.GetDirectoryName(log);
        if (!string.IsNullOrEmpty(dir)) OS.ShellShowInFileManager(System.IO.File.Exists(log) ? log : dir);
    }

}
