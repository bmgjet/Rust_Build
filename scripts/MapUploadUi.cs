using Godot;
using System;
using System.Linq;

namespace RustBuild;

// Upload Map window (Help menu): source (open map / a .map file), Upload with progress and Cancel, the URL with Copy, and the
// list of every uploaded map (Copy / Test / Open / Forget, Clear All).
public partial class Main
{
    PanelContainer _upWin;
    OptionButton _upSrc;
    LineEdit _upFile, _upUrl;
    Button _upBrowse, _upGo, _upCancel, _upCopy, _upClear;
    ProgressBar _upBar;
    Label _upStatus, _upHdr;
    VBoxContainer _upList;
    FileDialog _upDlg;
    Godot.Timer _upTimer;
    string _upStatusText = "";

    public void ToggleUploadWindow()
    {
        if (_upWin == null) UpBuildWindow();
        _upWin.Visible = !_upWin.Visible;
        if (_upWin.Visible) { _upWin.MoveToFront(); UpUiRefresh(); }
    }

    void UpBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _upWin = new PanelContainer { Name = "UploadMap", Position = new Vector2(120, 110), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        var intro = new Label
        {
            Text = "Uploads a map to the map hosting Rust servers use for custom maps and gives you its download URL (for server.levelurl, or to share the map).",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(560, 0), Modulate = new Color(1, 1, 1, 0.75f),
        };
        vb.AddChild(intro);

        var srcRow = new HBoxContainer(); srcRow.AddThemeConstantOverride("separation", 6);
        srcRow.AddChild(new Label { Text = "Upload" });
        _upSrc = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "The open map (with your unsaved changes) or a .map file on disk" };
        _upSrc.AddItem("The open map"); _upSrc.AddItem("A .map file");
        _upSrc.ItemSelected += _ => UpUiRefresh();
        srcRow.AddChild(_upSrc);
        _upFile = new LineEdit { PlaceholderText = "choose a .map file", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(220, 0) };
        _upFile.TextChanged += _ => UpUiRefresh();
        srcRow.AddChild(_upFile);
        _upBrowse = new Button { Text = "Browse…", FocusMode = Control.FocusModeEnum.None };
        _upBrowse.Pressed += UpBrowse;
        srcRow.AddChild(_upBrowse);
        vb.AddChild(srcRow);

