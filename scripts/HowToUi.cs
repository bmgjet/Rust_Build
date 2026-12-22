using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace RustBuild;

// Help ▸ How To window (help45): search box (instant, typo-tolerant), the website's sections as a list, a reader with steps,
// controls, tips, key badges, menu paths and pictures; links between topics, Back / Forward, "Open on GitHub" when online.
public partial class Main
{
    PanelContainer _helpWin; LineEdit _helpSearch; Tree _helpTree; ItemList _helpResults; RichTextLabel _helpText; Label _helpStatus;
    Button _helpBack, _helpFwd, _helpWeb;
    readonly Dictionary<string, TreeItem> _helpTreeItems = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _helpHist = new(); int _helpHistAt = -1;
    string _helpCur; bool _helpSyncing; float _helpRenderedW;
    readonly Dictionary<string, Texture2D> _helpTex = new(); readonly List<string> _helpTexOrder = new();
    bool? _helpOnline; bool _helpForceOffline; double _helpNetAt = -1e9; bool _helpNetBusy;
    const string HelpKeyBg = "#2e384a", HelpKeyFg = "#eef3fa", HelpPathCol = "#8fb6e6", HelpDim = "#9aa7b8", HelpTipCol = "#7fd18b", HelpWarnCol = "#f0b45a";

    static string HowToTopic(string id) => id;   // a how-to id the editor opens directly (checked by check_menus.py)

    // Help ▸ How To, the "?" buttons and F1. id null = the start page (or the first search hit when search is given).
    void HowToOpen(string id, string search = null)
    {
        if (string.IsNullOrEmpty(id)) id = null;   // the bridge / GDScript pass null strings as ""
        if (string.IsNullOrEmpty(search)) search = null;
        HelpEnsure();
        if (_helpWin == null) HelpBuildWindow();
        _helpWin.Visible = true; _helpWin.MoveToFront();
        HelpNetCheck();
        if (_helpMissing) { HelpRenderMissing(); return; }
        if (search != null) { _helpSearch.Text = search; HelpOnSearch(search); if (id == null && _helpResults.ItemCount > 0) id = _helpResults.GetItemMetadata(0).AsString(); }
        else if (_helpSearch.Text.Length > 0 && id != null) { _helpSearch.Text = ""; HelpOnSearch(""); }
        HelpGo(id ?? "", true);
    }

