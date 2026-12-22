using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RustBuild;

// Offline How-To: the help\ folder (help.json + pictures) is packed into the exe at build time (RustBuild.csproj, embedded
// as "RustBuild.help.zip"), so Help ▸ How To,
// the "?" buttons on windows and F1 work with no internet connection. This file: the pack, search, context help (window titles,
// menu items, F1). HowToUi.cs: the window. Section ids opened directly (HowToOpen /
// HowToTopic / the HowToCtx table) must exist in help\help.json.
public partial class Main
{
    sealed class HelpTopic
    {
        public string Id, Title, Short, What, Body, After, Keys, Intro, Html, Group;
        public string[] Path, Steps, Tips, Warn;
        public List<string[]> Ctl;
        public List<HelpMedia> Media;
        public bool Nav = true, IsSection;
        public HelpTopic Sec;                    // the section a feature belongs to
        public List<HelpTopic> Features;         // a section's features
        public JsonElement FeatureList;          // the Full Feature List section
        public bool HasFl;
        public string TitleL, ShortL, PathL, TextL; public string[] TitleWords, TextWords;
    }
    sealed class HelpMedia { public string P, Cap; public bool Anim; }

    byte[] _helpZipBytes; ZipArchive _helpZip; JsonDocument _helpDoc;
    readonly List<HelpTopic> _helpTopics = new();
    readonly Dictionary<string, HelpTopic> _helpById = new(StringComparer.OrdinalIgnoreCase);
    readonly List<(string group, List<HelpTopic> secs)> _helpGroups = new();
    string _helpVersion = "", _helpUrl = "https://github.com/bmgjet/Rust_Build/blob/main/docs/";
    bool _helpLoaded, _helpMissing;

    bool HelpEnsure()
    {
        if (_helpLoaded) return !_helpMissing;
        _helpLoaded = true;
        try
        {
            using var s = typeof(Main).Assembly.GetManifestResourceStream("RustBuild.help.zip");
            if (s == null) { _helpMissing = true; GD.Print("[help] no offline how-to in this build"); return false; }
            var ms = new MemoryStream(); s.CopyTo(ms); _helpZipBytes = ms.ToArray();
            _helpZip = new ZipArchive(new MemoryStream(_helpZipBytes, false), ZipArchiveMode.Read);
            using (var js = _helpZip.GetEntry("help.json").Open()) _helpDoc = JsonDocument.Parse(js);
            HelpParse(_helpDoc.RootElement);
            GD.Print($"[help] offline how-to: {_helpTopics.Count(t => !t.IsSection)} topics, {_helpZip.Entries.Count - 1} pictures, {_helpZipBytes.Length / 1024} KB");
            return true;
        }
        catch (Exception ex) { _helpMissing = true; GD.PrintErr("[help] could not read the offline how-to: " + ex.Message); return false; }
    }