        var goRow = new HBoxContainer(); goRow.AddThemeConstantOverride("separation", 6);
        _upGo = new Button { Text = "Upload", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(110, 0) };
        _upGo.Pressed += () => _ = UpGoPressed();
        _upCancel = new Button { Text = "Cancel", FocusMode = Control.FocusModeEnum.None, TooltipText = "Stop the upload or download" };
        _upCancel.Pressed += () => _upJob?.Cts.Cancel();
        _upBar = new ProgressBar { MinValue = 0, MaxValue = 1, Step = 0.001, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, ShowPercentage = true };
        goRow.AddChild(_upGo); goRow.AddChild(_upCancel); goRow.AddChild(_upBar);
        vb.AddChild(goRow);
        _upStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(560, 0) };
        vb.AddChild(_upStatus);

        var urlRow = new HBoxContainer(); urlRow.AddThemeConstantOverride("separation", 6);
        urlRow.AddChild(new Label { Text = "Download URL" });
        _upUrl = new LineEdit { Editable = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "appears here after an upload" };
        _upCopy = new Button { Text = "Copy", FocusMode = Control.FocusModeEnum.None, TooltipText = "Copy the URL to the clipboard" };
        _upCopy.Pressed += () => UpCopy(_upUrl.Text);
        urlRow.AddChild(_upUrl); urlRow.AddChild(_upCopy);
        vb.AddChild(urlRow);

        vb.AddChild(new HSeparator());
        var hdrRow = new HBoxContainer();
        _upHdr = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _upClear = new Button { Text = "Clear All", FocusMode = Control.FocusModeEnum.None, TooltipText = "Forget every URL in the list (the maps stay online)" };
        _upClear.Pressed += UpConfirmClearAll;
        hdrRow.AddChild(_upHdr); hdrRow.AddChild(_upClear);
        vb.AddChild(hdrRow);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(560, 240), SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _upList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; _upList.AddThemeConstantOverride("separation", 4);
        scroll.AddChild(_upList);
        vb.AddChild(scroll);

        _upTimer = new Godot.Timer { WaitTime = 0.1, Autostart = true };
        _upTimer.Timeout += UpPoll;
        vb.AddChild(_upTimer);
        _upWin.AddChild(vb);
        _uiLayer.AddChild(_upWin);
        MakeFloating(_upWin, "Upload Map", 600, 0);
    }

    void UpBrowse()
    {
        if (_upDlg == null)
        {
            _upDlg = new FileDialog
            {
                ModeOverridesTitle = false, Title = "Choose a map to upload (.map)", Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.OpenFile, Filters = new[] { "*.map ; Rust Map" },
            };
            _upDlg.FileSelected += f => { _upFile.Text = f; _upSrc.Selected = 1; UpUiRefresh(); };
            AddChild(_upDlg);
        }
        _upDlg.PopupCenteredRatio(0.7f);
    }

    async System.Threading.Tasks.Task UpGoPressed()
    {
        string err = await UpStartUpload(_upSrc.Selected == 0 ? null : _upFile.Text.Trim());
        if (err != null && err != "busy") UpSetStatus(err);
    }

    void UpSetStatus(string s) { _upStatusText = s ?? ""; if (_upStatus != null) _upStatus.Text = _upStatusText; }

    void UpCopy(string url)
    {
        if (string.IsNullOrEmpty(url)) return;
        DisplayServer.ClipboardSet(url);
        UpSetStatus("Copied: " + url);
    }

    void UpUiProgress(UpJob job)
    {
        if (_upBar == null) return;
        long t = System.Threading.Interlocked.Read(ref job.Total), d = System.Threading.Interlocked.Read(ref job.Done);
        _upBar.Value = t > 0 ? Math.Clamp((double)d / t, 0, 1) : 0;
        string verb = job.Kind == "upload" ? job.Status : job.Kind == "test" ? $"Testing {job.Rec.Name}…" : $"Downloading {job.Rec.Name}…";
        _upStatus.Text = t > 0 ? $"{verb}  {UpSize(d)} of {UpSize(t)}" : verb;
    }

    void UpUiRefresh()
    {
        if (_upWin == null) return;
        bool busy = UpBusy;
        _upFile.Editable = !busy; _upBrowse.Disabled = busy; _upSrc.Disabled = busy;
        _upFile.Visible = _upBrowse.Visible = _upSrc.Selected == 1;
        bool can = _upSrc.Selected == 0 ? _world != null : _upFile.Text.Trim().EndsWith(".map", StringComparison.OrdinalIgnoreCase);
        _upGo.Disabled = busy || !can;
        _upGo.TooltipText = can ? "Upload the map and get its download URL" : _upSrc.Selected == 0 ? "Open a map first" : "Choose a .map file first";
        _upCancel.Disabled = !busy;
        _upBar.ShowPercentage = busy;
        if (!busy) { _upBar.Value = 0; _upStatus.Text = _upStatusText; }
        _upUrl.Text = _upLastUrl; _upCopy.Disabled = string.IsNullOrEmpty(_upLastUrl);
        var recs = UpRecs;
        _upHdr.Text = recs.Count == 0 ? "Uploaded maps: none yet" : $"Uploaded maps ({recs.Count})";
        _upClear.Disabled = busy || recs.Count == 0;
        foreach (var c in _upList.GetChildren()) { _upList.RemoveChild(c); c.QueueFree(); }
        foreach (var r in recs) _upList.AddChild(UpRow(r, busy));
    }

    Control UpRow(UpRec r, bool busy)
    {
        var pc = new PanelContainer();
        pc.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(1, 1, 1, 0.04f), ContentMarginLeft = 6, ContentMarginRight = 6, ContentMarginTop = 4, ContentMarginBottom = 4, CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 2);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 8);
        var name = new Label { Text = r.Name, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        name.AddThemeColorOverride("font_color", new Color(0.85f, 0.92f, 1f));
        var info = new Label { Text = $"{r.Date}   {UpSize(r.Size)}", Modulate = new Color(1, 1, 1, 0.7f) };
        string tt = r.Test switch { "ok" => "online", "gone" => "gone", "error" => "test failed", _ => "" };
        var test = new Label { Text = tt, TooltipText = string.IsNullOrEmpty(r.TestDate) ? "" : "Last checked " + r.TestDate };
        test.AddThemeColorOverride("font_color", r.Test == "ok" ? new Color(0.5f, 0.9f, 0.5f) : r.Test == "gone" ? new Color(1f, 0.45f, 0.4f) : new Color(1f, 0.75f, 0.35f));
        top.AddChild(name); top.AddChild(info); top.AddChild(test);
        vb.AddChild(top);
        var bot = new HBoxContainer(); bot.AddThemeConstantOverride("separation", 4);
        var url = new LineEdit { Text = r.Url, Editable = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        bot.AddChild(url);
        Button B(string t, string tip, Action a, bool dis = false)
        {
            var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None, Disabled = dis };
            b.Pressed += a; bot.AddChild(b); return b;
        }
        B("Copy", "Copy the URL to the clipboard", () => UpCopy(r.Url));
        B("Test", "Download the map again to check it is still online (the download is not kept)", () => UpStartDownload(r, false), busy);
        B("Open", "Download the map and open it in the editor", () => UpConfirmOpen(r), busy);
        B("Forget URL", "Remove this entry from the list (the map stays online)", () => UpForget(r), busy);
        vb.AddChild(bot);
        pc.AddChild(vb);
        return pc;
    }

    void UpConfirmClearAll()
    {
        var d = new ConfirmationDialog { Title = "Clear All", DialogText = $"Forget all {UpRecs.Count} uploaded map URLs?\nThe maps stay online; only this list is cleared.", OkButtonText = "Clear All", Exclusive = true };
        AddChild(d);
        d.Confirmed += () => { UpClearAll(); UpSetStatus("The list was cleared."); UpUiRefresh(); d.QueueFree(); };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }

    // Open from URL: the open map's unsaved changes are offered for saving first
    void UpConfirmOpen(UpRec r)
    {
        if (UpBusy) return;
        if (_world == null || !LoadNeedsSnapshot()) { UpStartDownload(r, true); return; }
        var d = new ConfirmationDialog { Title = "Open " + r.Name, DialogText = "The open map may have unsaved changes.\nSave it before opening the downloaded map?", OkButtonText = "Open without saving", Exclusive = true };
        bool canSave = !_coopClient && !string.IsNullOrEmpty(MapFile);
        if (canSave) d.AddButton("Save, then open", true, "save");
        AddChild(d);
        d.Confirmed += () => { d.QueueFree(); UpStartDownload(r, true); };
        d.CustomAction += a =>
        {
            if (a != "save") return;
            d.Hide(); d.QueueFree();
            _ = UpSaveThenOpen(r);
        };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }

    async System.Threading.Tasks.Task UpSaveThenOpen(UpRec r)
    {
        bool ok = false;
        string target = EditedMapPath();   // the same file File ▸ Save Map writes
        await BusyRunSync("Saving map", () => ok = SaveTo(target), System.IO.Path.GetFileName(MapFile));
        if (!ok) { UpSetStatus("The map could not be saved, so the downloaded map was not opened."); return; }
        UpStartDownload(r, true);
    }
}
