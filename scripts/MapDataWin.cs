using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Map Data window (Tools ▸ Map ▸ Map Data…): the blob list on the left (grouped: Rust map / other map editors' data / Rust Build
// data / unknown, with sizes), the selected blob's rows on the right (MapDataView.cs) with filter, Copy as Text, Export…,
// image preview + Save Image… for sign images, and Remove for the editor's own sign images / skins (undoable, confirmed for
// all). Big data: at most 2000 top rows / 30000 tree items are shown (the filter and Copy / Export still cover everything),
// thumbnails decode a few per tick, the GIF preview decodes one frame at a time.
public partial class Main
{
    PanelContainer _mdWin;
    Tree _mdList, _mdTree;
    Label _mdTitle, _mdDesc, _mdStatusLbl, _mdSrcLbl, _mdPrevInfo;
    LineEdit _mdFilter;
    Button _mdExport, _mdRemoveOne, _mdRemoveAll, _mdSaveImg;
    Control _mdPrevBox; TextureRect _mdPrev; ImageTexture _mdPrevTex;
    FileDialog _mdDlg; ConfirmationDialog _mdConfirm;
    List<MdBlob> _mdBlobs = new();
    MdBlob _mdCur; MdView _mdView;
    readonly List<MdRow> _mdShown = new();
    readonly Queue<(TreeItem it, MdRow row)> _mdThumbQ = new();
    MdRow _mdPrevRow; int _mdPrevFrame; double _mdPrevT;
    object _mdSrcRef, _mdMapsRef; int _mdMapsCount, _mdTicks, _mdUndoSeen;
    string _mdDlgMode;
    const int MdMaxTop = 2000, MdMaxItems = 30000, MdMaxKids = 1000;

    void OpenMapDataWindow()
    {
        if (_mdWin == null) BuildMapDataWindow();
        _mdWin.Visible = true; _mdWin.MoveToFront();
        MdRefresh(true);
    }

    void BuildMapDataWindow()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        float w = MaxWinW(), h = Mathf.Min(760, MaxWinH() - 20);   // tool windows are capped at 45 % of the screen (WindowCaps.cs)
        _mdWin = new PanelContainer { Name = "MapDataWindow", Position = new Vector2(Mathf.Max(20, (vs.X - w) * 0.5f), 90), Visible = false, Size = new Vector2(w, h) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        _mdWin.AddChild(vb);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 8);
        _mdSrcLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        _mdSrcLbl.AddThemeColorOverride("font_color", new Color(0.7f, 0.76f, 0.85f));
        top.AddChild(_mdSrcLbl);
        var refresh = new Button { Text = "Refresh", TooltipText = "Read the map data again (after a save)" };
        refresh.Pressed += () => MdRefresh(true);
        top.AddChild(refresh);
        var import = new Button { Text = "Import…", TooltipText = "Add your own data to the map: give the field name and a file or pasted text; it is stored as that data field (base64 in the map's JSON), under Other map editors' data" };
        import.Pressed += MdImportOpen;   // MapDataImport.cs
        top.AddChild(import);
        vb.AddChild(top);

        var split = new HSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(split);
        _mdList = new Tree { HideRoot = true, Columns = 2, CustomMinimumSize = new Vector2(270, 200), SizeFlagsVertical = Control.SizeFlags.ExpandFill, SelectMode = Tree.SelectModeEnum.Row };
        _mdList.SetColumnExpand(1, false); _mdList.SetColumnCustomMinimumWidth(1, 72);
        _mdList.ItemSelected += () => { if (_mdList.GetSelected()?.GetMetadata(0).AsString() is string k && k.Length > 0) MdShowBlob(_mdBlobs.Concat(_mdBlobs.SelectMany(b => b.Subs)).FirstOrDefault(b => b.Key == k)); };
        split.AddChild(_mdList);

        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(380, 0) };
        right.AddThemeConstantOverride("separation", 5);
        split.AddChild(right);
        _mdTitle = new Label(); _mdTitle.AddThemeFontSizeOverride("font_size", 15);
        right.AddChild(_mdTitle);
        _mdDesc = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        _mdDesc.AddThemeColorOverride("font_color", new Color(0.78f, 0.82f, 0.9f));
        right.AddChild(_mdDesc);
        var bar = new HBoxContainer(); bar.AddThemeConstantOverride("separation", 6);
        _mdFilter = new LineEdit { PlaceholderText = "Filter…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClearButtonEnabled = true, TooltipText = "Show only rows containing this text (names, items, skin IDs, positions…)" };
        _mdFilter.TextChanged += _ => MdFillTree();
        bar.AddChild(_mdFilter);
        var copy = new Button { Text = "Copy as Text", TooltipText = "Copy every row that matches the filter to the clipboard" };
        copy.Pressed += () => { string t = MdViewText(); DisplayServer.ClipboardSet(t); MdStatus($"Copied {t.Split('\n').Length:N0} lines."); };
        bar.AddChild(copy);
        _mdExport = new Button { Text = "Export…", TooltipText = "Save this data to a file" };
        _mdExport.Pressed += MdExportPick;
        bar.AddChild(_mdExport);
        right.AddChild(bar);

        var vsplit = new VSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        right.AddChild(vsplit);
        _mdTree = new Tree { HideRoot = true, ColumnTitlesVisible = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(360, 160), SelectMode = Tree.SelectModeEnum.Row };
        _mdTree.ItemSelected += MdRowSelected;
        vsplit.AddChild(_mdTree);
        var pv = new VBoxContainer { Visible = false, CustomMinimumSize = new Vector2(0, 170) }; pv.AddThemeConstantOverride("separation", 4);
        _mdPrevBox = pv;
        var frame = new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        frame.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.07f, 0.08f, 0.1f), BorderColor = new Color(0.3f, 0.35f, 0.45f), BorderWidthBottom = 1, BorderWidthTop = 1, BorderWidthLeft = 1, BorderWidthRight = 1 });
        _mdPrev = new TextureRect { ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, CustomMinimumSize = new Vector2(200, 120), TextureFilter = CanvasItem.TextureFilterEnum.Linear };
        frame.AddChild(_mdPrev);
        pv.AddChild(frame);
        var ph = new HBoxContainer(); ph.AddThemeConstantOverride("separation", 6);
        _mdPrevInfo = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Text = "Click an image to preview it.", ClipText = true };
        ph.AddChild(_mdPrevInfo);
        _mdSaveImg = new Button { Text = "Save Image…", Disabled = true, TooltipText = "Save the picture as PNG (an animation is saved as numbered PNG frames)" };
        _mdSaveImg.Pressed += () => MdDialog("image", "Save image", new[] { "*.png ; PNG image" }, (_mdPrevRow?.ImgName ?? "image") + ".png");
        ph.AddChild(_mdSaveImg);
        pv.AddChild(ph);
        vsplit.AddChild(pv);

        var foot = new HBoxContainer(); foot.AddThemeConstantOverride("separation", 6);
        _mdStatusLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        _mdStatusLbl.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        foot.AddChild(_mdStatusLbl);
        _mdRemoveOne = new Button { Text = "Remove Selected", Visible = false, Disabled = true };
        _mdRemoveOne.Pressed += () => MdRemoveSelected();
        foot.AddChild(_mdRemoveOne);
        _mdRemoveAll = new Button { Text = "Remove All…", Visible = false };
        _mdRemoveAll.Pressed += MdRemoveAllAsk;
        foot.AddChild(_mdRemoveAll);
        right.AddChild(foot);

        var timer = new Godot.Timer { WaitTime = 0.05, Autostart = true };
        timer.Timeout += MdTick;
        _mdWin.AddChild(timer);
        MakeFloating(_mdWin, "Map Data", (int)w, (int)h);
        _mdWin.Size = new Vector2(w, h);
    }

    void MdStatus(string s) { if (_mdStatusLbl != null) _mdStatusLbl.Text = s ?? ""; if (!string.IsNullOrEmpty(s)) GD.Print("[mapdata] " + s); }

    // ---------------------------------------------------------------- list
    void MdRefresh(bool keep)
    {
        if (_mdWin == null) return;
        string prev = keep ? _mdCur?.Key : null;
        var src = MdSource;
        _mdSrcRef = _world; _mdMapsRef = _world?.maps; _mdMapsCount = _world?.maps?.Count ?? 0;
        MdGridReset();
        _mdBlobs = MdScan(src, ReferenceEquals(src, _mdSaved) ? src.prefabs.Count : _loadedPrefabCount);
        if (src != null) _mdBlobs.Insert(0, new MdBlob { Key = "#overview", Title = "Overview", Group = "", Kind = "overview", SizeText = MdSize(_mdBlobs.Sum(b => b.Size)), Desc = "Every data blob stored in this map. Click one to look inside." });
        string file = ReferenceEquals(src, _mdSaved) ? $"saved to {System.IO.Path.GetFileName(_mdSavedPath)} at {_mdSavedAt:HH:mm}" : string.IsNullOrEmpty(MapFile) ? "new map (not saved yet)" : $"as opened from {System.IO.Path.GetFileName(MapFile)}";
        _mdSrcLbl.Text = src == null ? "No map open." : $"Map data {file}. Edits since then show after the next save.";
        _mdList.Clear();
        var root = _mdList.CreateItem();
        TreeItem grp = null; string gname = null;
        foreach (var b in _mdBlobs)
        {
            TreeItem parent = root;
            if (!string.IsNullOrEmpty(b.Group))
            {
                if (b.Group != gname)
                {
                    gname = b.Group; grp = _mdList.CreateItem(root);
                    grp.SetText(0, b.Group); grp.SetSelectable(0, false); grp.SetSelectable(1, false);
                    grp.SetCustomColor(0, new Color(1f, 0.85f, 0.45f));
                }
                parent = grp;
            }
            var it = MdListItem(parent, b);
            foreach (var s in b.Subs) MdListItem(it, s);
        }
        MdSelectBlob(prev != null && _mdBlobs.Concat(_mdBlobs.SelectMany(b => b.Subs)).Any(b => b.Key == prev) ? prev : "#overview");
        if (src == null) { _mdTitle.Text = "Map Data"; _mdDesc.Text = "Open a map to see its data."; _mdTree.Clear(); _mdView = null; _mdCur = null; }
    }
    TreeItem MdListItem(TreeItem parent, MdBlob b)
    {
        var it = _mdList.CreateItem(parent);
        it.SetText(0, b.Title); it.SetText(1, b.SizeText ?? ""); it.SetTextAlignment(1, HorizontalAlignment.Right);
        it.SetMetadata(0, b.Key); it.SetTooltipText(0, b.Desc ?? ""); it.SetTooltipText(1, b.Size > 0 ? $"{b.Size:N0} bytes" : "");
        return it;
    }
    void MdSelectBlob(string key)
    {
        TreeItem Find(TreeItem t) { for (var c = t?.GetFirstChild(); c != null; c = c.GetNext()) { if (c.GetMetadata(0).AsString() == key) return c; var r = Find(c); if (r != null) return r; } return null; }
        var it = Find(_mdList.GetRoot());
        if (it == null) return;
        for (var p = it.GetParent(); p != null; p = p.GetParent()) p.Collapsed = false;
        it.Select(0);
        _mdList.ScrollToItem(it);
    }

    // ---------------------------------------------------------------- view
    void MdShowBlob(MdBlob b)
    {
        if (b == null) return;
        _mdCur = b;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _mdView = b.Kind == "overview" ? MdOverviewView() : MdBuildView(b, MdSource);
        _mdTitle.Text = b.Parent != null ? $"{b.Parent.Title} ▸ {b.Title}" : b.Title;
        string sz = b.Map != null && b.Parent == null ? $"Stored as \"{MdShortName(b.Map.name)}\", {MdSize(b.Size)}. " : "";
        _mdDesc.Text = (b.Desc ?? "") + "\n" + sz + (_mdView.Summary ?? "");
        _mdExport.Disabled = false;
        _mdExport.TooltipText = b.Map != null && b.Parent == null ? "Save this data blob to a file" : "Save these rows as a text file";
        _mdRemoveOne.Visible = _mdView.RemoveKinds != 0 && b.Kind != "rustbuilddata";
        _mdRemoveAll.Visible = _mdView.RemoveKinds != 0 && _mdView.Rows.Count > 0;
        _mdRemoveAll.Text = _mdView.RemoveKinds == 1 ? "Remove All Images…" : _mdView.RemoveKinds == 2 ? "Remove All Skins…" : "Remove Images and Skins…";
        _mdRemoveOne.Disabled = true;
        _mdPrevBox.Visible = _mdView.Images;
        MdPreview(null);
        MdStatus("");
        MdFillTree();
        if (sw.ElapsedMilliseconds > 300) GD.Print($"[mapdata] {b.Title}: {_mdView.Rows.Count} rows in {sw.ElapsedMilliseconds} ms");
    }
    static string MdShortName(string n) => n == null ? "" : n.Length > 28 ? n.Substring(0, 25) + "…" : n;

    MdView MdOverviewView()
    {
        var src = MdSource;
        var v = new MdView { Cols = new[] { "Data", "Group", "Size" } };
        foreach (var b in _mdBlobs.Where(x => x.Kind != "overview"))
        {
            var key = b.Key;
            v.Rows.Add(new MdRow { Cells = new[] { b.Title, b.Group, b.SizeText }, Tip = b.Desc, Go = () => MdSelectBlob(key) });
        }
        long total = _mdBlobs.Where(x => x.Map != null).Sum(x => x.Size);
        int extra = _mdBlobs.Count(x => x.Group == MdGrpOther || x.Group == MdGrpOwn || x.Group == MdGrpUnknown);
        v.Summary = $"Map size {src?.size ?? 0} m, {src?.prefabs?.Count ?? 0:N0} prefabs, {src?.paths?.Count ?? 0:N0} paths, {_mdBlobs.Count(x => x.Map != null && x.Parent == null)} data blobs ({MdSize(total)})" + (extra == 0 ? ". No data from map editors: only the game's own map data." : $", {extra} from map editors.");
        return v;
    }

    void MdFillTree()
    {
        _mdTree.Clear(); _mdShown.Clear(); _mdThumbQ.Clear();
        var v = _mdView;
        if (v == null) return;
        _mdTree.Columns = System.Math.Max(1, v.Cols.Length);
        for (int c = 0; c < v.Cols.Length; c++)
        {
            _mdTree.SetColumnTitle(c, v.Cols[c]);
            _mdTree.SetColumnTitleAlignment(c, HorizontalAlignment.Left);
            _mdTree.SetColumnExpand(c, true);
            _mdTree.SetColumnExpandRatio(c, c == 0 ? 3 : 2);
            _mdTree.SetColumnClipContent(c, true);
        }
        var root = _mdTree.CreateItem();
        string f = (_mdFilter.Text ?? "").Trim().ToLowerInvariant();
        int top = 0, match = 0, items = 0;
        foreach (var row in v.Rows)
        {
            bool self = f.Length == 0 || row.Lower.Contains(f);
            var kids = row.Kids == null ? null : self ? row.Kids : row.Kids.Where(k => k.Lower.Contains(f)).ToList();
            if (!self && (kids == null || kids.Count == 0)) continue;
            match++;
            if (top >= MdMaxTop || items >= MdMaxItems) continue;
            var it = MdTreeItem(root, row); top++; items++;
            if (kids != null && kids.Count > 0)
            {
                foreach (var k in kids.Take(MdMaxKids)) { MdTreeItem(it, k); items++; }
                if (kids.Count > MdMaxKids) { var more = _mdTree.CreateItem(it); more.SetText(0, $"… {kids.Count - MdMaxKids:N0} more (use the filter)"); more.SetSelectable(0, false); }
                it.Collapsed = f.Length == 0;
            }
        }
        if (v.Rows.Count == 0) { var e = _mdTree.CreateItem(root); e.SetText(0, "(nothing here)"); e.SetSelectable(0, false); }
        if (top < match) MdStatus($"Showing {top:N0} of {match:N0} rows: use the filter to narrow it down (Copy as Text and Export include all of them).");
        else if (f.Length > 0) MdStatus($"{match:N0} of {v.Rows.Count:N0} rows match.");
    }
    TreeItem MdTreeItem(TreeItem parent, MdRow row)
    {
        var it = _mdTree.CreateItem(parent);
        int n = System.Math.Min(row.Cells.Length, _mdTree.Columns);
        for (int c = 0; c < n; c++) { it.SetText(c, row.Cells[c] ?? ""); it.SetTooltipText(c, row.Tip ?? row.Cells[c] ?? ""); }
        it.SetMetadata(0, _mdShown.Count);
        _mdShown.Add(row);
        if (row.ImgB64 != null && row.ImgB64.Count > 0)
        {
            it.SetIconMaxWidth(0, 32);
            if (row.Thumb != null) it.SetIcon(0, row.Thumb); else _mdThumbQ.Enqueue((it, row));
        }
        if (row.Go == null && row.Kids == null && row.ImgB64 == null) it.SetCustomColor(0, new Color(0.75f, 0.78f, 0.84f));
        return it;
    }
    MdRow MdSelRow() { var it = _mdTree.GetSelected(); if (it == null) return null; int i = it.GetMetadata(0).AsInt32(); return i >= 0 && i < _mdShown.Count ? _mdShown[i] : null; }

    void MdRowSelected()
    {
        var row = MdSelRow();
        if (row == null) return;
        _mdRemoveOne.Disabled = row.Remove == 0;
        _mdRemoveOne.Text = row.Remove == 1 ? "Remove Image" : row.Remove == 2 ? "Remove Skin" : "Remove Selected";
        if (row.ImgB64 != null) MdPreview(row);
        if (row.Go != null) Callable.From(row.Go).CallDeferred();   // may rebuild this tree: not inside its own signal
    }

    static Image MdDecodePng(string b64)
    {
        try { var img = new Image(); return img.LoadPngFromBuffer(System.Convert.FromBase64String(b64)) == Error.Ok ? img : null; } catch { return null; }
    }
    void MdPreview(MdRow row)
    {
        _mdPrevRow = row; _mdPrevFrame = 0; _mdPrevT = 0;
        _mdSaveImg.Disabled = row == null;
        if (row == null) { _mdPrev.Texture = null; _mdPrevInfo.Text = "Click an image to preview it."; return; }
        MdShowFrame();
        _mdPrevInfo.Text = $"{row.Cells[0]}: {row.Cells[1]}, {row.Cells[2]}";
    }
    void MdShowFrame()
    {
        var img = MdDecodePng(_mdPrevRow.ImgB64[_mdPrevFrame]);
        if (img == null) { _mdPrev.Texture = null; return; }
        if (_mdPrevTex == null || _mdPrevTex.GetSize() != new Vector2(img.GetWidth(), img.GetHeight())) _mdPrevTex = ImageTexture.CreateFromImage(img);
        else _mdPrevTex.Update(img);
        _mdPrev.Texture = _mdPrevTex;
    }

    void MdTick()
    {
        if (_mdWin == null || !_mdWin.Visible) return;
        for (int k = 0; k < 3 && _mdThumbQ.Count > 0; k++)
        {
            var (it, row) = _mdThumbQ.Dequeue();
            if (row.Thumb == null)
            {
                var img = MdDecodePng(row.ImgB64[0]);
                if (img != null)
                {
                    float s = 40f / Mathf.Max(img.GetWidth(), img.GetHeight());
                    if (s < 1f) img.Resize(Mathf.Max(1, (int)(img.GetWidth() * s)), Mathf.Max(1, (int)(img.GetHeight() * s)), Image.Interpolation.Bilinear);
                    row.Thumb = ImageTexture.CreateFromImage(img);
                }
            }
            if (row.Thumb != null && GodotObject.IsInstanceValid(it)) it.SetIcon(0, row.Thumb);
        }
        if (_mdPrevRow != null && _mdPrevRow.ImgB64.Count > 1)
        {
            _mdPrevT += 0.05;
            double d = Mathf.Max(2, _mdPrevRow.Delays[_mdPrevFrame]) / 100.0;
            if (_mdPrevT >= d) { _mdPrevT -= d; _mdPrevFrame = (_mdPrevFrame + 1) % _mdPrevRow.ImgB64.Count; MdShowFrame(); }
        }
        if (_mdUndoSeen != _undoTop) { _mdUndoSeen = _undoTop; if (_mdCur?.Kind is "own_images" or "own_skins" or "own_scale") { var st = _mdStatusLbl.Text; MdShowBlob(_mdCur); _mdStatusLbl.Text = st; } }   // undo / redo: the Editor column follows
        if (++_mdTicks % 20 == 0 && (!ReferenceEquals(_mdSrcRef, _world) || !ReferenceEquals(_mdMapsRef, _world?.maps) || _mdMapsCount != (_world?.maps?.Count ?? 0)))
            MdRefresh(ReferenceEquals(_mdSrcRef, _world));
    }

    // ---------------------------------------------------------------- copy / export
    string MdViewText()
    {
        var v = _mdView; if (v == null) return "";
        var sb = new System.Text.StringBuilder();
        sb.Append(_mdTitle.Text).Append('\n');
        if (!string.IsNullOrEmpty(v.Summary)) sb.Append(v.Summary).Append('\n');
        sb.Append(string.Join("\t", v.Cols)).Append('\n');
        string f = (_mdFilter.Text ?? "").Trim().ToLowerInvariant();
        foreach (var row in v.Rows)
        {
            bool self = f.Length == 0 || row.Lower.Contains(f);
            var kids = row.Kids == null ? null : self ? row.Kids : row.Kids.Where(k => k.Lower.Contains(f)).ToList();
            if (!self && (kids == null || kids.Count == 0)) continue;
            sb.Append(string.Join("\t", row.Cells)).Append('\n');
            if (kids != null) foreach (var k in kids) sb.Append("    ").Append(string.Join("\t", k.Cells)).Append('\n');
        }
        return sb.ToString();
    }
    void MdExportPick()
    {
        var b = _mdCur; if (b == null) return;
        string baseName = (b.Key ?? "data").TrimStart('#', '?').Replace('/', '_');
        foreach (char c in System.IO.Path.GetInvalidFileNameChars()) baseName = baseName.Replace(c, '_');
        if (baseName.Length > 40) baseName = baseName.Substring(0, 40);
        if (b.Map == null || b.Parent != null || b.Kind == "overview") { MdDialog("text", "Export as text", new[] { "*.txt ; Text" }, baseName + ".txt"); return; }
        var d = b.Data;
        if (MdGzip(d)) MdDialog("blob", "Export data", new[] { "*.xml ; Unpacked XML", "*.gz ; Data as stored (gzip)" }, baseName + ".xml");
        else MdDialog("blob", "Export data", new[] { "*.xml, *.txt, *.bin ; Data as stored" }, baseName + (MdText(d) != null ? (MdXml(d) != null ? ".xml" : ".txt") : ".bin"));
    }
    void MdDialog(string mode, string title, string[] filters, string file)
    {
        if (_mdDlg == null)
        {
            _mdDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile };
            _mdDlg.FileSelected += f => { _mdDlg.Hide(); MdStatus(MdSaveTo(_mdDlgMode, f)); };
            AddChild(_mdDlg);
        }
        _mdDlgMode = mode; _mdDlg.Title = title; _mdDlg.Filters = filters; _mdDlg.CurrentFile = file;
        _mdDlg.PopupCenteredRatio(0.7f);
    }
    // the file write behind Export / Save Image (also the verifier's)
    string MdSaveTo(string mode, string path)
    {
        try
        {
            if (mode == "text") { System.IO.File.WriteAllText(path, MdViewText()); return $"Saved {System.IO.Path.GetFileName(path)}."; }
            if (mode == "blob")
            {
                var d = _mdCur?.Data ?? new byte[0];
                if (MdGzip(d) && !path.EndsWith(".gz", System.StringComparison.OrdinalIgnoreCase))
                {
                    using var gz = new System.IO.Compression.GZipStream(new System.IO.MemoryStream(d), System.IO.Compression.CompressionMode.Decompress);
                    using var o = System.IO.File.Create(path); gz.CopyTo(o);
                }
                else System.IO.File.WriteAllBytes(path, d);
                return $"Saved {System.IO.Path.GetFileName(path)} ({MdSize(new System.IO.FileInfo(path).Length)}).";
            }
            if (mode == "image" && _mdPrevRow != null)
            {
                var fr = _mdPrevRow.ImgB64;
                if (fr.Count == 1) { System.IO.File.WriteAllBytes(path, System.Convert.FromBase64String(fr[0])); return $"Saved {System.IO.Path.GetFileName(path)}."; }
                string dir = System.IO.Path.GetDirectoryName(path), stem = System.IO.Path.GetFileNameWithoutExtension(path);
                for (int i = 0; i < fr.Count; i++) System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, $"{stem}_{i:000}.png"), System.Convert.FromBase64String(fr[i]));
                return $"Saved {fr.Count} frames as {stem}_000.png … {stem}_{fr.Count - 1:000}.png.";
            }
            return "Nothing to save.";
        }
        catch (System.Exception ex) { return "Could not save: " + ex.Message; }
    }

    // ---------------------------------------------------------------- remove (the editor's own sign images / skins; undoable)
    sealed class MdExtBulkOp : IUndoable
    {
        readonly Main m; readonly List<(Inst ins, ExtRec before, ExtRec after)> ops; readonly string label;
        public string Label => label;
        public MdExtBulkOp(Main m, List<(Inst, ExtRec, ExtRec)> ops, string label) { this.m = m; this.ops = ops; this.label = label; }
        public void DoUndo() { foreach (var o in ops) m.ExtSet(o.ins, o.before?.Clone()); m.MdAfterEdit(); }
        public void DoRedo() { foreach (var o in ops) m.ExtSet(o.ins, o.after?.Clone()); m.MdAfterEdit(); }
    }
    void MdAfterEdit()
    {
        if (_mdWin == null || !_mdWin.Visible || _mdCur == null || _mdView?.RemoveKinds == 0) return;
        MdShowBlob(_mdCur);
        _mdUndoSeen = _undoTop;
    }
    string MdRemoveSelected()
    {
        var row = MdSelRow();
        if (row == null || row.Remove == 0) return "nothing selected";
        var ins = MdFindInst(row.Id, row.UPos);
        if (ins == null || !IsExtInst(ins)) { MdStatus("This entity is not placed in the editor, so its data cannot be removed here."); return "not placed"; }
        int slot = row.Slot;
        if (row.Remove == 1) ExtEdit(ins, "remove sign image", r => r.Textures.RemoveAll(t => t.Slot == slot));
        else ExtEdit(ins, "remove skin", r => r.Skin = 0);
        MdAfterEdit();
        string s = (row.Remove == 1 ? "Image" : "Skin") + " removed in the editor. Save the map to remove it from the file (Ctrl+Z undoes).";
        MdStatus(s);
        return "ok";
    }
    void MdRemoveAllAsk()
    {
        int kinds = _mdView?.RemoveKinds ?? 0;
        var hit = MdRemoveTargets(kinds);
        if (hit.Count == 0) { MdStatus("Nothing to remove in the editor (already removed, or the entities are not placed)."); return; }
        string what = kinds == 1 ? "sign images" : kinds == 2 ? "skins" : "sign images and skins";
        if (_mdConfirm == null)
        {
            _mdConfirm = new ConfirmationDialog { Title = "Remove map data", OkButtonText = "Remove" };
            _mdConfirm.Confirmed += () => MdRemoveAll(_mdConfirmKinds);
            AddChild(_mdConfirm);
        }
        _mdConfirmKinds = kinds;
        _mdConfirm.DialogText = $"Remove the {what} of {hit.Count:N0} entit{(hit.Count == 1 ? "y" : "ies")}?\nThey leave the map file when you save. Edit ▸ Undo brings them back.";
        _mdConfirm.PopupCentered();
    }
    int _mdConfirmKinds;
    List<Inst> MdRemoveTargets(int kinds) => _ext.Where(kv => InstAlive(kv.Key) && (((kinds & 1) != 0 && kv.Value.Textures.Count > 0) || ((kinds & 2) != 0 && kv.Value.Skin != 0))).Select(kv => kv.Key).ToList();
    int MdRemoveAll(int kinds)
    {
        var ops = new List<(Inst, ExtRec, ExtRec)>();
        foreach (var ins in MdRemoveTargets(kinds))
        {
            var before = _ext[ins].Clone(); var after = before.Clone();
            if ((kinds & 1) != 0) after.Textures.Clear();
            if ((kinds & 2) != 0) after.Skin = 0;
            ops.Add((ins, before, after));
        }
        if (ops.Count == 0) return 0;
        foreach (var (ins, _, a) in ops) ExtSet(ins, a.Clone());
        Push(new MdExtBulkOp(this, ops, kinds == 1 ? "remove all sign images" : kinds == 2 ? "remove all skins" : "remove sign images and skins"));
        MdAfterEdit();
        MdStatus($"Removed from {ops.Count:N0} entit{(ops.Count == 1 ? "y" : "ies")} in the editor. Save the map to remove it from the file (Ctrl+Z undoes).");
        return ops.Count;
    }
}