    static string HJ(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static string[] HJA(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.GetString()).ToArray() : null;
    static List<HelpMedia> HJM(JsonElement e) => e.TryGetProperty("media", out var v) && v.ValueKind == JsonValueKind.Array
        ? v.EnumerateArray().Select(m => new HelpMedia { P = HJ(m, "p"), Cap = HJ(m, "cap") ?? "", Anim = m.TryGetProperty("anim", out _) }).ToList() : null;

    void HelpParse(JsonElement root)
    {
        _helpVersion = AppVersion; _helpUrl = HJ(root, "url") ?? _helpUrl;
        foreach (var g in root.GetProperty("groups").EnumerateArray())
        {
            string gname = HJ(g, "g");
            var secs = new List<HelpTopic>();
            foreach (var s in g.GetProperty("s").EnumerateArray())
            {
                var sec = new HelpTopic { Id = HJ(s, "id"), Title = HJ(s, "t"), Intro = HJ(s, "intro"), Html = HJ(s, "html"), IsSection = true, Group = gname, Features = new() };
                if (s.TryGetProperty("fl", out var fl)) { sec.FeatureList = fl; sec.HasFl = true; }
                foreach (var f in s.GetProperty("f").EnumerateArray())
                {
                    var t = new HelpTopic
                    {
                        Id = HJ(f, "id"), Title = HJ(f, "t"), Short = HJ(f, "short"), What = HJ(f, "what"), Body = HJ(f, "body"), After = HJ(f, "after"),
                        Keys = HJ(f, "keys"), Path = HJA(f, "path"), Steps = HJA(f, "steps"), Tips = HJA(f, "tips"), Warn = HJA(f, "warn"), Media = HJM(f),
                        Nav = !f.TryGetProperty("nav", out _), Sec = sec, Group = gname,
                    };
                    if (f.TryGetProperty("ctl", out var c)) t.Ctl = c.EnumerateArray().Select(r => r.EnumerateArray().Select(x => x.GetString()).ToArray()).ToList();
                    sec.Features.Add(t);
                }
                secs.Add(sec);
            }
            _helpGroups.Add((gname, secs));
        }
        foreach (var (_, secs) in _helpGroups)
            foreach (var sec in secs)
            {
                HelpIndex(sec);
                if (sec.HasFl) foreach (var fg in sec.FeatureList.GetProperty("groups").EnumerateArray()) _helpById.TryAdd(HJ(fg, "id"), sec);   // feature list groups open the list
                foreach (var f in sec.Features) HelpIndex(f);
            }
    }

    void HelpIndex(HelpTopic t)
    {
        _helpTopics.Add(t);
        _helpById.TryAdd(t.Id, t);
        t.TitleL = HelpPlain(t.Title).ToLowerInvariant();
        t.ShortL = HelpPlain(t.Short ?? "").ToLowerInvariant();
        t.PathL = ((t.Path != null ? string.Join(" ", t.Path) : "") + " " + (t.Keys ?? "") + " " + t.Group + " " + (t.Sec != null ? HelpPlain(t.Sec.Title) : "")).ToLowerInvariant();
        var sb = new System.Text.StringBuilder();
        foreach (var x in new[] { t.What, t.Body, t.After, t.Intro, t.Html }) if (x != null) sb.Append(' ').Append(x);
        foreach (var arr in new[] { t.Steps, t.Tips, t.Warn }) if (arr != null) foreach (var x in arr) sb.Append(' ').Append(x);
        if (t.Ctl != null) foreach (var r in t.Ctl) sb.Append(' ').Append(r[0]).Append(' ').Append(r[1]);
        if (t.Media != null) foreach (var m in t.Media) sb.Append(' ').Append(m.Cap);
        if (t.HasFl) sb.Append(' ').Append(t.FeatureList.GetRawText());
        t.TextL = HelpPlain(sb.ToString()).ToLowerInvariant();
        t.TitleWords = HelpWords(t.TitleL + " " + t.ShortL);
        t.TextWords = HelpWords(t.TextL).Distinct().ToArray();
    }

    static readonly Regex HelpKeyRx = new(@"\{\{k:(.+?)\}\}", RegexOptions.Compiled), HelpTagRx = new(@"\[[^\[\]]*\]", RegexOptions.Compiled), HelpWordRx = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);
    static string HelpPlain(string bb) => HelpTagRx.Replace(HelpKeyRx.Replace(bb ?? "", m => m.Groups[1].Value).Replace("[lb]", "\u0001"), "").Replace('\u0001', '[');
    static string[] HelpWords(string s) => HelpWordRx.Matches(s).Select(m => m.Value).ToArray();

    // ---------------------------------------------------------------- search
    // Every word typed must be found: in the title (best), menu path / keys / group, or the text; a word one or two letters off a
    // title or text word still counts (typos), and a word that starts a title word counts as well.
    List<(HelpTopic t, float score)> HelpSearch(string query, int max = 80)
    {
        var res = new List<(HelpTopic, float)>();
        if (!HelpEnsure()) return res;
        var toks = HelpWords((query ?? "").ToLowerInvariant());
        if (toks.Length == 0) return res;
        foreach (var t in _helpTopics)
        {
            float total = 0; bool all = true;
            foreach (var w in toks)
            {
                float s = HelpTokScore(t, w);
                if (s <= 0) { all = false; break; }
                total += s;
            }
            if (!all) continue;
            if (t.TitleL == query.Trim().ToLowerInvariant()) total += 30;
            else if (t.TitleL.Contains(query.Trim().ToLowerInvariant())) total += 8;
            if (t.IsSection) total *= 0.9f;
            res.Add((t, total));
        }
        return res.OrderByDescending(r => r.Item2).ThenBy(r => r.Item1.TitleL.Length).Take(max).ToList();
    }

