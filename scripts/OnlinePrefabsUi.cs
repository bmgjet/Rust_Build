using Godot;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Online Custom Prefabs window (share49): Browse (thumbnails, search, tag, sort, pages, details with votes / download /
// report), Publish (pick a custom prefab, auto picture, title / description / tags / author, confirm what is sent; also
// edits an upload), My uploads (status incl. waiting for approval / reason, edit, delete). Tools ▸ Prefabs ▸ Online
// Custom Prefabs…, the Prefab Library's Online Prefabs… button and its Custom right-click menu (Publish Online…).
public partial class Main
{
    PanelContainer _shWin; TabContainer _shTabs; Label _shStatus;
    // browse
    LineEdit _shSearch; OptionButton _shTag, _shSort; ItemList _shList; Label _shPageLbl; Button _shPrev, _shNext;
    TextureRect _shDetPic; Label _shDetTitle, _shDetMeta, _shDetDesc, _shDetInfo; VBoxContainer _shDet; HBoxContainer _shStars;
    Button _shDl, _shDlPlace, _shReport, _shWeb;
    readonly List<OnlinePrefabItem> _shItems = new(); OnlinePrefabItem _shSel; int _shPage = 1, _shPages = 1, _shReq; long _shTotal;
    readonly Dictionary<string, Texture2D> _shThumbs = new(); readonly HashSet<string> _shThumbBusy = new();
    // publish
    OptionButton _shPubFile; TextureRect _shPubPic; LineEdit _shPubTitle, _shPubTags, _shPubAuthor; TextEdit _shPubDesc; Label _shPubInfo, _shPubHead;
    CheckBox _shPubOwn, _shPubReplFile, _shPubReplPic; Button _shPubBtn, _shPubCancel, _shPubRender; OptionButton _shPubView;
    readonly List<string> _shPubFiles = new(); OnlinePrefabPack _shPack; byte[] _shThumb; string _shEditId; int _shRenderGen;
    // my uploads
    Tree _shMine; Button _shMineEdit, _shMineDel, _shMineWeb; readonly List<OnlinePrefabItem> _shMineItems = new();
    static readonly (string key, string label)[] OnlinePrefabsReasons = { ("broken", "Broken or does not load"), ("offensive", "Offensive"), ("stolen", "Not made by the uploader"), ("spam", "Spam or advertising"), ("other", "Something else") };

    public void OnlinePrefabsOpen(int tab)
    {
        if (_shWin == null) OnlinePrefabsBuild();
        _shWin.Visible = true; _shWin.MoveToFront();
        _shTabs.CurrentTab = tab;
        OnlinePrefabsTabShown(tab);
    }

    void OnlinePrefabsToggle() { if (_shWin?.Visible == true) _shWin.Visible = false; else OnlinePrefabsOpen(0); }

    // Prefab Library: Online Prefabs… button (Main.cs BuildBrowser hook)
    void OnlinePrefabsLibButton(VBoxContainer box)
    {
        var b = new Button { Text = "Online Prefabs…", TooltipText = "Browse, download and publish custom prefabs shared on the Rust Build website" };
        b.Pressed += () => OnlinePrefabsOpen(0);
        box.AddChild(b);
    }

    // Prefab Library: right-click a custom prefab ▸ Publish Online… (Library.cs hook)
    void OnlinePrefabsPublishFile(string file)
    {
        OnlinePrefabsOpen(1);
        OnlinePrefabsPubEditCancel();
        OnlinePrefabsPubScan(file);
    }

    void OnlinePrefabsBuild()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        float w = Mathf.Min(MaxWinW(), 980), h = Mathf.Min(640, MaxWinH() - 20);
        _shWin = new PanelContainer { Name = "OnlinePrefabs", Position = new Vector2(Mathf.Max(20, (vs.X - w) * 0.5f), 80), Visible = false, Size = new Vector2(w, h) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        _shWin.AddChild(vb);
        _shTabs = new TabContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(640, 420) };
        vb.AddChild(_shTabs);
        _shTabs.AddChild(OnlinePrefabsBuildBrowse()); _shTabs.SetTabTitle(0, "Browse");
        _shTabs.AddChild(OnlinePrefabsBuildPublish()); _shTabs.SetTabTitle(1, "Publish");
        _shTabs.AddChild(OnlinePrefabsBuildMine()); _shTabs.SetTabTitle(2, "My uploads");
        _shTabs.TabChanged += t => OnlinePrefabsTabShown((int)t);
        _shStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0), Modulate = new Color(0.75f, 0.88f, 1f) };
        vb.AddChild(_shStatus);
        MakeFloating(_shWin, "Online Custom Prefabs", (int)w, (int)h);
    }

    void OnlinePrefabsMsg(string s, bool bad = false)
    {
        if (_shStatus == null) return;
        _shStatus.Text = s ?? ""; _shStatus.Modulate = bad ? new Color(1f, 0.62f, 0.45f) : new Color(0.75f, 0.88f, 1f);
        if (!string.IsNullOrEmpty(s)) GD.Print("[share] " + s);
    }

    void OnlinePrefabsTabShown(int tab)
    {
        if (tab == 0 && _shItems.Count == 0) _ = OnlinePrefabsFetch();
        if (tab == 1 && _shEditId == null) OnlinePrefabsPubScan(null, true);   // files may have been added or removed meanwhile
        if (tab == 2) _ = OnlinePrefabsMineRefresh();
    }

    // ---------------------------------------------------------------- Browse
    Control OnlinePrefabsBuildBrowse()
    {
        var root = new VBoxContainer { Name = "Browse" }; root.AddThemeConstantOverride("separation", 6);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 6);
        _shSearch = new LineEdit { PlaceholderText = "Search title, description, tags, author…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClearButtonEnabled = true };
        _shSearch.TextSubmitted += _a => { _shPage = 1; _ = OnlinePrefabsFetch(); };
        top.AddChild(_shSearch);
        _shTag = new OptionButton { TooltipText = "Show only custom prefabs with this tag", CustomMinimumSize = new Vector2(140, 0) };
        _shTag.AddItem("All tags"); _shTag.SetItemMetadata(0, "");
        _shTag.ItemSelected += _a => { _shPage = 1; _ = OnlinePrefabsFetch(); };
        top.AddChild(_shTag);
        _shSort = new OptionButton { TooltipText = "Order of the list" };
        _shSort.AddItem("Newest"); _shSort.AddItem("Most downloaded"); _shSort.AddItem("Top rated");
        _shSort.ItemSelected += _a => { _shPage = 1; _ = OnlinePrefabsFetch(); };
        top.AddChild(_shSort);
        var go = new Button { Text = "Search" }; go.Pressed += () => { _shPage = 1; _ = OnlinePrefabsFetch(); };
        top.AddChild(go);
        root.AddChild(top);
        var split = new HSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        root.AddChild(split);
        var left = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _shList = new ItemList
        {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, IconMode = ItemList.IconModeEnum.Top, MaxColumns = 0,
            FixedIconSize = new Vector2I(165, 110), FixedColumnWidth = 172, SameColumnWidth = true, MaxTextLines = 2, CustomMinimumSize = new Vector2(380, 300),
        };
        _shList.ItemSelected += i => OnlinePrefabsSelect((int)i);
        _shList.ItemActivated += i => { OnlinePrefabsSelect((int)i); _ = OnlinePrefabsDoDownload(true); };
        left.AddChild(_shList);
        var pg = new HBoxContainer(); pg.AddThemeConstantOverride("separation", 8);
        _shPrev = new Button { Text = "◀ Previous" }; _shPrev.Pressed += () => { if (_shPage > 1) { _shPage--; _ = OnlinePrefabsFetch(); } };
        _shNext = new Button { Text = "Next ▶" }; _shNext.Pressed += () => { if (_shPage < _shPages) { _shPage++; _ = OnlinePrefabsFetch(); } };
        _shPageLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, HorizontalAlignment = HorizontalAlignment.Center };
        pg.AddChild(_shPrev); pg.AddChild(_shPageLbl); pg.AddChild(_shNext);
        left.AddChild(pg);
        split.AddChild(left);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(320, 0), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _shDet = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Visible = false }; _shDet.AddThemeConstantOverride("separation", 5);
        scroll.AddChild(_shDet);
        split.AddChild(scroll);
        _shDetPic = new TextureRect { CustomMinimumSize = new Vector2(300, 200), StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize };
        _shDet.AddChild(_shDetPic);
        _shDetTitle = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        _shDetTitle.AddThemeFontSizeOverride("font_size", 17);
        _shDet.AddChild(_shDetTitle);
        _shDetMeta = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Modulate = new Color(0.8f, 0.82f, 0.86f) };
        _shDet.AddChild(_shDetMeta);
        _shDetDesc = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        _shDet.AddChild(_shDetDesc);
        _shDetInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Modulate = new Color(0.8f, 0.82f, 0.86f) };
        _shDet.AddChild(_shDetInfo);
        _shStars = new HBoxContainer(); _shStars.AddThemeConstantOverride("separation", 2);
        _shDet.AddChild(_shStars);
        var bt = new HBoxContainer(); bt.AddThemeConstantOverride("separation", 6);
        _shDl = new Button { Text = "Download", TooltipText = "Save it in your custom prefab folder (Online sub-folder); it shows in the Prefab Library under Custom" };
        _shDl.Pressed += () => _ = OnlinePrefabsDoDownload(false);
        _shDlPlace = new Button { Text = "Download & place", TooltipText = "Download it and arm it for placing: left-click on the map places it" };
        _shDlPlace.Pressed += () => _ = OnlinePrefabsDoDownload(true);
        bt.AddChild(_shDl); bt.AddChild(_shDlPlace);
        _shDet.AddChild(bt);
        var bt2 = new HBoxContainer(); bt2.AddThemeConstantOverride("separation", 6);
        _shWeb = new Button { Text = "Open on the website" }; _shWeb.Pressed += () => { if (_shSel != null) OS.ShellOpen(CoopUrlQuery(OnlinePrefabsUrl, "id=" + _shSel.Id)); };
        _shReport = new Button { Text = "Report…", TooltipText = "Tell the site owner about a broken, offensive or stolen custom prefab" };
        _shReport.Pressed += OnlinePrefabsReportDialog;
        bt2.AddChild(_shWeb); bt2.AddChild(_shReport);
        _shDet.AddChild(bt2);
        return root;
    }

    async Task OnlinePrefabsFetchTags()
    {
        var (j, err) = await OnlinePrefabsCall("tags=1", null, 10000);
        if (err != null || !IsInstanceValid(_shTag) || !j.TryGetProperty("tags", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        string cur = _shTag.Selected > 0 ? _shTag.GetItemMetadata(_shTag.Selected).AsString() : "";
        while (_shTag.ItemCount > 1) _shTag.RemoveItem(1);
        foreach (var t in arr.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Array || t.GetArrayLength() < 2 || t[0].ValueKind != JsonValueKind.String) continue;
            string tag = t[0].GetString(); if (!System.Text.RegularExpressions.Regex.IsMatch(tag, "^[a-z0-9-]{1,24}$")) continue;
            _shTag.AddItem($"{tag} ({(t[1].TryGetInt32(out int n) ? n : 0)})"); _shTag.SetItemMetadata(_shTag.ItemCount - 1, tag);
            if (tag == cur) _shTag.Selected = _shTag.ItemCount - 1;
        }
    }

    async Task OnlinePrefabsFetch()
    {
        int req = ++_shReq;
        string sort = _shSort.Selected switch { 1 => "downloads", 2 => "top", _ => "new" };
        string tag = _shTag.Selected > 0 ? _shTag.GetItemMetadata(_shTag.Selected).AsString() : "";
        string q = $"list=1&per=24&page={_shPage}&sort={sort}&q={System.Uri.EscapeDataString(_shSearch.Text.Trim())}" + (tag.Length > 0 ? "&tag=" + System.Uri.EscapeDataString(tag) : "");
        OnlinePrefabsMsg("Loading the online custom prefabs…");
        var (j, err) = await OnlinePrefabsCall(q, null);
        if (!IsInstanceValid(_shList) || req != _shReq) return;
        _shItems.Clear(); _shList.Clear(); _shSel = null; _shDet.Visible = false;
        if (err != null) { OnlinePrefabsMsg(err, true); _shPageLbl.Text = ""; _shPrev.Disabled = _shNext.Disabled = true; return; }
        if (j.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array) foreach (var e in arr.EnumerateArray()) { var it = OnlinePrefabsItemOf(e); if (OnlinePrefabsIsId(it.Id)) _shItems.Add(it); }
        _shTotal = OnlinePrefabsL(j, "total");
        _shPages = (int)System.Math.Max(1, (_shTotal + 23) / 24);
        _shPageLbl.Text = _shTotal == 0 ? "" : $"Page {_shPage} of {_shPages} · {_shTotal} custom prefabs";
        _shPrev.Disabled = _shPage <= 1; _shNext.Disabled = _shPage >= _shPages;
        foreach (var it in _shItems)
        {
            int i = _shList.AddItem($"{it.Title}\n{OnlinePrefabsStarText(it.Score)} {it.Votes} · {it.Downloads} ↓", _shThumbs.GetValueOrDefault(it.Id + "@" + it.Updated));
            _shList.SetItemTooltip(i, $"{it.Title} by {(it.Author.Length > 0 ? it.Author : "unknown")}\n{OnlinePrefabsContents(it.Prefabs, it.Types, it.Blocks, it.Paths, it.Io, it.Terrain > 0)}");
        }
        OnlinePrefabsMsg(_shTotal == 0 ? (_shSearch.Text.Trim().Length > 0 || tag.Length > 0 ? "Nothing matches that search." : "No custom prefabs have been shared yet. Be the first: open the Publish tab.") : $"{_shTotal} custom prefabs online.");
        _ = OnlinePrefabsFetchTags();
        foreach (var it in _shItems.ToList()) _ = OnlinePrefabsLoadThumb(it);
    }

    static string OnlinePrefabsStarText(double score) { int f = (int)System.Math.Round(score); return new string('★', f) + new string('☆', 5 - f); }

    async Task OnlinePrefabsLoadThumb(OnlinePrefabItem it)
    {
        string key = it.Id + "@" + it.Updated;
        if (_shThumbs.ContainsKey(key) || !_shThumbBusy.Add(key)) { OnlinePrefabsApplyThumb(it, key); return; }
        var (bytes, err) = await OnlinePrefabsGetBytes("thumb=" + it.Id + "&v=" + it.Updated, OnlinePrefabsThumbMax + 1024, 20000);
        _shThumbBusy.Remove(key);
        if (!IsInstanceValid(this) || err != null || bytes == null) return;
        var img = new Image();
        if (img.LoadWebpFromBuffer(bytes) != Error.Ok || img.GetWidth() > 1024 || img.GetHeight() > 1024) return;
        if (_shThumbs.Count > 300) _shThumbs.Clear();
        _shThumbs[key] = ImageTexture.CreateFromImage(img);
        OnlinePrefabsApplyThumb(it, key);
    }

    void OnlinePrefabsApplyThumb(OnlinePrefabItem it, string key)
    {
        if (!_shThumbs.TryGetValue(key, out var tex) || !IsInstanceValid(_shList)) return;
        int i = _shItems.IndexOf(it);
        if (i >= 0 && i < _shList.ItemCount) _shList.SetItemIcon(i, tex);
        if (_shSel == it) _shDetPic.Texture = tex;
    }

    void OnlinePrefabsSelect(int i)
    {
        if (i < 0 || i >= _shItems.Count) return;
        var it = _shSel = _shItems[i];
        _shDet.Visible = true;
        _shDetPic.Texture = _shThumbs.GetValueOrDefault(it.Id + "@" + it.Updated);
        _shDetTitle.Text = it.Title;
        _shDetMeta.Text = $"by {(it.Author.Length > 0 ? it.Author : "unknown")} · {System.DateTimeOffset.FromUnixTimeSeconds(it.Approved).LocalDateTime:d MMM yyyy}\n{OnlinePrefabsStarText(it.Score)} {it.Score:0.0} ({it.Votes} votes) · {it.Downloads} downloads";
        _shDetDesc.Text = it.Desc + (it.Tags.Length > 0 ? "\nTags: " + string.Join(", ", it.Tags) : "");
        bool have = OnlinePrefabsS.Downloads.TryGetValue(it.Id, out var p) && File.Exists(p);
        _shDetInfo.Text = $"{OnlinePrefabsContents(it.Prefabs, it.Types, it.Blocks, it.Paths, it.Io, it.Terrain > 0)} · {OnlinePrefabsKb(it.Size)}" + (have ? "\nAlready downloaded: " + Path.GetFileName(p) : "");
        OnlinePrefabsStarsRow(it);
        _shDl.Text = have ? "Download again" : "Download";
        _shDlPlace.Text = have ? "Place" : "Download & place";
        _ = OnlinePrefabsDetails(it);
    }

    // the stated prefab list (tooltip on the contents line)
    async Task OnlinePrefabsDetails(OnlinePrefabItem it)
    {
        var (j, err) = await OnlinePrefabsCall("item=" + it.Id, null, 10000);
        if (err != null || !IsInstanceValid(_shDetInfo) || _shSel != it || !j.TryGetProperty("item", out var e)) return;
        var full = OnlinePrefabsItemOf(e);
        it.Names = full.Names;
        _shDetInfo.TooltipText = it.Names.Length == 0 ? "" : "Prefabs it uses:\n" + string.Join("\n", it.Names.Take(60)) + (it.Names.Length > 60 ? $"\n… and {it.Names.Length - 60} more" : "");
        _shDetInfo.MouseFilter = Control.MouseFilterEnum.Stop;
    }

    void OnlinePrefabsStarsRow(OnlinePrefabItem it)
    {
        foreach (var c in _shStars.GetChildren()) c.QueueFree();
        int mine = OnlinePrefabsS.Votes.GetValueOrDefault(it.Id);
        _shStars.AddChild(new Label { Text = "Your vote:" });
        for (int s = 1; s <= 5; s++)
        {
            int stars = s;
            var b = new Button { Text = s <= mine ? "★" : "☆", Flat = true, TooltipText = $"{s} star{(s > 1 ? "s" : "")}" };
            b.AddThemeFontSizeOverride("font_size", 20);
            b.AddThemeColorOverride("font_color", new Color(0.95f, 0.75f, 0.25f));
            b.Pressed += () => _ = OnlinePrefabsDoVote(it, stars == mine ? 0 : stars);
            _shStars.AddChild(b);
        }
        if (mine > 0) _shStars.AddChild(new Label { Text = "(click again to remove)", Modulate = new Color(0.75f, 0.77f, 0.8f) });
    }

    async Task OnlinePrefabsDoVote(OnlinePrefabItem it, int stars)
    {
        var (score, votes, err) = await OnlinePrefabsVote(it.Id, stars);
        if (err != null) { OnlinePrefabsMsg(err, true); return; }
        it.Score = score; it.Votes = votes;
        OnlinePrefabsMsg(stars > 0 ? $"Thanks for your vote ({stars} star{(stars > 1 ? "s" : "")})." : "Your vote was removed.");
        if (_shSel == it) { int i = _shItems.IndexOf(it); OnlinePrefabsSelect(i); if (i >= 0) _shList.SetItemText(i, $"{it.Title}\n{OnlinePrefabsStarText(it.Score)} {it.Votes} · {it.Downloads} ↓"); }
    }

    async Task OnlinePrefabsDoDownload(bool place)
    {
        var it = _shSel; if (it == null) return;
        string path = null;
        if (place && OnlinePrefabsS.Downloads.TryGetValue(it.Id, out var have) && File.Exists(have)) path = have;
        else
        {
            OnlinePrefabsMsg($"Downloading {it.Title}…");
            var g = await OnlinePrefabsDownload(it);
            if (!IsInstanceValid(this)) return;
            if (g.Error != null) { OnlinePrefabsMsg(g.Error, true); return; }
            path = g.Path;
            it.Downloads++;
            string msg = $"Saved {Path.GetFileName(path)} in your custom prefab folder (Online). It is in the Prefab Library under Custom.";
            if (g.Unknown > 0)
            {
                msg = $"{g.Unknown} of the {g.Kinds} prefab kinds in \"{it.Title}\" are not in your game files (made with a newer or modded game?). They are left out when you place it.";
                var d = new AcceptDialog { Title = "Online custom prefab", DialogText = msg + "\n\nUnknown prefab ids: " + string.Join(", ", g.UnknownIds) + (g.Unknown > g.UnknownIds.Count ? " …" : "") };
                AddChild(d); d.Confirmed += d.QueueFree; d.Canceled += d.QueueFree; d.PopupCentered();
            }
            OnlinePrefabsMsg(msg, g.Unknown > 0);
            if (_shSel == it) OnlinePrefabsSelect(_shItems.IndexOf(it));
        }
        if (place)
        {
            if (OnlinePrefabsArm(path)) OnlinePrefabsMsg($"{it.Title} is armed: left-click on the map to place it ([[R]] turns it, [[Esc]] stops).".Replace("[[", "").Replace("]]", ""));
            else OnlinePrefabsMsg("Open a map first, then click Place.", true);
        }
    }

    void OnlinePrefabsReportDialog()
    {
        var it = _shSel; if (it == null) return;
        var d = new ConfirmationDialog { Title = "Report " + it.Title, OkButtonText = "Send report" };
        var v = new VBoxContainer();
        v.AddChild(new Label { Text = "What is wrong with this custom prefab?" });
        var why = new OptionButton(); foreach (var r in OnlinePrefabsReasons) why.AddItem(r.label);
        v.AddChild(why);
        var note = new LineEdit { PlaceholderText = "Optional note for the site owner", MaxLength = 200, CustomMinimumSize = new Vector2(340, 0) };
        v.AddChild(note);
        d.AddChild(v); AddChild(d);
        d.Confirmed += async () => { string m = await OnlinePrefabsReport(it.Id, OnlinePrefabsReasons[System.Math.Max(0, why.Selected)].key, note.Text); OnlinePrefabsMsg(m); d.QueueFree(); };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }

    // ---------------------------------------------------------------- Publish
    Control OnlinePrefabsBuildPublish()
    {
        var sc = new ScrollContainer { Name = "Publish", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var root = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; root.AddThemeConstantOverride("separation", 14);
        sc.AddChild(root);
        var left = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; left.AddThemeConstantOverride("separation", 6);
        root.AddChild(left);
        _shPubHead = new Label { Text = "Share one of your custom prefabs on the Rust Build website.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        left.AddChild(_shPubHead);
        HBoxContainer Row(string label, Control c, string tip)
        {
            var row = new HBoxContainer { TooltipText = tip };
            row.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(110, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; c.TooltipText = tip;
            row.AddChild(c); left.AddChild(row); return row;
        }
        _shPubFile = new OptionButton { FitToLongestItem = false, ClipText = true };
        _shPubFile.ItemSelected += _ => OnlinePrefabsPubPicked();
        var fr = Row("Custom prefab", _shPubFile, "One of the custom prefabs in your custom prefab folder");
        var rescan = new Button { Text = "↻", TooltipText = "Look for custom prefabs again" }; rescan.Pressed += () => OnlinePrefabsPubScan(null);
        fr.AddChild(rescan);
        _shPubTitle = new LineEdit { MaxLength = OnlinePrefabsTitleMax, PlaceholderText = "3–60 characters" };
        Row("Title", _shPubTitle, "Shown under the picture in the list");
        _shPubDesc = new TextEdit { CustomMinimumSize = new Vector2(0, 92), WrapMode = TextEdit.LineWrappingMode.Boundary, PlaceholderText = "What it is, where it fits, anything to know when placing it (up to 1000 characters)" };
        Row("Description", _shPubDesc, "Up to 1000 characters, 15 lines");
        _shPubTags = new LineEdit { PlaceholderText = "e.g. base, castle, monument (up to 8, comma separated)" };
        Row("Tags", _shPubTags, "Up to 8 tags, 2–24 letters a–z, digits or dashes, separated by commas");
        _shPubAuthor = new LineEdit { MaxLength = OnlinePrefabsAuthorMax, PlaceholderText = "optional", Text = OnlinePrefabsS.Author };
        Row("Author name", _shPubAuthor, "Optional name shown with your upload (up to 32 characters)");
        _shPubReplFile = new CheckBox { Text = "Replace the file with the custom prefab chosen above", Visible = false };
        _shPubReplPic = new CheckBox { Text = "Replace the picture with the one shown", Visible = false };
        _shPubReplFile.Toggled += _ => OnlinePrefabsPubInfo(); _shPubReplPic.Toggled += _ => OnlinePrefabsPubInfo();
        left.AddChild(_shPubReplFile); left.AddChild(_shPubReplPic);
        _shPubOwn = new CheckBox { Text = "I made this custom prefab (or may share it)" };
        _shPubOwn.Toggled += _ => OnlinePrefabsPubInfo();
        left.AddChild(_shPubOwn);
        _shPubInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Modulate = new Color(0.8f, 0.82f, 0.86f) };
        left.AddChild(_shPubInfo);
        var bt = new HBoxContainer(); bt.AddThemeConstantOverride("separation", 8);
        _shPubBtn = new Button { Text = "Publish…", CustomMinimumSize = new Vector2(110, 0) };
        _shPubBtn.Pressed += OnlinePrefabsPubConfirm;
        _shPubCancel = new Button { Text = "Cancel edit", Visible = false };
        _shPubCancel.Pressed += OnlinePrefabsPubEditCancel;
        bt.AddChild(_shPubBtn); bt.AddChild(_shPubCancel);
        left.AddChild(bt);
        var right = new VBoxContainer(); right.AddThemeConstantOverride("separation", 6);
        _shPubPic = new TextureRect { CustomMinimumSize = new Vector2(300, 200), StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize };
        right.AddChild(_shPubPic);
        _shPubRender = new Button { Text = "Render the picture again", TooltipText = "The picture is made from the custom prefab, like the Prefab Library preview" };
        _shPubRender.Pressed += () => _ = OnlinePrefabsPubRender();
        const string viewTip = "Which side of the custom prefab the picture shows (north = the custom prefab's north as saved)";
        var vr = new HBoxContainer { TooltipText = viewTip }; vr.AddThemeConstantOverride("separation", 4);
        vr.AddChild(new Label { Text = "Picture from", TooltipText = viewTip, MouseFilter = Control.MouseFilterEnum.Pass });
        var rl = new Button { Text = "⟲", TooltipText = "Turn the camera 45° anticlockwise" };
        _shPubView = new OptionButton { TooltipText = viewTip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var v in OnlinePrefabsViews) _shPubView.AddItem(v.label);
        _shPubView.Selected = OnlinePrefabsViewDefault;
        var rr = new Button { Text = "⟳", TooltipText = "Turn the camera 45° clockwise" };
        void Turn(int step) { int s = _shPubView.Selected; _shPubView.Selected = s >= 8 ? (step > 0 ? 0 : 7) : (s + step + 8) % 8; _ = OnlinePrefabsPubRender(); }
        rl.Pressed += () => Turn(-1); rr.Pressed += () => Turn(1);
        _shPubView.ItemSelected += _v => _ = OnlinePrefabsPubRender();
        vr.AddChild(rl); vr.AddChild(_shPubView); vr.AddChild(rr);
        right.AddChild(vr);
        right.AddChild(_shPubRender);
        root.AddChild(right);
        return sc;
    }

    void OnlinePrefabsPubScan(string select, bool onlyIfChanged = false)
    {
        var files = new List<string>();
        try
        {
            if (Directory.Exists(CustomPrefabDir))
                foreach (var f in Directory.GetFiles(CustomPrefabDir, "*.prefab", SearchOption.AllDirectories).OrderBy(s => s, System.StringComparer.OrdinalIgnoreCase))
                    if (!f.StartsWith(OnlinePrefabsDir + Path.DirectorySeparatorChar, System.StringComparison.OrdinalIgnoreCase)) files.Add(f);   // downloads are other people's
        }
        catch { }
        if (onlyIfChanged && files.SequenceEqual(_shPubFiles)) return;
        string cur = _shPubFile.Selected >= 0 && _shPubFile.Selected < _shPubFiles.Count ? _shPubFiles[_shPubFile.Selected] : null;
        select ??= cur != null && files.Contains(cur) ? cur : null;
        _shPubFiles.Clear(); _shPubFile.Clear();
        foreach (var f in files) { _shPubFiles.Add(f); _shPubFile.AddItem(Path.GetRelativePath(CustomPrefabDir, f).Replace('\\', '/')); }
        if (_shPubFiles.Count == 0) { _shPack = null; _shThumb = null; _shPubPic.Texture = null; OnlinePrefabsPubInfo(); return; }
        int i = select == null ? 0 : _shPubFiles.FindIndex(f => string.Equals(Path.GetFullPath(f), Path.GetFullPath(select), System.StringComparison.OrdinalIgnoreCase));
        _shPubFile.Selected = System.Math.Max(0, i);
        OnlinePrefabsPubPicked();
    }

    void OnlinePrefabsPubPicked()
    {
        int i = _shPubFile.Selected;
        if (i < 0 || i >= _shPubFiles.Count) return;
        _shPack = OnlinePrefabsPrepare(_shPubFiles[i]);
        if ((_shEditId == null && _shPubTitle.Text.Trim().Length == 0) || _shPubTitle.HasMeta("auto"))
        {
            string t = Path.GetFileNameWithoutExtension(_shPubFiles[i]).Replace('_', ' ').Trim();
            _shPubTitle.Text = t.Length > OnlinePrefabsTitleMax ? t[..OnlinePrefabsTitleMax] : t; _shPubTitle.SetMeta("auto", true);
        }
        _ = OnlinePrefabsPubRender();
        OnlinePrefabsPubInfo();
    }

    async Task OnlinePrefabsPubRender()
    {
        int gen = ++_shRenderGen;
        int i = _shPubFile.Selected;
        if (i < 0 || i >= _shPubFiles.Count) return;
        _shThumb = null; OnlinePrefabsPubInfo();
        if (world == null || bundles == null) { OnlinePrefabsMsg("Open a map first: the picture is rendered from the game files.", true); return; }
        _shPubRender.Disabled = true;
        var (webp, img) = await OnlinePrefabsRenderThumb(_shPubFiles[i], _shPubView?.Selected ?? OnlinePrefabsViewDefault);
        if (!IsInstanceValid(_shPubPic) || gen != _shRenderGen) return;
        _shPubRender.Disabled = false;
        _shThumb = webp;
        _shPubPic.Texture = img == null ? null : ImageTexture.CreateFromImage(img);
        if (webp == null) OnlinePrefabsMsg("Couldn't render a picture of this custom prefab (nothing to show?).", true);
        OnlinePrefabsPubInfo();
    }

    void OnlinePrefabsPubInfo()
    {
        if (_shPubInfo == null) return;
        bool edit = _shEditId != null;
        bool sendFile = !edit || _shPubReplFile.ButtonPressed, sendPic = !edit || _shPubReplPic.ButtonPressed;
        string s;
        if (_shPubFiles.Count == 0 && !edit) s = "You have no custom prefabs yet. Make one with Create Custom Prefab… or Save Selection as Custom Prefab, then come back.";
        else if (sendFile && _shPack?.Error != null) s = _shPack.Error;
        else
        {
            var parts = new List<string>();
            if (sendFile && _shPack != null) parts.Add($"the file {Path.GetFileName(_shPack.Path)} ({OnlinePrefabsKb(_shPack.Bytes.Length)}: {_shPack.Contents}{(_shPack.Resaved ? ", " + _shPack.ResaveWhy : "")})");
            if (sendPic) parts.Add(_shThumb != null ? $"the picture shown ({OnlinePrefabsKb(_shThumb.Length)})" : "the picture (still rendering)");
            parts.Add("the title, description, tags and author name");
            s = "What will be sent: " + string.Join(", ", parts) + ". Nothing else from your PC is sent. "
                + (edit ? "The change shows on the website after the site owner approves it." : "Your upload shows on the website after the site owner approves it; My uploads keeps the key to edit or delete it.");
        }
        _shPubInfo.Text = s;
        bool ready = (edit || (_shPack != null && _shPack.Error == null && _shThumb != null)) && (!sendFile || (_shPack != null && _shPack.Error == null)) && (!sendPic || _shThumb != null) && _shPubOwn.ButtonPressed;
        _shPubBtn.Disabled = !ready;
        _shPubBtn.Text = edit ? "Save changes…" : "Publish…";
    }

    void OnlinePrefabsPubConfirm()
    {
        bool edit = _shEditId != null;
        var d = new ConfirmationDialog { Title = edit ? "Save changes online" : "Publish online", OkButtonText = edit ? "Save changes" : "Publish" };
        d.DialogText = (edit ? "Send these changes to the Rust Build website?\n\n" : $"Publish \"{_shPubTitle.Text.Trim()}\" on the Rust Build website?\n\n") + _shPubInfo.Text;
        d.DialogAutowrap = true; d.MinSize = new Vector2I(460, 0);
        AddChild(d);
        d.Confirmed += () => { d.QueueFree(); _ = OnlinePrefabsPubSend(); };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }

    async Task OnlinePrefabsPubSend()
    {
        bool edit = _shEditId != null;
        var pack = !edit || _shPubReplFile.ButtonPressed ? _shPack : null;
        var thumb = !edit || _shPubReplPic.ButtonPressed ? _shThumb : null;
        _shPubBtn.Disabled = true;
        OnlinePrefabsMsg(edit ? "Sending the changes…" : "Uploading…");
        var (ok, msg, _) = await OnlinePrefabsSend(_shEditId, _shPubTitle.Text, _shPubDesc.Text, _shPubTags.Text, _shPubAuthor.Text, pack, thumb);
        if (!IsInstanceValid(_shPubBtn)) return;
        OnlinePrefabsMsg(ok ? (msg.Length > 0 ? msg : "Sent.") : msg, !ok);
        OnlinePrefabsPubInfo();
        if (!ok) return;
        OnlinePrefabsPubEditCancel();
        _shTabs.CurrentTab = 2;
    }

    void OnlinePrefabsPubEditCancel()
    {
        _shEditId = null;
        _shPubReplFile.Visible = _shPubReplPic.Visible = _shPubCancel.Visible = false;
        _shPubHead.Text = "Share one of your custom prefabs on the Rust Build website.";
        _shPubTitle.Text = ""; _shPubDesc.Text = ""; _shPubTags.Text = ""; _shPubOwn.ButtonPressed = false;
        _shPubTitle.SetMeta("auto", true);
        if (_shPubFile.Selected >= 0 && _shPubFile.Selected < _shPubFiles.Count) { string t = Path.GetFileNameWithoutExtension(_shPubFiles[_shPubFile.Selected]).Replace('_', ' ').Trim(); _shPubTitle.Text = t.Length > OnlinePrefabsTitleMax ? t[..OnlinePrefabsTitleMax] : t; }
        OnlinePrefabsPubInfo();
    }

    void OnlinePrefabsPubEdit(OnlinePrefabItem it)
    {
        _shTabs.CurrentTab = 1;
        if (_shPubFiles.Count == 0) OnlinePrefabsPubScan(null);
        _shEditId = it.Id;
        _shPubHead.Text = $"Editing \"{it.Title}\". The change waits for the site owner's approval; until then the current version stays listed.";
        _shPubTitle.Text = it.Title; _shPubTitle.RemoveMeta("auto");
        _shPubDesc.Text = it.Desc; _shPubTags.Text = string.Join(", ", it.Tags); _shPubAuthor.Text = it.Author;
        _shPubReplFile.Visible = _shPubReplPic.Visible = _shPubCancel.Visible = true;
        _shPubReplFile.ButtonPressed = false; _shPubReplPic.ButtonPressed = false; _shPubOwn.ButtonPressed = false;
        var up = OnlinePrefabsS.Uploads.FirstOrDefault(u => u.Id == it.Id);
        if (up != null && File.Exists(up.File)) OnlinePrefabsPubScan(up.File);
        OnlinePrefabsPubInfo();
    }

    // ---------------------------------------------------------------- My uploads
    Control OnlinePrefabsBuildMine()
    {
        var root = new VBoxContainer { Name = "My uploads" }; root.AddThemeConstantOverride("separation", 6);
        root.AddChild(new Label { Text = "Custom prefabs you published from this PC. The key to edit or delete them is kept in Rust Build's user data (online_prefabs.json).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0), Modulate = new Color(0.8f, 0.82f, 0.86f) });
        _shMine = new Tree { HideRoot = true, Columns = 5, ColumnTitlesVisible = true, SelectMode = Tree.SelectModeEnum.Row, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(600, 240) };
        string[] cols = { "Title", "Status", "Downloads", "Rating", "Note" }; int[] widths = { 180, 190, 80, 90, 200 };
        for (int c = 0; c < cols.Length; c++) { _shMine.SetColumnTitle(c, cols[c]); _shMine.SetColumnTitleAlignment(c, HorizontalAlignment.Left); _shMine.SetColumnCustomMinimumWidth(c, widths[c]); _shMine.SetColumnExpand(c, c is 0 or 4); _shMine.SetColumnClipContent(c, true); }
        _shMine.ItemSelected += OnlinePrefabsMineButtons;
        root.AddChild(_shMine);
        var bt = new HBoxContainer(); bt.AddThemeConstantOverride("separation", 8);
        var refresh = new Button { Text = "Refresh" }; refresh.Pressed += () => _ = OnlinePrefabsMineRefresh();
        _shMineEdit = new Button { Text = "Edit…", TooltipText = "Change the title, description, tags, author, file or picture (waits for approval again)" };
        _shMineEdit.Pressed += () => { var it = OnlinePrefabsMineSel(); if (it != null) OnlinePrefabsPubEdit(it); };
        _shMineDel = new Button { Text = "Delete…", TooltipText = "Remove it from the website" };
        _shMineDel.Pressed += OnlinePrefabsMineDelete;
        _shMineWeb = new Button { Text = "Open on the website" };
        _shMineWeb.Pressed += () => { var it = OnlinePrefabsMineSel(); if (it != null) OS.ShellOpen(CoopUrlQuery(OnlinePrefabsUrl, "id=" + it.Id)); };
        bt.AddChild(refresh); bt.AddChild(_shMineEdit); bt.AddChild(_shMineDel); bt.AddChild(_shMineWeb);
        root.AddChild(bt);
        return root;
    }

    OnlinePrefabItem OnlinePrefabsMineSel() { var s = _shMine?.GetSelected(); if (s == null) return null; int i = s.GetMetadata(0).AsInt32(); return i >= 0 && i < _shMineItems.Count ? _shMineItems[i] : null; }

    void OnlinePrefabsMineButtons()
    {
        var it = OnlinePrefabsMineSel();
        bool live = it != null && it.Status is "pending" or "approved" or "rejected" or "hidden";
        _shMineEdit.Disabled = !live; _shMineDel.Disabled = it == null; _shMineWeb.Disabled = it?.Status != "approved";
    }

    static string OnlinePrefabsStatusText(OnlinePrefabItem it) => it.Status switch
    {
        "pending" => "Waiting for approval",
        "approved" => it.PendingEdit ? "Listed · change waiting for approval" : "Listed",
        "rejected" => "Not approved",
        "hidden" => "Hidden (being reviewed)",
        "gone" => "Removed from the website",
        "token" => "Wrong key (can't edit)",
        _ => it.Status,
    };

    async Task OnlinePrefabsMineRefresh()
    {
        if (_shMine == null) return;
        OnlinePrefabsMsg(OnlinePrefabsS.Uploads.Count == 0 ? "You haven't published anything from this PC yet." : "Checking your uploads…");
        var (list, err) = await OnlinePrefabsMine();
        if (!IsInstanceValid(_shMine)) return;
        _shMine.Clear(); _shMineItems.Clear();
        var root = _shMine.CreateItem();
        if (err != null)
        {
            OnlinePrefabsMsg(err, true);
            foreach (var u in OnlinePrefabsS.Uploads) { var r = _shMine.CreateItem(root); r.SetText(0, u.Title); r.SetText(1, "(offline)"); r.SetMetadata(0, -1); }
            OnlinePrefabsMineButtons(); return;
        }
        foreach (var it in list)
        {
            var up = OnlinePrefabsS.Uploads.FirstOrDefault(u => u.Id == it.Id);
            if (it.Title.Length == 0) it.Title = up?.Title ?? it.Id;
            _shMineItems.Add(it);
            var r = _shMine.CreateItem(root);
            r.SetText(0, it.Title); r.SetText(1, OnlinePrefabsStatusText(it));
            r.SetText(2, it.Status == "approved" ? it.Downloads.ToString() : "");
            r.SetText(3, it.Status == "approved" && it.Votes > 0 ? $"{it.Score:0.0} ★ ({it.Votes})" : "");
            r.SetText(4, it.Reason); r.SetTooltipText(4, it.Reason);
            r.SetMetadata(0, _shMineItems.Count - 1);
            var col = it.Status switch { "approved" => new Color(0.6f, 1f, 0.7f), "pending" => new Color(1f, 0.85f, 0.45f), "rejected" or "hidden" or "token" => new Color(1f, 0.6f, 0.45f), _ => new Color(0.7f, 0.7f, 0.7f) };
            r.SetCustomColor(1, col);
        }
        if (OnlinePrefabsS.Uploads.Count > 0) OnlinePrefabsMsg($"{list.Count(i => i.Status == "approved")} listed, {list.Count(i => i.Status == "pending" || i.PendingEdit)} waiting for approval, {list.Count(i => i.Status is "rejected" or "hidden")} not shown.");
        OnlinePrefabsMineButtons();
    }

    void OnlinePrefabsMineDelete()
    {
        var it = OnlinePrefabsMineSel(); if (it == null) return;
        var d = new ConfirmationDialog { Title = "Delete online", DialogText = $"Remove \"{it.Title}\" from the Rust Build website? Your own file stays in your custom prefab folder.", OkButtonText = "Delete" };
        AddChild(d);
        d.Confirmed += async () =>
        {
            d.QueueFree();
            string err = it.Status is "gone" or "token" ? null : await OnlinePrefabsDelete(it.Id);
            if (err == null && it.Status is "gone" or "token") { OnlinePrefabsS.Uploads.RemoveAll(u => u.Id == it.Id); OnlinePrefabsSave(); }
            OnlinePrefabsMsg(err ?? $"\"{it.Title}\" was removed.", err != null);
            _ = OnlinePrefabsMineRefresh();
        };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }
}