    void HelpBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        float w = Mathf.Clamp(vs.X - 120, 640, 1040), h = Mathf.Clamp(vs.Y - 220, 380, 680);
        _helpWin = new PanelContainer { Name = "HowToWin", Visible = false, Position = new Vector2(Mathf.Max(8, (vs.X - w) * 0.5f), Mathf.Max(50, (vs.Y - h) * 0.4f)) };
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 4);
        Button Btn(string text, string tip) { var b = new Button { Text = text, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; row.AddChild(b); return b; }
        _helpBack = Btn("◀", "Back"); _helpBack.Pressed += () => HelpStep(-1);
        _helpFwd = Btn("▶", "Forward"); _helpFwd.Pressed += () => HelpStep(1);
        Btn("⌂", "Start page: all topics").Pressed += () => { _helpSearch.Text = ""; HelpOnSearch(""); HelpGo("", true); };
        _helpSearch = new LineEdit { PlaceholderText = "Search every how-to: a tool, a menu item, a key, a word…", ClearButtonEnabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _helpSearch.TextChanged += HelpOnSearch;
        _helpSearch.TextSubmitted += _ => { if (_helpResults.Visible && _helpResults.ItemCount > 0) HelpGo(_helpResults.GetItemMetadata(0).AsString(), true); };
        _helpSearch.GuiInput += ev =>
        {
            if (ev is InputEventKey k && k.Pressed && k.Keycode == Key.Down && _helpResults.Visible && _helpResults.ItemCount > 0)
            { _helpResults.GrabFocus(); _helpResults.Select(0); _helpSearch.AcceptEvent(); }
            else if (ev is InputEventKey k2 && k2.Pressed && k2.Keycode == Key.Escape && _helpSearch.Text.Length > 0) { _helpSearch.Text = ""; HelpOnSearch(""); _helpSearch.AcceptEvent(); }
        };
        row.AddChild(_helpSearch);
        _helpWeb = Btn("Open on GitHub", "Open this page of the how-to in your browser");
        _helpWeb.Pressed += () => OS.ShellOpen(HelpWebUrl(_helpCur));
        v.AddChild(row);
        var split = new HSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(w, h) };
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(250, 0) };
        _helpTree = new Tree { HideRoot = true, ScrollHorizontalEnabled = false, SizeFlagsVertical = Control.SizeFlags.ExpandFill, SelectMode = Tree.SelectModeEnum.Single };
        _helpTree.AddThemeFontSizeOverride("font_size", 13);
        _helpTree.ItemSelected += () => { if (!_helpSyncing && _helpTree.GetSelected() is TreeItem it) HelpGo(it.GetMetadata(0).AsString(), true); };
        _helpResults = new ItemList { SizeFlagsVertical = Control.SizeFlags.ExpandFill, Visible = false };
        _helpResults.AddThemeFontSizeOverride("font_size", 13);
        _helpResults.ItemSelected += i => HelpGo(_helpResults.GetItemMetadata((int)i).AsString(), true);
        left.AddChild(_helpTree); left.AddChild(_helpResults);
        _helpText = new RichTextLabel
        {
            Name = "HowToText", BbcodeEnabled = true, ScrollActive = true, SelectionEnabled = true, ContextMenuEnabled = true,
            AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(360, 0),
        };
        foreach (var n in new[] { "normal_font_size", "bold_font_size", "italics_font_size", "bold_italics_font_size", "mono_font_size" }) _helpText.AddThemeFontSizeOverride(n, 14);
        _helpText.AddThemeConstantOverride("line_separation", 3);
        _helpText.AddThemeConstantOverride("table_h_separation", 6);
        _helpText.AddThemeConstantOverride("table_v_separation", 3);
        _helpText.MetaClicked += meta => HelpLink(meta.AsString());
        _helpText.Resized += () => { if (_helpCur != null && Mathf.Abs(_helpText.Size.X - _helpRenderedW) > 24) Callable.From(HelpRerender).CallDeferred(); };
        split.AddChild(left); split.AddChild(_helpText);
        v.AddChild(split);
        _helpStatus = new Label { Modulate = new Color(1, 1, 1, 0.6f), ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _helpStatus.AddThemeFontSizeOverride("font_size", 12);
        v.AddChild(_helpStatus);
        _helpWin.AddChild(v);
        MakeFloating(_helpWin, "How To", (int)w + 16, 0);
        HelpFillTree();
        HelpUpdateStatus();
    }

    void HelpFillTree()
    {
        _helpTree.Clear(); _helpTreeItems.Clear();
        var root = _helpTree.CreateItem();
        foreach (var (group, secs) in _helpGroups)
        {
            var g = _helpTree.CreateItem(root); g.SetText(0, group); g.SetMetadata(0, HelpGroupKey(group));
            g.SetCustomColor(0, new Color(0.62f, 0.75f, 0.95f)); _helpTreeItems[HelpGroupKey(group)] = g;
            foreach (var s in secs)
            {
                var si = _helpTree.CreateItem(g); si.SetText(0, HelpPlain(s.Title)); si.SetMetadata(0, s.Id); _helpTreeItems.TryAdd(s.Id, si);
                foreach (var f in s.Features.Where(f => f.Nav))
                {
                    var fi = _helpTree.CreateItem(si); fi.SetText(0, HelpPlain(f.Short ?? f.Title)); fi.SetMetadata(0, f.Id); fi.SetTooltipText(0, HelpPlain(f.Title)); _helpTreeItems.TryAdd(f.Id, fi);
                }
                si.Collapsed = true;
            }
        }
    }

    void HelpOnSearch(string q)
    {
        q = (q ?? "").Trim();
        bool on = q.Length > 0;
        _helpTree.Visible = !on; _helpResults.Visible = on;
        _helpResults.Clear();
        if (!on) { HelpUpdateStatus(); HelpSyncTree(); return; }
        var res = HelpSearch(q);
        foreach (var (t, _) in res)
        {
            string where = t.IsSection ? t.Group : HelpPlain(t.Sec.Title);
            int i = _helpResults.AddItem(HelpPlain(t.Short ?? t.Title) + "   ·  " + where);
            _helpResults.SetItemMetadata(i, t.Id);
            _helpResults.SetItemTooltip(i, HelpPlain(t.Title) + (t.Path != null ? "\n" + string.Join(" ▸ ", t.Path) : "") + (t.What != null ? "\n" + HelpPlain(t.What) : ""));
        }
        if (res.Count == 0) { int i = _helpResults.AddItem("Nothing matches. Try another word, e.g. road, paint or password."); _helpResults.SetItemDisabled(i, true); _helpResults.SetItemMetadata(i, ""); }
        _helpStatus.Text = res.Count == 0 ? "No match for “" + q + "”" : $"{res.Count}{(res.Count >= 80 ? "+" : "")} topics match “{q}” · Enter opens the first, ↓ goes to the list";
    }

    void HelpUpdateStatus()
    {
        if (_helpStatus == null) return;
        int n = _helpTopics.Count(t => !t.IsSection);
        string net = _helpOnline == false ? " · offline: everything here works without the internet" : "";
        _helpStatus.Text = _helpMissing ? "The offline how-to is not included in this copy of Rust Build." : $"{n} how-to topics for Rust Build {_helpVersion}, built in (no internet needed){net}";
    }

    void HelpSyncTree()
    {
        if (_helpCur == null || !_helpTreeItems.TryGetValue(_helpCur, out var it)) { _helpTree?.DeselectAll(); return; }
        _helpSyncing = true;
        for (var p = it.GetParent(); p != null; p = p.GetParent()) p.Collapsed = false;
        it.Select(0); _helpTree.ScrollToItem(it);
        _helpSyncing = false;
    }

    void HelpStep(int d)
    {
        int at = _helpHistAt + d;
        if (at < 0 || at >= _helpHist.Count) return;
        _helpHistAt = at; HelpGo(_helpHist[at], false);
    }

    void HelpGo(string id, bool push)
    {
        id ??= "";
        if (id.StartsWith("#")) id = id[1..];
        if (id == "top") id = "";
        if (id.Length > 0 && !id.StartsWith("group:") && !_helpById.ContainsKey(id)) { Notify("That how-to topic isn't in this version of Rust Build.", LogWarn); return; }
        if (push)
        {
            if (_helpHistAt >= 0 && _helpHistAt < _helpHist.Count && _helpHist[_helpHistAt] == id) push = false;
            else { if (_helpHistAt < _helpHist.Count - 1) _helpHist.RemoveRange(_helpHistAt + 1, _helpHist.Count - _helpHistAt - 1); _helpHist.Add(id); _helpHistAt = _helpHist.Count - 1; }
        }
        _helpCur = id;
        HelpRender();
        _helpText.ScrollToLine(0);
        _helpBack.Disabled = _helpHistAt <= 0; _helpFwd.Disabled = _helpHistAt >= _helpHist.Count - 1;
        _helpWeb.Disabled = _helpOnline == false;
        if (!_helpResults.Visible) HelpSyncTree();
        else for (int i = 0; i < _helpResults.ItemCount; i++) if (_helpResults.GetItemMetadata(i).AsString() == id) { _helpResults.Select(i); _helpResults.EnsureCurrentIsVisible(); break; }
    }

    // The page of a topic on GitHub: docs/<section>.md#<topic> (tools/make_docs.py writes them); no topic = the contents page.
    string HelpWebUrl(string id)
    {
        if (string.IsNullOrEmpty(id) || !_helpById.TryGetValue(id, out var t)) return _helpUrl + "README.md";
        return _helpUrl + (t.IsSection ? t.Id : t.Sec.Id) + ".md" + (t.IsSection && t.Id == id ? "" : "#" + id);
    }

    void HelpLink(string meta)
    {
        if (string.IsNullOrEmpty(meta)) return;
        if (meta.StartsWith("#")) { HelpGo(meta, true); return; }
        if (meta.StartsWith("web:")) { OS.ShellOpen(HelpWebUrl(meta[4..].TrimStart('#'))); return; }
        if (meta.StartsWith("http://") || meta.StartsWith("https://") || meta.StartsWith("mailto:")) { OS.ShellOpen(meta); return; }
        OS.ShellOpen(_helpUrl + meta);
    }

    void HelpRerender()
    {
        if (_helpText == null || _helpCur == null) return;
        var sb = _helpText.GetVScrollBar(); double frac = sb.MaxValue > 0 ? sb.Value / sb.MaxValue : 0;
        HelpRender();
        Callable.From(() => { if (IsInstanceValid(sb)) sb.Value = frac * sb.MaxValue; }).CallDeferred();
    }

    // ---------------------------------------------------------------- rendering
    static string HelpEsc(string s) => (s ?? "").Replace("[", "[lb]");

    static string HelpKeys(string keys)
    {
        var alts = keys.Split(" / ");
        return string.Join(" / ", alts.Select(a => a == "+" ? HelpKey("+") : string.Join("+", a.Split('+').Select(HelpKey))));
    }
    static string HelpKey(string k) => $"[bgcolor={HelpKeyBg}][color={HelpKeyFg}][code] {HelpEsc(k)} [/code][/color][/bgcolor]";
    static string HelpBB(string s) => HelpKeyRx.Replace(s ?? "", m => HelpKeys(m.Groups[1].Value));

    void HelpRender()
    {
        _helpText.Clear();
        _helpRenderedW = _helpText.Size.X;
        var id = _helpCur ?? "";
        if (id.Length == 0) { HelpRenderHome(); return; }
        if (id.StartsWith("group:")) { HelpRenderGroup(int.TryParse(id[6..], out int gi) ? gi : -1); return; }
        var t = _helpById[id];
        if (t.IsSection) HelpRenderSection(t); else HelpRenderFeature(t);
    }

    void HelpAppend(string bb) => _helpText.AppendText(bb);
    void HelpH1(string t) => HelpAppend($"[font_size=21][b]{HelpBB(t)}[/b][/font_size]\n");
    void HelpCrumb(params (string text, string link)[] parts) =>
        HelpAppend("[font_size=12][color=" + HelpDim + "]" + string.Join("  ›  ", parts.Select(p => p.link != null ? $"[url={p.link}]{HelpEsc(p.text)}[/url]" : HelpEsc(p.text))) + "[/color][/font_size]\n");

    void HelpRenderHome()
    {
        HelpH1("How To");
        HelpAppend($"Every menu, tool and window of Rust Build {_helpVersion}, explained step by step. This help is built into the editor, so it works without an internet connection.\n\n");
        HelpAppend($"[color={HelpTipCol}][b]Tip[/b][/color]  Type in the search box above to find any tool, menu item or key. Press {HelpKey("F1")} with the mouse over a window or a menu item to open its how-to, or click the [b]?[/b] in a window's title bar. {HelpKeys(HelpKeyName("help.howto"))} opens this help from anywhere.\n");
        foreach (var (group, secs) in _helpGroups)
        {
            HelpAppend($"\n[font_size=16][b][url=#{HelpGroupKey(group)}]{HelpEsc(group)}[/url][/b][/font_size]\n");
            foreach (var s in secs) HelpAppend($"[indent]• [url=#{s.Id}]{HelpBB(s.Title)}[/url]{(s.Features.Any(f => f.Nav) ? $" [color={HelpDim}]({s.Features.Count(f => f.Nav)})[/color]" : "")}[/indent]\n");
        }
    }

    string HelpGroupKey(string group) => "group:" + _helpGroups.FindIndex(g => g.group == group);

    void HelpRenderGroup(int gi)
    {
        if (gi < 0 || gi >= _helpGroups.Count) { HelpRenderHome(); return; }
        var (group, secs) = _helpGroups[gi];
        HelpCrumb(("How To", "#"));
        HelpH1(HelpEsc(group));
        foreach (var s in secs)
        {
            HelpAppend($"\n[font_size=16][b][url=#{s.Id}]{HelpBB(s.Title)}[/url][/b][/font_size]\n");
            if (s.Intro != null) HelpAppend(HelpBB(s.Intro) + "\n");
        }
    }

    void HelpRenderSection(HelpTopic s)
    {
        HelpCrumb(("How To", "#"), (s.Group, "#" + HelpGroupKey(s.Group)));
        HelpH1(s.Title);
        if (s.Intro != null) HelpAppend(HelpBB(s.Intro) + "\n");
        if (s.Html != null) HelpAppend("\n" + HelpBB(s.Html) + "\n");
        if (s.HasFl) HelpRenderFeatureList(s.FeatureList);
        if (s.Features.Count > 0) HelpAppend("\n");
        foreach (var f in s.Features)
        {
            HelpAppend($"[font_size=15][b][url=#{f.Id}]{HelpBB(f.Title)}[/url][/b][/font_size]");
            if (f.Path != null || f.Keys != null) HelpAppend("   " + HelpPathLine(f));
            HelpAppend("\n");
            if (f.What != null) HelpAppend($"[indent]{HelpBB(f.What)}[/indent]\n");
            HelpAppend("\n");
        }
    }

    void HelpRenderFeatureList(JsonElement fl)
    {
        HelpAppend($"[b]{HelpBB(HJ(fl, "hero"))}[/b]\n{HelpBB(HJ(fl, "sub"))}\n");
        HelpAppend("\n[font_size=16][b]What sets Rust Build apart[/b][/font_size]\n");
        foreach (var h in fl.GetProperty("hl").EnumerateArray())
        {
            var a = h.EnumerateArray().Select(x => x.GetString()).ToArray();
            HelpAppend($"[indent]• [url=#{a[0]}][b]{HelpBB(a[1])}[/b][/url]: {HelpBB(a[2])}[/indent]\n");
        }
        foreach (var g in fl.GetProperty("groups").EnumerateArray())
        {
            var items = g.GetProperty("items");
            HelpAppend($"\n[font_size=16][b]{HelpEsc(HJ(g, "t"))}[/b][/font_size] [color={HelpDim}]{items.GetArrayLength()}[/color]\n");
            foreach (var it in items.EnumerateArray())
            {
                var a = it.EnumerateArray().Select(x => x.GetString()).ToArray();
                HelpAppend($"[indent]• [url=#{a[0]}]{HelpBB(a[1])}[/url]: {HelpBB(a[2])}[/indent]\n");
            }
            if (g.TryGetProperty("media", out var m)) HelpPicture(new HelpMedia { P = HJ(m, "p"), Cap = HJ(m, "cap") ?? "", Anim = m.TryGetProperty("anim", out _) }, null);
        }
    }

    string HelpPathLine(HelpTopic f)
    {
        var sb = new StringBuilder();
        if (f.Path != null) sb.Append($"[color={HelpPathCol}]").Append(string.Join("  ▸  ", f.Path.Select(HelpEsc))).Append("[/color]");
        if (f.Keys != null) sb.Append(sb.Length > 0 ? "   " : "").Append(HelpKeys(f.Keys));
        return sb.ToString();
    }

    void HelpRenderFeature(HelpTopic f)
    {
        var s = f.Sec;
        HelpCrumb(("How To", "#"), (f.Group, "#" + HelpGroupKey(f.Group)), (HelpPlain(s.Title), "#" + s.Id));
        HelpH1(f.Title);
        if (f.Path != null || f.Keys != null) HelpAppend(HelpPathLine(f) + "\n");
        if (f.What != null) HelpAppend($"\n[i]{HelpBB(f.What)}[/i]\n");
        if (f.Body != null) HelpAppend("\n" + HelpBB(f.Body) + "\n");
        if (f.Steps != null)
        {
            HelpAppend("\n");
            for (int i = 0; i < f.Steps.Length; i++) HelpAppend($"[indent][b]{i + 1}.[/b]  {HelpBB(f.Steps[i])}[/indent]\n");
        }
        if (f.Ctl != null)
        {
            HelpAppend("\n[table=2]");
            HelpAppend("[cell bg=#253047 padding=6,3,6,3][b]Control[/b][/cell][cell bg=#253047 padding=6,3,6,3][b]What it does[/b][/cell]");
            foreach (var r in f.Ctl)
                HelpAppend($"[cell expand=2 bg=#1a2131,#1e2638 padding=6,3,6,3][b]{HelpBB(r[0])}[/b][/cell][cell expand=5 bg=#1a2131,#1e2638 padding=6,3,6,3]{HelpBB(r[1])}[/cell]");
            HelpAppend("[/table]\n");
        }
        if (f.Tips != null) foreach (var t in f.Tips) HelpAppend($"\n[color={HelpTipCol}][b]Tip[/b][/color]  {HelpBB(t)}\n");
        if (f.Warn != null) foreach (var t in f.Warn) HelpAppend($"\n[color={HelpWarnCol}][b]Note[/b][/color]  {HelpBB(t)}\n");
        if (f.After != null) HelpAppend("\n" + HelpBB(f.After) + "\n");
        if (f.Media != null) { HelpAppend("\n"); foreach (var m in f.Media) HelpPicture(m, f); }
        // more in this section
        var others = s.Features.Where(x => x != f && x.Nav).ToList();
        if (others.Count > 0)
        {
            HelpAppend($"\n[color={HelpDim}]More in [url=#{s.Id}]{HelpBB(s.Title)}[/url]:[/color]\n");
            foreach (var o in others) HelpAppend($"[indent]• [url=#{o.Id}]{HelpBB(o.Short ?? o.Title)}[/url][/indent]\n");
        }
    }

    void HelpPicture(HelpMedia m, HelpTopic f)
    {
        var tex = HelpTexture(m.P);
        if (tex != null)
        {
            float maxW = Mathf.Max(200, _helpText.Size.X - 40);
            int w = (int)Mathf.Min(tex.GetWidth(), maxW), h = (int)(tex.GetHeight() * (w / (float)tex.GetWidth()));
            _helpText.AddImage(tex, w, h);
            HelpAppend("\n");
        }
        HelpAppend($"[font_size=13][i][color={HelpDim}]{HelpBB(m.Cap)}[/color][/i][/font_size]");
        if (m.Anim) HelpAppend($"  [font_size=13][url=web:{(f != null ? "#" + f.Id : "")}]▶ Watch the animation on GitHub[/url][/font_size]");
        HelpAppend("\n\n");
    }

    Texture2D HelpTexture(string p)
    {
        if (string.IsNullOrEmpty(p) || _helpZip == null) return null;
        if (_helpTex.TryGetValue(p, out var t)) return t;
        try
        {
            var e = _helpZip.GetEntry(p);
            if (e == null) return null;
            using var s = e.Open(); var ms = new System.IO.MemoryStream(); s.CopyTo(ms);
            var img = new Image();
            if (img.LoadWebpFromBuffer(ms.ToArray()) != Error.Ok) return null;
            t = ImageTexture.CreateFromImage(img);
        }
        catch (Exception ex) { GD.PrintErr("[help] picture " + p + ": " + ex.Message); return null; }
        _helpTex[p] = t; _helpTexOrder.Add(p);
        while (_helpTexOrder.Count > 48) { _helpTex.Remove(_helpTexOrder[0]); _helpTexOrder.RemoveAt(0); }
        return t;
    }

    void HelpRenderMissing()
    {
        _helpTree.Visible = false; _helpResults.Visible = false; _helpSearch.Editable = false;
        _helpText.Clear();
        HelpH1("How To");
        HelpAppend("The built-in how-to is not included in this copy of Rust Build. Press [b]Open on GitHub[/b] to read it in your browser.\n");
        HelpUpdateStatus();
    }

    string HelpKeyName(string kb)
    {
        var k = KBKey(kb);
        return k == Key.None ? "" : OS.GetKeycodeString(k);
    }

    // "Open on GitHub" is offered when the site can be reached (checked in the background when the window opens, at most once a minute).
    void HelpNetCheck()
    {
        if (_helpForceOffline) { _helpOnline = false; HelpNetApply(); return; }
        double now = Time.GetTicksMsec() / 1000.0;
        if (_helpNetBusy || now - _helpNetAt < 60) return;
        _helpNetBusy = true; _helpNetAt = now;
        string url = _helpUrl;
        System.Threading.Tasks.Task.Run(async () =>
        {
            bool ok;
            try
            {
                using var hc = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Head, url);
                using var resp = await hc.SendAsync(req);
                ok = (int)resp.StatusCode < 500;
            }
            catch { ok = false; }
            Callable.From(() => { _helpNetBusy = false; if (!_helpForceOffline) _helpOnline = ok; HelpNetApply(); }).CallDeferred();
        });
    }

    void HelpNetApply()
    {
        if (_helpWeb == null) return;
        _helpWeb.Disabled = _helpOnline == false;
        _helpWeb.TooltipText = _helpOnline == false ? "No internet connection: everything in this window works offline; this button opens the page in your browser once you are online"
                                                    : "Open this page of the how-to in your browser";
        HelpUpdateStatus();
    }
}