    static float HelpTokScore(HelpTopic t, string w)
    {
        float s = 0;
        foreach (var tw in t.TitleWords)
        {
            if (tw == w) { s = Math.Max(s, 12); break; }
            if (tw.StartsWith(w, StringComparison.Ordinal)) s = Math.Max(s, w.Length >= 3 ? 9 : 5);
        }
        if (s < 6 && (t.TitleL.Contains(w) || t.ShortL.Contains(w))) s = Math.Max(s, 6);
        if (t.PathL.Contains(w)) s = Math.Max(s, 5) + 1;
        if (t.TextL.Contains(w))
        {
            int n = 0, at = 0;
            while (n < 6 && (at = t.TextL.IndexOf(w, at, StringComparison.Ordinal)) >= 0) { n++; at += w.Length; }
            s += 1.5f + 0.4f * n;
        }
        if (s > 0 || w.Length < 4) return s;
        int tol = w.Length >= 7 ? 2 : 1;
        foreach (var tw in t.TitleWords) if (HelpNear(tw, w, tol)) return 4;
        foreach (var tw in t.TextWords) if (HelpNear(tw, w, tol)) return 1;
        return 0;
    }

    // edit distance <= tol (also when the word is the start of a longer word: "skuplt" ~ "sculpting")
    static bool HelpNear(string a, string b, int tol)
    {
        if (a.Length > b.Length + tol) return HelpDist(a[..(b.Length + 1)], b, tol) || HelpDist(a[..b.Length], b, tol);   // typed the start of a long word
        return HelpDist(a, b, tol);
    }
    static bool HelpDist(string a, string b, int tol)
    {
        if (Math.Abs(a.Length - b.Length) > tol) return false;
        var prev = new int[b.Length + 1]; var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i; int best = cur[0];
            for (int j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                best = Math.Min(best, cur[j]);
            }
            if (best > tol) return false;
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length] <= tol;
    }

    // ---------------------------------------------------------------- context help
    // Window title → how-to (only where the title is not the how-to's own title; those are found by name).
    static readonly Dictionary<string, string> HowToCtx = new()
    {
        { "Export Web View", "exp-webview" }, { "Export Web View of Selection", "exp-webprefab" }, { "Export Web View of Player Bases", "exp-webbase" }, { "Export Web View of Demo", "exp-webdemo" }, { "Export 3D Model of Selection", "exp-obj" },
        { "About RustBuild", "help-about" }, { "Third-party notices", "help-about" }, { "Benchmark results", "benchmark" },
        { "Box Selection Filter", "sel-box" }, { "Break prefab", "tools-break" }, { "Brush Prefab", "tools-brush" },
        { "Buried / Floating Prefabs", "tp-buried" }, { "Capture Region", "tp-capture" }, { "Create Custom Prefab", "tp-capture" },
        { "Check Server Save Against Map", "sav-check" }, { "Co-op Bans", "coop-admin" }, { "Co-op Server Browser", "coop-public" },
        { "Co-op Zones", "coop-zones" }, { "Co-op", "coop-panel" }, { "Compare Bundles", "tu-compare" }, { "Prefab IDs", "tu-pid" },
        { "Components", "win-inspector" }, { "Controls", "shortcuts" }, { "Keyboard Shortcuts", "shortcuts" },
        { "Create Prefabs from PNG", "tp-png" }, { "Create Text", "tp-text" }, { "Duplicates", "tp-dupes" }, { "Entity Data", "te-data" },
        { "Go To Grid", "tm-stats" }, { "Map Statistics", "tm-stats" }, { "IO Entity", "te-io" }, { "Import CopyPaste", "imp-copypaste" },
        { "Import Heightmap", "imp-heightmap" }, { "Job Editor", "cli-editor" }, { "Loot / Vending", "te-vending" }, { "Loot", "te-vending" },
        { "Vending", "te-vending" }, { "Low frame rate", "prefs-graphics" }, { "Map Size", "tm-size" }, { "Mini Map", "win-minimap" },
        { "NPC Spawner", "te-npc" }, { "NPC Spawners & Vehicles", "te-npc" }, { "Vehicle Spawn", "te-npc" }, { "Name Custom Topology", "tt-customtopo" },
        { "Open Demo", "file-demo" }, { "Save Demo as MP4", "file-demo" }, { "Path Tools", "tpath-tools" }, { "Place Custom Prefab", "tp-custom" },
        { "Prefab Groups", "edit-group" }, { "Regen Step", "gen-stepbystep" }, { "Regenerate World", "sav-regen" }, { "Relay Server", "file-relay" },
        { "Selection Tools", "edit-select" }, { "Server Save Entity", "sav-edit" }, { "Server Save", "sav-open" }, { "Server Save — Wipe / Reset", "sav-wipe" },
        { "Set Up the Terrain", "start-heightmap" }, { "Spawn Populations and Trees", "tm-spawnpop" }, { "Transform Selection", "edit-transform" },
        { "Undo History", "edit-undo" }, { "Visibility Filter", "view-visfilter" }, { "AI Assistant Activity", "ai-what" }, { "What's New", "new-latest" },
        { "Find", "edit-find" }, { "Map Data", "tm-data" }, { "Upload Map", "help-upload" }, { "Console", "help-console" },
        { "CH47 Route / Crate Event", "sim-ch47route" },
    };

    static string HelpNorm(string s)
    {
        s = HelpPlain(s ?? "").Replace("…", "").Trim();
        s = Regex.Replace(s, @"\s*\([^)]*\)\s*$", "");                 // "Verify Map (save + reload check)" → "Verify Map"
        return Regex.Replace(s, @"\s+", " ").Trim().ToLowerInvariant();
    }

    // The how-to for a window title, or null.
    HelpTopic HelpForTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || !HelpEnsure()) return null;
        string t = title.Trim();
        foreach (var sep in new[] { " — ", " – ", ": " }) { int i = t.IndexOf(sep, StringComparison.Ordinal); if (i > 0 && !HowToCtx.ContainsKey(t)) t = t[..i]; }
        if (HowToCtx.TryGetValue(t, out var id) || HowToCtx.TryGetValue(Regex.Replace(t, @"\s*\(.*$", ""), out id)) return _helpById.GetValueOrDefault(id);
        string n = HelpNorm(t);
        foreach (var f in _helpTopics) if (!f.IsSection && (HelpNorm(f.Title) == n || HelpNorm(f.Short) == n || HelpNorm(Regex.Replace(HelpPlain(f.Title), @"[:(].*$", "")) == n)) return f;
        foreach (var f in _helpTopics) if (f.IsSection && HelpNorm(f.Title) == n) return f;
        return null;
    }

    // The how-to for a menu item path ("Tools", "Generation", "Cave Generator…"), or null.
    HelpTopic HelpForMenu(IList<string> path)
    {
        if (path == null || path.Count == 0 || !HelpEnsure()) return null;
        var np = path.Select(HelpNorm).ToList();
        bool Same(string[] fp, int n) => fp != null && fp.Length == n && fp.Select(HelpNorm).SequenceEqual(np.Take(n));
        foreach (var f in _helpTopics) if (Same(f.Path, np.Count)) return f;
        foreach (var f in _helpTopics)   // "A / B / C" or "A · B" as the last part
            if (f.Path != null && f.Path.Length == np.Count && f.Path.Take(np.Count - 1).Select(HelpNorm).SequenceEqual(np.Take(np.Count - 1))
                && Regex.Split(f.Path[^1], @"\s+[/·]\s+").Select(HelpNorm).Contains(np[^1])) return f;
        var byTitle = HelpForTitle(path[^1]);
        if (byTitle != null) return byTitle;
        for (int n = np.Count - 1; n >= 2; n--) foreach (var f in _helpTopics) if (Same(f.Path, n)) return f;   // inside a submenu that has a how-to
        return null;
    }

    // ---- "?" on windows: a button in the title bar of every window that has a how-to (UiPolish.OnFloatingMade hook)
    void HowToAttach(PanelContainer panel, Button close)
    {
        if (panel == null || close == null || panel.Name == "HowToWin") return;
        Callable.From(() =>
        {
            if (!IsInstanceValid(panel) || !IsInstanceValid(close) || panel.HasMeta("help45")) return;
            var t = HelpForTitle(FindWinTitle(panel));
            if (t == null || close.GetParent() is not HBoxContainer hb) return;
            panel.SetMeta("help45", t.Id);
            var b = new Button { Name = "HelpBtn", Text = "?", Flat = true, FocusMode = Control.FocusModeEnum.None, TooltipText = $"How to use this window (F1 with the mouse over it)" };
            b.Pressed += () => HowToOpen(panel.GetMeta("help45").AsString());
            hb.AddChild(b);
            int at = close.GetIndex();
            if (_rollBtns.TryGetValue(panel, out var roll) && IsInstanceValid(roll) && roll.GetParent() == hb) at = Math.Min(at, roll.GetIndex());
            hb.MoveChild(b, at);
        }).CallDeferred();
    }

    string HelpTopicIdOfPanel(PanelContainer p)
    {
        if (p.HasMeta("help45")) return p.GetMeta("help45").AsString();
        return HelpForTitle(FindWinTitle(p))?.Id;
    }

    // ---- F1: over a window or a menu item it opens that how-to; elsewhere F1 keeps its own job (Scene Hierarchy).
    // Shift+F1 (help.howto) always opens the How To: the window under the mouse, else the tool in use, else the start page.
    UiInputRelay _howToRelay;
    readonly Dictionary<PopupMenu, List<string>> _helpMenuPath = new();

    void HowToHookMenus()   // BuildMenuBar hook
    {
        if (_howToRelay == null || !IsInstanceValid(_howToRelay))
        {
            _howToRelay = new UiInputRelay { Name = "Help45Keys", OnInput = HowToInput };
            AddChild(_howToRelay);
        }
        _helpMenuPath.Clear();
        if (_menuBar == null) return;
        foreach (var pm in _menuBar.GetChildren().OfType<PopupMenu>()) HowToHookPopup(pm, new List<string> { pm.Name });
    }

    void HowToHookPopup(PopupMenu pm, List<string> path)
    {
        _helpMenuPath[pm] = path;
        if (!pm.HasMeta("help45")) { pm.SetMeta("help45", 1); pm.WindowInput += ev => HowToMenuKey(pm, ev); }
        for (int i = 0; i < pm.ItemCount; i++)
            if (pm.GetItemSubmenuNode(i) is PopupMenu sub) HowToHookPopup(sub, path.Append(pm.GetItemText(i)).ToList());
    }

    bool HowToIsHelpKey(InputEvent ev, out bool always)
    {
        always = false;
        if (ev is not InputEventKey k || !k.Pressed || k.Echo) return false;
        if (KB("help.howto", k)) { always = true; return true; }
        return KB("view.hierarchy", k);
    }

    void HowToMenuKey(PopupMenu pm, InputEvent ev)
    {
        if (!HowToIsHelpKey(ev, out _)) return;
        int i = pm.GetFocusedItem();
        var path = _helpMenuPath.GetValueOrDefault(pm);
        string label = i >= 0 ? pm.GetItemText(i) : null;
        var t = path != null && label != null ? HelpForMenu(path.Append(label).ToList()) : null;
        pm.SetInputAsHandled();
        foreach (var p in _helpMenuPath.Keys) if (IsInstanceValid(p) && p.Visible) p.Hide();
        if (t != null) HowToOpen(t.Id); else HowToOpen(null, label != null ? HelpNorm(label) : null);
    }

    Vector2? _helpMouse;   // last pointer position seen by the relay (also right for injected events)
    PanelContainer HelpPanelUnderMouse()
    {
        var mp = _helpMouse ?? GetViewport().GetMousePosition();
        PanelContainer best = null; int bestIx = -1;
        foreach (var p in _floatPanels)
        {
            if (!IsInstanceValid(p) || !p.IsVisibleInTree() || !p.GetGlobalRect().HasPoint(mp)) continue;
            int ix = p.GetIndex();
            if (ix > bestIx) { best = p; bestIx = ix; }
        }
        return best;
    }

    bool HowToInput(InputEvent ev)
    {
        if (ev is InputEventMouse me) { _helpMouse = me.Position; return false; }
        if (!HowToIsHelpKey(ev, out bool always)) return false;
        if (_playMode && !always) return false;
        var p = HelpPanelUnderMouse();
        if (p != null && p == _helpWin) return false;
        string id = p != null ? HelpTopicIdOfPanel(p) : null;
        if (p != null && id == null && !always) { HowToOpen(null, HelpNorm(FindWinTitle(p))); return true; }
        if (id == null && !always) return false;   // F1 over the 3-D view: Scene Hierarchy as before
        HowToOpen(id ?? HelpForCurrentTool());
        return true;
    }

    string HelpForCurrentTool()
    {
        if (_playMode) return HowToTopic("tools-play");
        if (_sculptMode) return HowToTopic("tools-terrain");
        if (_paintMode) return HowToTopic("tools-painter");
        if (_brushMode) return HowToTopic("tools-brush");
        return null;
    }
}
