using Godot;
using AssetStudio;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RustBuild.Core;
using Ferrite.Content.Format;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using ASMTEX = AssetStudio.Texture;

namespace RustBuild;

// Bundle Explorer (start page tile, Tools ▸ Utilities): every file inside the Rust client's bundles in a tree view.
//   bundle (shared/content.bundle, 4.2 GB) ▸ its files (CAB-… asset files, .resS streamed data)
//     ▸ Assets: the bundle's asset paths as folders (assets/prefabs/…/x.prefab, textures, sounds…)
//     ▸ Objects by type: Texture2D (12,345) ▸ every texture by name … (all object types)
// Search finds asset paths in every bundle. The selected item shows its type, size and a preview (pictures, sounds play,
// mesh sizes, text and the object's fields). Extract… writes the selection (an object, a folder, a type list, a whole
// file or bundle) to a folder: pictures as PNG, sounds as OGG / WAV, meshes as OBJ, text assets as they are, everything
// else as JSON of its fields; prefabs as a JSON tree of their objects and components. Extract Raw… writes the bytes as
// stored (a CAB / .resS file from a bundle, or one object's serialized data). Long extractions run a little each frame
// with progress and Cancel; raw file copies run in the background.
public partial class Main
{
    PanelContainer _bxWin; Tree _bxTree; LineEdit _bxSearch; Label _bxInfo, _bxProg, _bxPath; HBoxContainer _bxPathRow;
    TextureRect _bxPrev; TextEdit _bxText; Button _bxExtract, _bxExtractSel, _bxRaw, _bxPlay, _bxCancel, _bxCopyPath; ProgressBar _bxBar;
    FileDialog _bxDir; AudioStreamPlayer _bxAudio; CheckBox _bxAllTypes, _bxCui; OptionButton _bxType;
    sealed class BxBundle { public string Path, Rel; public long Size; public List<(string name, long size, BundleFile.Node node)> Nodes = new(); public string Error; }
    List<BxBundle> _bxBundles; Task<List<BxBundle>> _bxScan; Task<List<BxFPack>> _bxScanF;
    // Kind: 0 bundle, 1 asset file (CAB), 2 data file (.resS), 3 asset folder, 4 type list, 5 object, 6 "more", 7 search hit, 8 placeholder,
    // 9 asset path list, 10 "more" asset paths. Ferrite packs (BundleExplorer.Ferrite.cs): 20 pack, 21 folder, 22 kind list,
    // 23 entry, 24 a path holding several entries, 25 "more" of a kind list
    sealed class BxItem { public int Kind; public BxBundle B; public string Node; public long Size; public SerializedFile Sf; public string Folder = ""; public int ClassId; public long PathId; public int Offset; public bool Filled; public string Path; public BxFPack F; public int Entry = -1; public CookedKind FKind; }
    sealed class BxAsset { public string Path; public SerializedFile Sf; public long PathId; public int ClassId; public long Size; public BxFPack F; public int Entry = -1; }
    readonly Dictionary<ulong, BxItem> _bxMeta = new();
    readonly Dictionary<SerializedFile, List<(string path, long pid)>> _bxContainer = new();
    readonly Dictionary<int, List<BxAsset>> _bxByType = new();
    List<BxAsset> _bxCuiImages, _bxListHits;
    bool _bxAssetsBuilt, _bxSyncQueued;
    readonly List<BxItem> _bxSelection = new();
    BxItem _bxSel; string _bxDirMode;
    readonly List<BxItem> _bxDirItems = new();

    public void ToggleBundleExplorer()
    {
        if (_bxWin == null) BxBuild();
        _bxWin.Visible = !_bxWin.Visible;
        if (_bxWin.Visible) { _bxWin.MoveToFront(); BxStartScan(); }
    }
    // From the start page: no map needed, the window opens over the start page (StartScreen.cs flows layer)
    void BundleExplorerStart() { if (_bxWin == null) BxBuild(); _bxWin.Visible = true; _bxWin.MoveToFront(); BxStartScan(); }

    void BxBuild()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        float wideMax = Mathf.Min(vs.X - 40f, Mathf.Max(vs.X * 0.90f, 1000f));
        float w = Mathf.Min(1500f, wideMax), h = Mathf.Min(800f, Mathf.Max(240f, vs.Y - 80f));
        _bxWin = new PanelContainer { Name = "BundleExplorer", Position = new Vector2(Mathf.Max(20, (vs.X - w) * 0.5f), 50), Visible = false, Size = new Vector2(w, h) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        _bxWin.AddChild(vb);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 6);
        _bxSearch = new LineEdit { PlaceholderText = "Search asset paths in every bundle (e.g. sedan, c4, rock_formation)…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClearButtonEnabled = true };
        _bxSearch.TextSubmitted += _ => BxFill();
        _bxSearch.TextChanged += t => { if (t.Length == 0) BxFill(); };
        top.AddChild(_bxSearch);
        var go = new Button { Text = "Search" }; go.Pressed += BxFill; top.AddChild(go);
        _bxType = new OptionButton { TooltipText = "Show every asset path of one type (Sprite, Texture2D, Material, Mesh…). All asset types: browse the bundles normally", FitToLongestItem = false, ClipText = true, CustomMinimumSize = new Vector2(190, 0) };
        _bxType.AddItem("All asset types", int.MaxValue);
        _bxType.ItemSelected += _ => { if (_bxType.Selected > 0 && _bxCui.ButtonPressed) _bxCui.SetPressedNoSignal(false); BxFill(); };
        top.AddChild(_bxType);
        _bxCui = new CheckBox { Text = "CUI images", TooltipText = "Show every Sprite and image texture (PNG, TGA, JPG, PSD, BMP, TIF, EXR, GIF, DDS, WebP) path in the bundles that CUI can load" };
        _bxCui.Toggled += on => { if (on && _bxType.Selected > 0) _bxType.Selected = 0; _bxSearch.PlaceholderText = on ? "Filter CUI image paths…" : "Search asset paths in every bundle (e.g. sedan, c4, rock_formation)…"; BxFill(); };
        top.AddChild(_bxCui);
        vb.AddChild(top);
        var split = new HSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, DraggerVisibility = SplitContainer.DraggerVisibilityEnum.Visible, DraggingEnabled = true };
        vb.AddChild(split);
        _bxTree = new Tree { HideRoot = true, Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1.35f, CustomMinimumSize = new Vector2(420, 200), SelectMode = Tree.SelectModeEnum.Multi, FocusMode = Control.FocusModeEnum.Click, TooltipText = "Click selects an asset. Ctrl-click adds one. Shift-click selects a range. Copy copies every selected path." };
        _bxTree.SetColumnExpand(1, false); _bxTree.SetColumnCustomMinimumWidth(1, 96);
        _bxTree.ItemCollapsed += it => { if (!it.Collapsed) Callable.From(() => { if (GodotObject.IsInstanceValid(it) && !it.Collapsed) BxExpand(it); }).CallDeferred(); };
        _bxTree.MultiSelected += (_, _, _) => BxQueueSync();
        _bxTree.ItemSelected += BxQueueSync;
        _bxTree.NothingSelected += BxQueueSync;
        split.AddChild(_bxTree);
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1f, CustomMinimumSize = new Vector2(420, 0) };
        right.AddThemeConstantOverride("separation", 5);
        split.AddChild(right);
        _bxPathRow = new HBoxContainer { Visible = false };
        _bxPathRow.AddThemeConstantOverride("separation", 5);
        _bxPath = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.Arbitrary };
        _bxPath.AddThemeColorOverride("font_color", new Color(0.72f, 0.82f, 0.95f));
        _bxPathRow.AddChild(_bxPath);
        _bxCopyPath = new Button { Text = "Copy", Disabled = true, TooltipText = "Copy the selected asset path" };
        _bxCopyPath.Pressed += BxCopyPaths;
        _bxPathRow.AddChild(_bxCopyPath);
        right.AddChild(_bxPathRow);
        _bxInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0), Text = "Reading the bundles…" };
        _bxInfo.AddThemeColorOverride("font_color", new Color(0.82f, 0.86f, 0.93f));
        right.AddChild(_bxInfo);
        var frame = new PanelContainer { CustomMinimumSize = new Vector2(0, 220) };
        frame.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.07f, 0.08f, 0.1f), BorderColor = new Color(0.3f, 0.35f, 0.45f), BorderWidthBottom = 1, BorderWidthTop = 1, BorderWidthLeft = 1, BorderWidthRight = 1 });
        _bxPrev = new TextureRect { ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, CustomMinimumSize = new Vector2(200, 200) };
        frame.AddChild(_bxPrev);
        BxBuildPreviewExtras(frame);   // BundleExplorer.Preview.cs: 3D model view, video player
        right.AddChild(frame);
        _bxText = new TextEdit { Editable = false, ScrollFitContentHeight = false, ContextMenuEnabled = true, SelectingEnabled = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 120), WrapMode = TextEdit.LineWrappingMode.None };
        right.AddChild(_bxText);
        var bar = new HBoxContainer(); bar.AddThemeConstantOverride("separation", 6);
        _bxPlay = new Button { Text = "Play Sound", Visible = false };
        _bxPlay.Pressed += BxPlaySound;
        bar.AddChild(_bxPlay);
        _bxExtract = new Button { Text = "Extract…", Disabled = true, TooltipText = "Save the selection to a folder: pictures as PNG, sounds as OGG / WAV, meshes as OBJ, text as text, everything else as JSON" };
        _bxExtract.Pressed += () => BxPickDir("assets");
        bar.AddChild(_bxExtract);
        _bxRaw = new Button { Text = "Extract Raw…", Disabled = true, TooltipText = "Save the bytes as they are stored: the files inside a bundle (CAB asset files, .resS data) or an object's serialized data" };
        _bxRaw.Pressed += () => BxPickDir("raw");
        bar.AddChild(_bxRaw);
        _bxExtractSel = new Button { Text = "Extract All Selected…", Visible = false, Disabled = true, TooltipText = "Save every selected asset, folder or object to one folder" };
        _bxExtractSel.Pressed += () => BxPickDir("all");
        bar.AddChild(_bxExtractSel);
        _bxAllTypes = new CheckBox { Text = "All object types", TooltipText = "When extracting a whole bundle or file: also write scene objects (GameObjects, transforms, components) as JSON. Off: only assets (pictures, sounds, meshes, text, materials, data)" };
        bar.AddChild(_bxAllTypes);
        right.AddChild(bar);
        var foot = new HBoxContainer(); foot.AddThemeConstantOverride("separation", 6);
        _bxProg = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        _bxProg.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        foot.AddChild(_bxProg);
        _bxBar = new ProgressBar { Visible = false, ShowPercentage = false, CustomMinimumSize = new Vector2(220, 0) };
        foot.AddChild(_bxBar);
        _bxCancel = new Button { Text = "Cancel", Visible = false };
        _bxCancel.Pressed += () => { _bxJob = null; _bxRawCancel = true; _bxCancel.Visible = false; if (_bxBar != null) _bxBar.Visible = false; BxProgress("Cancelled."); };
        foot.AddChild(_bxCancel);
        right.AddChild(foot);
        _bxAudio = new AudioStreamPlayer { Name = "BundleExplorerAudio" };
        _bxWin.AddChild(_bxAudio);
        var timer = new Godot.Timer { WaitTime = 0.03, Autostart = true };
        timer.Timeout += BxTick;
        _bxWin.AddChild(timer);
        StartScreenTop().AddChild(_bxWin);   // above the start page too (opened from its tile without a map)
        MakeFloating(_bxWin, "Bundle Explorer", (int)Mathf.Max(240f, Mathf.Min(860f, wideMax)), 0);
        _bxWin.Size = new Vector2(w, h);
    }

    void BxProgress(string s) { if (_bxProg != null) _bxProg.Text = s ?? ""; if (!string.IsNullOrEmpty(s)) GD.Print("[bundles] " + s); }
    static string BxSize(long b) => b < 1024 ? $"{b} B" : b < 1 << 20 ? $"{b / 1024.0:0.#} KB" : b < 1L << 30 ? $"{b / 1048576.0:0.#} MB" : $"{b / 1073741824.0:0.##} GB";
    string BxRoot => ClientLayout.ContentDir(ClientRoot) ?? System.IO.Path.Combine(ClientRoot ?? "", "Bundles");   // Bundles\ (Unity) or data\content\ (Ferrite)

    // ------------------------------------------------------------------ bundle headers (worker thread, own readers)
    void BxStartScan()
    {
        if (_bxBundles != null) { if (_bxTree.GetRoot() == null) BxFill(); return; }
        if (_bxScan != null) return;
        string root = BxRoot;
        if (BxFerrite)
        {
            BxProgress("Indexing the content packs…");
            _bxScanF = Task.Run(BxFerriteScan);
            _bxScan = _bxScanF.ContinueWith(_ => new List<BxBundle>());
            return;
        }
        BxProgress("Reading the bundle headers…");
        _bxScan = Task.Run(() =>
        {
            var list = new List<BxBundle>();
            if (!System.IO.Directory.Exists(root)) return list;
            foreach (var f in System.IO.Directory.EnumerateFiles(root, "*.bundle", System.IO.SearchOption.AllDirectories).OrderBy(x => x))
            {
                var b = new BxBundle { Path = f, Rel = System.IO.Path.GetRelativePath(root, f).Replace('\\', '/'), Size = new System.IO.FileInfo(f).Length };
                try
                {
                    var fr = new FileReader(f);
                    try
                    {
                        var bf = new BundleFile(fr);
                        if (bf.Nodes != null) foreach (var n in bf.Nodes) b.Nodes.Add((System.IO.Path.GetFileName(n.path), n.size, n));
                    }
                    finally { fr.Dispose(); }
                }
                catch (System.Exception ex) { b.Error = ex.Message; }
                list.Add(b);
            }
            return list;
        });
    }

    void BxTick()
    {
        if (_bxWin == null || !_bxWin.Visible) return;
        if (_bxScan != null && _bxScan.IsCompleted)
        {
            _bxBundles = _bxScan.IsCompletedSuccessfully ? _bxScan.Result : new();
            _bxScan = null;
            if (_bxScanF != null)
            {
                _bxFPacks = _bxScanF.IsCompletedSuccessfully ? _bxScanF.Result : new();
                if (!_bxScanF.IsCompletedSuccessfully) GD.PrintErr("[bundles] pack index failed: " + _bxScanF.Exception?.InnerException?.Message);
                _bxScanF = null;
                BxFill();
                BxProgress(_bxFPacks.Count == 0 ? $"No readable content packs in {BxRoot}."
                    : $"{_bxFPacks.Count} content packs, {_bxFPacks.Sum(f => f.Order.Length):N0} assets, {BxSize(_bxFPacks.Sum(f => f.Size))} (asset data in data\\content\\store).");
                return;
            }
            BxFill();
            long tot = _bxBundles.Sum(b => b.Size);
            BxProgress(_bxBundles.Count == 0
                ? ClientLayout.IsFerrite(ClientRoot) ? $"No .bundle files in {BxRoot}, and its content packs (*.fpack) could not be opened — see the log."
                  : $"No bundles found in {BxRoot}."
                : $"{_bxBundles.Count} bundles, {_bxBundles.Sum(b => b.Nodes.Count)} files inside, {BxSize(tot)}.");
        }
        BxJobStep();
        if (_bxRawTask != null)
        {
            if (_bxRawTask.IsCompleted) { BxProgress(_bxRawTask.IsCompletedSuccessfully ? _bxRawTask.Result : "Raw extraction failed: " + _bxRawTask.Exception?.InnerException?.Message); _bxRawTask = null; _bxCancel.Visible = false; if (_bxBar != null) _bxBar.Visible = false; }
            else BxProgress($"Copying raw files… {BxSize(System.Threading.Interlocked.Read(ref _bxRawDone))} of {BxSize(_bxRawTotal)}");
            if (_bxBar != null) { _bxBar.Visible = _bxRawTask != null; _bxBar.MaxValue = Math.Max(1, _bxRawTotal); _bxBar.Value = System.Threading.Interlocked.Read(ref _bxRawDone); }
        }
    }

    // ------------------------------------------------------------------ tree
    TreeItem BxAdd(TreeItem parent, BxItem m, string text, string size = "", bool expandable = false)
    {
        var it = _bxTree.CreateItem(parent);
        it.SetText(0, text); it.SetText(1, size); it.SetTextAlignment(1, HorizontalAlignment.Right);
        _bxMeta[it.GetInstanceId()] = m;
        if (expandable) { var ph = _bxTree.CreateItem(it); ph.SetText(0, "…"); _bxMeta[ph.GetInstanceId()] = new BxItem { Kind = 8 }; it.Collapsed = true; }
        return it;
    }
    BxItem BxOf(TreeItem it) => it != null && _bxMeta.TryGetValue(it.GetInstanceId(), out var m) ? m : null;

    void BxFill()
    {
        if (_bxTree == null || _bxBundles == null) return;
        _bxTree.Clear(); _bxMeta.Clear();
        BxClearSelection("Select an item to see its details.");
        var root = _bxTree.CreateItem();
        string q = (_bxSearch.Text ?? "").Trim().ToLowerInvariant();
        if (_bxFPacks != null) { BxFillFerrite(root, q); return; }
        BxBuildAssets();
        if (_bxCui?.ButtonPressed == true) { BxFillCui(root, q); return; }
        int type = BxSelectedType();
        if (type != int.MaxValue) { BxFillType(root, q, type); return; }
        if (q.Length > 0)
        {
            int n = 0;
            var hits = new List<string>();
            foreach (var k in bundles.AllKeys) { if (k.Contains(q)) { hits.Add(k); if (++n >= 3000) break; } }
            hits.Sort(System.StringComparer.Ordinal);
            var hr = BxAdd(root, new BxItem { Kind = 3 }, $"Search results for \"{q}\"", $"{hits.Count}{(n >= 3000 ? "+" : "")}");
            hr.SetSelectable(0, false); hr.SetSelectable(1, false); hr.SetCustomColor(0, new Color(1f, 0.85f, 0.45f));
            foreach (var k in hits)
                if (bundles.TryResolve(k, out var sf, out var pid))
                {
                    var info = sf.m_ObjectsDic != null && sf.m_ObjectsDic.TryGetValue(pid, out var oi) ? oi : null;
                    BxAdd(hr, new BxItem { Kind = 7, Sf = sf, PathId = pid, Path = k, ClassId = info?.classID ?? 0, Size = info?.byteSize ?? 0 }, k, info != null ? ((ClassIDType)info.classID).ToString() : "");
                }
            if (hits.Count == 0) { var e = _bxTree.CreateItem(hr); e.SetText(0, "(nothing found)"); }
            return;
        }
        foreach (var b in _bxBundles)
        {
            var it = BxAdd(root, new BxItem { Kind = 0, B = b, Size = b.Size }, b.Rel + (b.Error != null ? "  (unreadable)" : ""), BxSize(b.Size), b.Nodes.Count > 0);
            if (b.Error != null) it.SetTooltipText(0, b.Error);
        }
    }

    static bool BxCuiImageClass(string path, int classId)
    {
        if (classId == (int)ClassIDType.Sprite) return true;
        if (classId != (int)ClassIDType.Texture2D) return false;
        return System.IO.Path.GetExtension(path) is ".png" or ".tga" or ".jpg" or ".jpeg" or ".psd" or ".bmp" or ".tif" or ".tiff" or ".exr" or ".gif" or ".dds" or ".webp";
    }

    int BxSelectedType() => _bxType == null || _bxType.Selected < 0 ? int.MaxValue : _bxType.GetItemId(_bxType.Selected);

    void BxBuildAssets()
    {
        if (_bxAssetsBuilt || bundles.FileCount == 0) return;
        _bxAssetsBuilt = true;
        var seen = new HashSet<(int cls, string path)>();
        foreach (var sf in bundles.Manager.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var (path, pid) in BxContainer(sf))
            {
                if (!sf.m_ObjectsDic.TryGetValue(pid, out var info)) continue;
                if (!seen.Add((info.classID, path))) continue;
                if (!_bxByType.TryGetValue(info.classID, out var list)) _bxByType[info.classID] = list = new List<BxAsset>();
                list.Add(new BxAsset { Path = path, Sf = sf, PathId = pid, ClassId = info.classID, Size = info.byteSize });
            }
        }
        foreach (var list in _bxByType.Values) list.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        var byPath = new Dictionary<string, BxAsset>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var list in _bxByType.Values)
            foreach (var x in list)
            {
                if (!BxCuiImageClass(x.Path, x.ClassId)) continue;
                if (byPath.TryGetValue(x.Path, out var older))
                {
                    if (older.ClassId == (int)ClassIDType.Texture2D && x.ClassId == (int)ClassIDType.Sprite) byPath[x.Path] = x;
                    continue;
                }
                byPath[x.Path] = x;
            }
        _bxCuiImages = byPath.Values.OrderBy(x => x.Path, System.StringComparer.Ordinal).ToList();
        if (_bxType != null)
            foreach (var kv in _bxByType.OrderBy(x => ((ClassIDType)x.Key).ToString(), System.StringComparer.Ordinal))
                _bxType.AddItem($"{((ClassIDType)kv.Key)} ({kv.Value.Count:N0})", kv.Key);
        BxProgress($"{_bxByType.Count} asset types, {_bxCuiImages.Count:N0} CUI image paths.");
    }

    void BxFillList(TreeItem root, string title, List<BxAsset> hits, string empty)
    {
        _bxListHits = hits;
        var hr = BxAdd(root, new BxItem { Kind = 9 }, title, $"{hits.Count:N0}");
        hr.SetSelectable(0, false); hr.SetSelectable(1, false); hr.SetCustomColor(0, new Color(1f, 0.85f, 0.45f));
        BxListPage(hr, 0);
        if (hits.Count == 0) { var e = _bxTree.CreateItem(hr); e.SetText(0, bundles.FileCount == 0 && _bxFPacks == null ? "(the game files are still loading)" : empty); }
    }

    void BxFillCui(TreeItem root, string q)
    {
        BxBuildAssets();
        var all = _bxCuiImages ?? new List<BxAsset>();
        var hits = q.Length == 0 ? all : all.Where(x => x.Path.Contains(q)).ToList();
        BxFillList(root, q.Length == 0 ? "CUI images (Sprites and image textures)" : $"CUI images for \"{q}\"", hits, "(no CUI image paths found)");
    }

    void BxFillType(TreeItem root, string q, int type)
    {
        BxBuildAssets();
        if (!_bxByType.TryGetValue(type, out var all)) all = new List<BxAsset>();
        var hits = q.Length == 0 ? all : all.Where(x => x.Path.Contains(q)).ToList();
        string name = ((ClassIDType)type).ToString();
        BxFillList(root, q.Length == 0 ? $"{name} asset paths" : $"{name} paths for \"{q}\"", hits, $"(no {name} asset paths found)");
    }

    void BxListPage(TreeItem parent, int offset)
    {
        var hits = _bxListHits;
        if (hits == null) return;
        for (int i = offset; i < hits.Count && i < offset + BxPage; i++)
        {
            var x = hits[i];
            if (x.F != null) { BxAdd(parent, new BxItem { Kind = 23, F = x.F, Entry = x.Entry, Path = x.Path, Size = x.Size }, x.Path + (_bxFPacks.Count > 1 ? $"   [{x.F.Name}]" : ""), BxFKindOf(x.F, x.Entry).ToString()); continue; }
            BxAdd(parent, new BxItem { Kind = 7, Sf = x.Sf, PathId = x.PathId, Path = x.Path, ClassId = x.ClassId, Size = x.Size }, x.Path, ((ClassIDType)x.ClassId).ToString());
        }
        if (hits.Count > offset + BxPage) BxAdd(parent, new BxItem { Kind = 10, Offset = offset + BxPage }, $"Show the next {BxPage:N0}…");
    }

    SerializedFile BxSf(string node)
    {
        var sf = bundles.Manager.assetsFileList.FirstOrDefault(f => string.Equals(f.fileName, node, System.StringComparison.OrdinalIgnoreCase));
        if (sf == null && bundles.Manager.TryLoadNode(node)) sf = bundles.Manager.assetsFileList.FirstOrDefault(f => string.Equals(f.fileName, node, System.StringComparison.OrdinalIgnoreCase));
        if (sf != null && sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
        return sf;
    }

    List<(string path, long pid)> BxContainer(SerializedFile sf)
    {
        if (_bxContainer.TryGetValue(sf, out var l)) return l;
        l = new();
        foreach (var info in sf.m_Objects)
        {
            if ((ClassIDType)info.classID != ClassIDType.AssetBundle) continue;
            if (bundles.Manager.LoadObjectByPathID(sf, info.m_PathID) is AssetBundle ab)
                foreach (var kv in ab.m_Container) l.Add((kv.Key.ToLowerInvariant(), kv.Value.asset.m_PathID));
        }
        l.Sort((a, b) => string.CompareOrdinal(a.path, b.path));
        _bxContainer[sf] = l;
        return l;
    }

    void BxExpand(TreeItem it)
    {
        var m = BxOf(it);
        if (m == null || m.Filled) return;
        m.Filled = true;
        for (var c = it.GetFirstChild(); c != null;) { var nx = c.GetNext(); if (BxOf(c)?.Kind == 8) { _bxMeta.Remove(c.GetInstanceId()); c.Free(); } c = nx; }
        if (m.Kind is >= 20 and <= 25) { BxExpandFerrite(it, m); return; }
        switch (m.Kind)
        {
            case 0:
                foreach (var (name, size, node) in m.B.Nodes)
                {
                    bool data = name.EndsWith(".resS", System.StringComparison.OrdinalIgnoreCase) || name.EndsWith(".resource", System.StringComparison.OrdinalIgnoreCase);
                    var ci = BxAdd(it, new BxItem { Kind = data ? 2 : 1, B = m.B, Node = name, Size = size }, name + (data ? "  (streamed data)" : ""), BxSize(size), !data);
                    ci.SetTooltipText(0, data ? "Picture / sound / mesh data the asset file streams from" : "Asset file: the objects of this bundle");
                }
                break;
            case 1:
            {
                var sf = BxSf(m.Node);
                if (sf == null) { var e = _bxTree.CreateItem(it); e.SetText(0, "(not an asset file the editor loaded)"); break; }
                m.Sf = sf;
                var cont = BxContainer(sf);
                if (cont.Count > 0) BxAdd(it, new BxItem { Kind = 3, Sf = sf, Folder = "" }, "Assets (by path)", $"{cont.Count:N0}", true);
                var byType = sf.m_Objects.GroupBy(o => o.classID).Select(g => (cls: g.Key, n: g.Count(), bytes: g.Sum(o => (long)o.byteSize))).OrderByDescending(t => t.n);
                var ti = BxAdd(it, new BxItem { Kind = 3, Sf = sf, Folder = null }, "Objects by type", $"{sf.m_Objects.Count:N0}");
                ti.SetSelectable(0, false);
                foreach (var (cls, n, bytes) in byType)
                    BxAdd(ti, new BxItem { Kind = 4, Sf = sf, ClassId = cls, Size = bytes }, $"{(ClassIDType)cls} ({n:N0})", BxSize(bytes), true);
                break;
            }
            case 3:
            {
                if (m.Folder == null) break;
                var cont = BxContainer(m.Sf);
                string pre = m.Folder;
                var dirs = new SortedDictionary<string, int>(System.StringComparer.Ordinal);
                var files = new List<(string path, long pid)>();
                int lo = BxLowerBound(cont, pre);
                for (int i = lo; i < cont.Count && cont[i].path.StartsWith(pre, System.StringComparison.Ordinal); i++)
                {
                    var rest = cont[i].path.Substring(pre.Length);
                    int sl = rest.IndexOf('/');
                    if (sl >= 0) { var d = rest.Substring(0, sl); dirs[d] = dirs.GetValueOrDefault(d) + 1; }
                    else files.Add(cont[i]);
                }
                foreach (var (d, n) in dirs)
                {
                    var di = BxAdd(it, new BxItem { Kind = 3, Sf = m.Sf, Folder = pre + d + "/" }, d + "/", $"{n:N0}", true);
                    di.SetCustomColor(0, new Color(1f, 0.85f, 0.45f));
                }
                foreach (var (p, pid) in files.Take(5000))
                {
                    var info = m.Sf.m_ObjectsDic.TryGetValue(pid, out var oi) ? oi : null;
                    BxAdd(it, new BxItem { Kind = 7, Sf = m.Sf, PathId = pid, Path = p, ClassId = info?.classID ?? 0, Size = info?.byteSize ?? 0 }, p.Substring(pre.Length), info != null ? ((ClassIDType)info.classID).ToString() : "");
                }
                if (files.Count > 5000) { var e = _bxTree.CreateItem(it); e.SetText(0, $"… {files.Count - 5000:N0} more (use Search)"); }
                break;
            }
            case 4: BxListObjects(it, m, 0); break;
        }
    }
    static int BxLowerBound(List<(string path, long pid)> l, string pre)
    {
        int a = 0, b = l.Count;
        while (a < b) { int mid = (a + b) / 2; if (string.CompareOrdinal(l[mid].path, pre) < 0) a = mid + 1; else b = mid; }
        return a;
    }

    const int BxPage = 2000;
    void BxListObjects(TreeItem it, BxItem m, int offset)
    {
        var infos = m.Sf.m_Objects.Where(o => o.classID == m.ClassId).Skip(offset).Take(BxPage + 1).ToList();
        bool go = (ClassIDType)m.ClassId == ClassIDType.GameObject;
        var names = go ? RustBuild.Core.BundleIndex.ReadGameObjectNames(m.Sf, infos) : null;
        for (int i = 0; i < System.Math.Min(infos.Count, BxPage); i++)
        {
            var info = infos[i];
            string n = go ? names[i] : BxName(m.Sf, info.m_PathID);
            BxAdd(it, new BxItem { Kind = 5, Sf = m.Sf, PathId = info.m_PathID, ClassId = info.classID, Size = info.byteSize }, string.IsNullOrEmpty(n) ? $"#{info.m_PathID}" : n, BxSize(info.byteSize));
        }
        if (infos.Count > BxPage) BxAdd(it, new BxItem { Kind = 6, Sf = m.Sf, ClassId = m.ClassId, Offset = offset + BxPage }, $"Show the next {BxPage:N0}…");
    }

    string BxName(SerializedFile sf, long pid)
    {
        try { return bundles.Manager.LoadObjectByPathID(sf, pid) is NamedObject no ? no.m_Name : (bundles.Manager.LoadObjectByPathID(sf, pid) is MonoBehaviour mb ? mb.m_Name : null); }
        catch { return null; }
    }

    // ------------------------------------------------------------------ details / preview
    void BxQueueSync()
    {
        if (_bxSyncQueued) return;
        _bxSyncQueued = true;
        Callable.From(() => { _bxSyncQueued = false; BxSyncSelection(); }).CallDeferred();
    }

    void BxCollectSelected(TreeItem it, List<TreeItem> rows)
    {
        if (it == null) return;
        if (it.IsSelected(0) || it.IsSelected(1)) rows.Add(it);
        for (var c = it.GetFirstChild(); c != null; c = c.GetNext()) BxCollectSelected(c, rows);
    }

    void BxSyncSelection()
    {
        var rows = new List<TreeItem>();
        BxCollectSelected(_bxTree.GetRoot(), rows);
        var items = new List<BxItem>();
        foreach (var row in rows)
            if (BxOf(row) is BxItem m && m.Kind is not 6 and not 8 and not 10 and not 25) items.Add(m);
        _bxSelection.Clear(); _bxSelection.AddRange(items);
        var focused = _bxTree.GetSelected();
        TreeItem more = focused != null && BxOf(focused) is BxItem mf && (mf.Kind is 6 or 10 or 25) ? focused
            : rows.FirstOrDefault(r => BxOf(r) is BxItem mm && (mm.Kind is 6 or 10 or 25));
        if (more != null) { BxClearSelection(null); BxSelect(more); return; }
        TreeItem primary = null;
        if (focused != null && rows.Contains(focused) && BxOf(focused) is BxItem pf && pf.Kind is not 8) primary = focused;
        else for (int i = rows.Count - 1; i >= 0; i--) if (BxOf(rows[i]) is BxItem pm && pm.Kind is not 8) { primary = rows[i]; break; }
        if (primary == null) { BxClearSelection("Select an item to see its details."); return; }
        BxSelect(primary);
        BxUpdateCopy();
        if (_bxSelection.Count > 1 && _bxSel != null) _bxInfo.Text += $"\n{_bxSelection.Count} rows selected. Copy copies all their paths; Extract uses the focused row.";
    }

    static string BxPathText(BxItem m)
    {
        if (m == null) return null;
        return m.Kind switch
        {
            0 => m.B?.Path,
            1 or 2 => m.B == null ? m.Node : m.B.Path + " :: " + m.Node,
            3 => m.Sf == null ? null : string.IsNullOrEmpty(m.Folder) ? m.Sf.fileName : m.Sf.fileName + "/" + m.Folder,
            4 => m.Sf == null ? null : m.Sf.fileName + " :: " + (ClassIDType)m.ClassId,
            5 => !string.IsNullOrEmpty(m.Path) ? m.Path : m.Sf == null ? null : m.Sf.fileName + " :: #" + m.PathId,
            7 => m.Path,
            _ => BxFPathText(m),
        };
    }

    void BxSetPath(string p)
    {
        bool has = !string.IsNullOrEmpty(p);
        _bxPathRow.Visible = has;
        _bxPath.Text = p ?? "";
        _bxPath.TooltipText = p ?? "";
    }

    void BxClearSelection(string info)
    {
        _bxSelection.Clear(); _bxSel = null;
        BxPreviewReset();
        _bxPrev.Texture = null; _bxText.Text = ""; _bxPlay.Visible = false;
        _bxExtract.Disabled = true; _bxRaw.Disabled = true;
        BxSetPath(null);
        BxUpdateCopy();
        if (info != null) _bxInfo.Text = info;
    }

    List<string> BxSelectedPaths()
    {
        var seen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>();
        IEnumerable<BxItem> src = _bxSelection.Count > 0 ? _bxSelection : _bxSel != null ? new[] { _bxSel } : System.Array.Empty<BxItem>();
        foreach (var m in src)
        {
            var p = BxPathText(m);
            if (!string.IsNullOrEmpty(p) && seen.Add(p)) paths.Add(p);
        }
        return paths;
    }

    void BxUpdateCopy()
    {
        var paths = BxSelectedPaths();
        if (_bxExtractSel != null)
        {
            int n = _bxSelection.Count(i => i.Kind is not 8 and not 9 and not 10 and not 6 and not 25);
            _bxExtractSel.Visible = n > 1;
            _bxExtractSel.Disabled = n < 2;
            _bxExtractSel.Text = n > 1 ? $"Extract All {n}…" : "Extract All Selected…";
        }
        _bxCopyPath.Disabled = paths.Count == 0;
        _bxCopyPath.Text = paths.Count > 1 ? $"Copy {paths.Count}" : "Copy";
        _bxCopyPath.TooltipText = paths.Count switch
        {
            0 => "Copy the selected asset path",
            1 => $"Copy {paths[0]}",
            _ => $"Copy {paths.Count} selected paths",
        };
        if (!_bxPathRow.Visible && paths.Count > 0)
        {
            _bxPathRow.Visible = true;
            _bxPath.Text = $"{paths.Count} selected paths";
            _bxPath.TooltipText = string.Join("\n", paths);
        }
    }

    void BxCopyPaths()
    {
        var paths = BxSelectedPaths();
        if (paths.Count == 0) return;
        DisplayServer.ClipboardSet(string.Join("\n", paths));
        BxProgress($"Copied {paths.Count} path{(paths.Count == 1 ? "" : "s")} to the clipboard.");
    }

    void BxSelect(TreeItem it)
    {
        var m = BxOf(it);
        _bxSel = m;
        BxPreviewReset();
        _bxPrev.Texture = null; _bxText.Text = ""; _bxPlay.Visible = false;
        if (m == null) { BxSetPath(null); return; }
        if (m.Kind is 6 or 10 or 25)
        {
            BxSetPath(null);
            _bxExtract.Disabled = true; _bxRaw.Disabled = true;
            var parent = it.GetParent();
            int kind = m.Kind, offset = m.Offset, classId = m.ClassId;
            var sf = m.Sf; var fp = m.F; var fk = m.FKind;
            ulong iid = it.GetInstanceId();
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(it)) { _bxMeta.Remove(iid); it.Free(); }
                if (!GodotObject.IsInstanceValid(parent)) return;
                if (kind == 25) BxFListKind(parent, fp, fk, offset);
                else if (kind == 6) BxListObjects(parent, new BxItem { Kind = 4, Sf = sf, ClassId = classId }, offset);
                else BxListPage(parent, offset);
            }).CallDeferred();
            return;
        }
        BxSetPath(BxPathText(m));
        _bxExtract.Disabled = m.Kind == 8; _bxRaw.Disabled = m.Kind is 3 or 4 or 8;
        if (m.F != null) { _bxRaw.Disabled = false; BxSelectFerrite(m); return; }
        switch (m.Kind)
        {
            case 0: _bxInfo.Text = $"{m.B.Rel}\n{BxSize(m.B.Size)}, {m.B.Nodes.Count} files inside. Expand it to see them."; break;
            case 1: _bxInfo.Text = $"{m.Node} in {m.B.Rel}\nAsset file, {BxSize(m.Size)}" + (m.Sf != null ? $", {m.Sf.m_Objects.Count:N0} objects." : "."); break;
            case 2: _bxInfo.Text = $"{m.Node} in {m.B.Rel}\nStreamed data (pictures, sounds, meshes the asset file points into), {BxSize(m.Size)}. Extract Raw… saves it."; break;
            case 3: _bxInfo.Text = $"Folder {(string.IsNullOrEmpty(m.Folder) ? "(all assets)" : m.Folder)} in {m.Sf?.fileName}. Extract… saves every asset in it."; break;
            case 4: _bxInfo.Text = $"Every {(ClassIDType)m.ClassId} in {m.Sf.fileName}: {m.Sf.m_Objects.Count(o => o.classID == m.ClassId):N0} objects, {BxSize(m.Size)}. Extract… saves them all."; break;
            case 5: case 7: BxShowObject(m); break;
        }
    }

    void BxShowObject(BxItem m)
    {
        AssetStudio.Object o = null;
        try { o = bundles.Manager.LoadObjectByPathID(m.Sf, m.PathId); } catch (System.Exception ex) { _bxInfo.Text = "Cannot read this object: " + ex.Message; return; }
        string type = o is MonoBehaviour mb1 && mb1.m_Script.TryGet(out var ms) ? $"MonoBehaviour ({ms.m_ClassName})" : ((ClassIDType)m.ClassId).ToString();
        var sb = new System.Text.StringBuilder();
        sb.Append($"{type}, {BxSize(m.Size)}, path ID {m.PathId}, in {m.Sf.fileName}");
        switch (o)
        {
            case AssetStudio.Texture2D t:
                sb.Append($"\n{t.m_Width} × {t.m_Height}, {t.m_TextureFormat}, {t.m_MipCount} mips");
                var img = BxUprightImage(GetGodotTexture(new PPtr<ASMTEX>(0, m.PathId, m.Sf), out _));
                if (img != null) _bxPrev.Texture = ImageTexture.CreateFromImage(img);
                break;
            case AssetStudio.Sprite sp:
                var spImg = SpriteImage(sp);
                if (spImg != null) _bxPrev.Texture = ImageTexture.CreateFromImage(spImg);
                sb.Append($"\nSprite, {sp.m_Rect.width:0.#} × {sp.m_Rect.height:0.#} px");
                _bxText.Text = "(Sprite image)";
                break;
            case AudioClip ac:
                sb.Append($"\n{ac.m_Length:F1} s, {ac.m_Channels} channel{(ac.m_Channels == 1 ? "" : "s")}, {ac.m_Frequency} Hz, {ac.m_CompressionFormat}");
                _bxPlay.Visible = true;
                break;
            case AssetStudio.Mesh me:
                sb.Append($"\n{me.m_VertexCount:N0} vertices, {me.m_SubMeshes?.Length ?? 0} parts");
                break;
            case AssetStudio.Shader sh:
            {
                var pf = sh.m_ParsedForm;
                int subs = pf?.m_SubShaders?.Length ?? 0, passes = 0;
                if (pf?.m_SubShaders != null) foreach (var ss in pf.m_SubShaders) passes += ss.m_Passes?.Length ?? 0;
                sb.Append($"\nShader, {subs} subshader{(subs == 1 ? "" : "s")}, {passes} pass{(passes == 1 ? "" : "es")}");
                var props = pf?.m_PropInfo?.m_Props;
                if (props != null) sb.Append($", {props.Length} propert{(props.Length == 1 ? "y" : "ies")}");
                if (sh.compressedBlob?.Length > 0) sb.Append($", {BxSize(sh.compressedBlob.Length)} compiled data");
                if (sh.m_Script?.Length > 0) sb.Append($", {BxSize(sh.m_Script.Length)} script");
                if (!string.IsNullOrEmpty(pf?.m_Name)) sb.Append($"\nName: {pf.m_Name}");
                if (!string.IsNullOrEmpty(pf?.m_FallbackName)) sb.Append($"\nFallback: {pf.m_FallbackName}");
                var text = new System.Text.StringBuilder("Compiled shader program is not shown.");
                if (props != null && props.Length > 0)
                {
                    text.Append($"\n\nProperties ({props.Length}):");
                    for (int i = 0; i < props.Length && text.Length < 20000; i++) text.Append('\n').Append(props[i].m_Name);
                }
                _bxText.Text = text.ToString();
                break;
            }
            case TextAsset ta:
                _bxText.Text = BxTextOf(ta.m_Script, 20000);
                break;
            case GameObject g:
                _bxText.Text = BxJson(BxGameObjectTree(g, 0, 3), 0, 60000);
                break;
        }
        if (_bxText.Text.Length == 0 && o != null)
        {
            try { _bxText.Text = BxJson(o.ToType(), 0, 60000); } catch { _bxText.Text = "(no readable fields)"; }
        }
        _bxInfo.Text = sb.ToString();
    }

    static Image BxUprightImage(Godot.Texture2D gt)
    {
        var img = gt?.GetImage();
        if (img == null) return null;
        img = (Image)img.Duplicate();
        if (img.IsCompressed()) img.Decompress();
        img.ClearMipmaps();
        img.FlipY();
        return img;
    }

    static string BxTextOf(byte[] d, int max)
    {
        if (d == null) return "";
        int bad = 0, n = System.Math.Min(d.Length, 4096);
        for (int i = 0; i < n; i++) if (d[i] < 9 || (d[i] > 13 && d[i] < 32)) bad++;
        if (bad > n / 50) return $"(binary data, {d.Length:N0} bytes)";
        var s = System.Text.Encoding.UTF8.GetString(d, 0, System.Math.Min(d.Length, max));
        return d.Length > max ? s + "\n…" : s;
    }

    void BxPlaySound()
    {
        if (_bxSel?.F != null)
        {
            if (BxFKindOf(_bxSel.F, _bxSel.Entry) == CookedKind.VideoClip) BxPlayVideoFerrite(_bxSel);   // BundleExplorer.Preview.cs
            else BxPlayFerrite(_bxSel);
            return;
        }
        if (_bxSel == null || bundles.Manager.LoadObjectByPathID(_bxSel.Sf, _bxSel.PathId) is not AudioClip ac) return;
        var t = FxClip(ac);
        if (!t.IsCompleted) { BxProgress("Decoding…"); t.ContinueWith(_ => Callable.From(BxPlaySound).CallDeferred()); return; }
        var st = FxOnceStream(ac);
        if (st == null) { BxProgress("This sound cannot be decoded."); return; }
        _bxAudio.Stream = st; _bxAudio.Play();
        BxProgress($"Playing {ac.m_Name}.");
    }

    // ------------------------------------------------------------------ JSON of fields
    static string BxJson(object o, int depth, int max)
    {
        var sb = new System.Text.StringBuilder();
        BxJsonW(sb, o, depth, max);
        return sb.ToString();
    }
    static void BxJsonW(System.Text.StringBuilder sb, object o, int d, int max)
    {
        if (sb.Length > max) return;
        string ind = new string(' ', d * 2);
        switch (o)
        {
            case null: sb.Append("null"); return;
            case string s: sb.Append('"').Append(s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t")).Append('"'); return;
            case bool b: sb.Append(b ? "true" : "false"); return;
            case float f: sb.Append(float.IsFinite(f) ? f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "null"); return;
            case double db: sb.Append(double.IsFinite(db) ? db.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "null"); return;
            case byte[] bytes: sb.Append('"').Append(System.Convert.ToBase64String(bytes, 0, System.Math.Min(bytes.Length, 1 << 20))).Append('"'); return;
            case IDictionary dict:
                sb.Append("{\n");
                int k = 0;
                foreach (DictionaryEntry e in dict)
                {
                    if (k++ > 0) sb.Append(",\n");
                    sb.Append(ind).Append("  \"").Append(e.Key).Append("\": ");
                    BxJsonW(sb, e.Value, d + 1, max);
                    if (sb.Length > max) { sb.Append("\n…"); return; }
                }
                sb.Append('\n').Append(ind).Append('}');
                return;
            case IList list:
                if (list.Count > 0 && list[0] is IDictionary || list.Count > 16)
                {
                    sb.Append("[\n");
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (i > 0) sb.Append(",\n");
                        sb.Append(ind).Append("  ");
                        BxJsonW(sb, list[i], d + 1, max);
                        if (sb.Length > max) { sb.Append("\n…"); return; }
                    }
                    sb.Append('\n').Append(ind).Append(']');
                }
                else
                {
                    sb.Append('[');
                    for (int i = 0; i < list.Count; i++) { if (i > 0) sb.Append(", "); BxJsonW(sb, list[i], d + 1, max); }
                    sb.Append(']');
                }
                return;
            case System.Collections.Generic.KeyValuePair<string, object> kv: sb.Append("{\"").Append(kv.Key).Append("\": "); BxJsonW(sb, kv.Value, d + 1, max); sb.Append('}'); return;
            default:
                if (o is System.IConvertible) sb.Append(System.Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture));
                else { sb.Append('"').Append(o.ToString()?.Replace("\"", "'")).Append('"'); }
                return;
        }
    }

    // A prefab as a tree: name, active, components (type + fields), children.
    object BxGameObjectTree(GameObject g, int depth, int fieldDepth)
    {
        g.EnsureLinks();
        var d = new System.Collections.Specialized.OrderedDictionary { ["name"] = g.m_Name, ["active"] = g.m_IsActive, ["layer"] = (int)g.m_Layer };
        var comps = new List<object>();
        foreach (var cp in g.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c)) continue;
            if (c.type == ClassIDType.Transform) continue;
            var cd = new System.Collections.Specialized.OrderedDictionary { ["type"] = c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : c.type.ToString() };
            if (fieldDepth > 0) { try { cd["fields"] = c.ToType(); } catch { } }
            comps.Add(cd);
        }
        d["components"] = comps;
        if (g.m_Transform != null)
        {
            var t = g.m_Transform;
            d["position"] = $"{t.m_LocalPosition.X:0.###}, {t.m_LocalPosition.Y:0.###}, {t.m_LocalPosition.Z:0.###}";
            d["rotation"] = $"{t.m_LocalRotation.X:0.####}, {t.m_LocalRotation.Y:0.####}, {t.m_LocalRotation.Z:0.####}, {t.m_LocalRotation.W:0.####}";
            d["scale"] = $"{t.m_LocalScale.X:0.###}, {t.m_LocalScale.Y:0.###}, {t.m_LocalScale.Z:0.###}";
            if (depth < 40)
            {
                var kids = new List<object>();
                foreach (var ch in t.m_Children) if (ch.TryGet(out var ct) && ct.m_GameObject.TryGet(out var cg)) kids.Add(BxGameObjectTree(cg, depth + 1, fieldDepth));
                if (kids.Count > 0) d["children"] = kids;
            }
        }
        return d;
    }

    // ------------------------------------------------------------------ extraction
    sealed class BxJob { public string Dir; public List<(SerializedFile sf, long pid, string rel)> Work = new(); public List<(BxFPack f, int e)> FWork = new(); public int Done, Files, Failed; public bool Raw; public System.Diagnostics.Stopwatch Sw = System.Diagnostics.Stopwatch.StartNew(); }
    BxJob _bxJob; Task<string> _bxRawTask; long _bxRawDone, _bxRawTotal; volatile bool _bxRawCancel;
    static readonly HashSet<ClassIDType> BxAssetTypes = new()
    {
        ClassIDType.Texture2D, ClassIDType.Mesh, ClassIDType.AudioClip, ClassIDType.TextAsset, ClassIDType.Material, ClassIDType.Shader, ClassIDType.Font,
        ClassIDType.Sprite, ClassIDType.AnimationClip, ClassIDType.Cubemap, ClassIDType.VideoClip, ClassIDType.Texture2DArray, ClassIDType.Texture3D,
        ClassIDType.AnimatorController, ClassIDType.AnimatorOverrideController, ClassIDType.Avatar, ClassIDType.PhysicMaterial, ClassIDType.TerrainData,
    };

    void BxPickDir(string mode)
    {
        _bxDirItems.Clear();
        if (mode == "all")
        {
            foreach (var m in _bxSelection)
                if (m.Kind is not 8 and not 9 and not 10 and not 6 and not 25) _bxDirItems.Add(m);
            if (_bxDirItems.Count < 2) return;
        }
        else if (_bxSel != null) _bxDirItems.Add(_bxSel);
        if (_bxDirItems.Count == 0) return;
        if (_bxDir == null)
        {
            _bxDir = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenDir, Title = "Extract to folder" };
            _bxDir.DirSelected += d => { _bxDir.Hide(); BxExtractItems(_bxDirItems, d, _bxDirMode == "raw"); };
            AddChild(_bxDir);
        }
        _bxDirMode = mode;
        _bxDir.PopupCenteredRatio(0.7f);
    }

    // Starts the extraction of an item (also the verifier's entry). Returns what was queued.
    string BxExtractTo(BxItem m, string dir, bool raw) => BxExtractItems(new List<BxItem> { m }, dir, raw);

    string BxExtractItems(List<BxItem> items, string dir, bool raw)
    {
        if (items == null || items.Count == 0) return "nothing selected";
        if (_bxJob != null || _bxRawTask != null) { BxProgress("An extraction is already running."); return "busy"; }
        System.IO.Directory.CreateDirectory(dir);
        if (raw && items.Count == 1 && items[0].Kind is 0 or 1 or 2 && items[0].F == null)
        {
            var m = items[0];
            var nodes = m.Kind == 0 ? m.B.Nodes : m.B.Nodes.Where(n => n.name == m.Node).ToList();
            string sub = m.Kind == 0 ? System.IO.Path.Combine(dir, System.IO.Path.GetFileNameWithoutExtension(m.B.Rel)) : dir;
            System.IO.Directory.CreateDirectory(sub);
            _bxRawTotal = nodes.Sum(n => n.size); _bxRawDone = 0; _bxRawCancel = false;
            string path = m.B.Path;
            _bxRawTask = Task.Run(() => BxRawCopy(path, nodes.Select(n => n.name).ToList(), sub));
            _bxCancel.Visible = true;
            if (_bxBar != null) { _bxBar.Visible = true; _bxBar.MaxValue = Math.Max(1, _bxRawTotal); _bxBar.Value = 0; }
            return $"raw {nodes.Count} file(s), {BxSize(_bxRawTotal)}";
        }
        var job = new BxJob { Dir = dir, Raw = raw };
        if (BxFerriteQueue(items, job))
        {
            if (job.FWork.Count == 0) { BxProgress("Nothing to extract here (tick All object types for every cooked kind)."); return "empty"; }
            _bxJob = job;
            _bxCancel.Visible = true;
            if (_bxBar != null) { _bxBar.Visible = true; _bxBar.MaxValue = Math.Max(1, job.FWork.Count); _bxBar.Value = 0; }
            BxProgress($"Extracting {job.FWork.Count:N0} assets…");
            return $"queued {job.FWork.Count}";
        }
        var seen = new Dictionary<SerializedFile, HashSet<long>>();
        void AddWork(SerializedFile sf, long pid, string rel)
        {
            if (sf == null) return;
            if (!seen.TryGetValue(sf, out var pids)) seen[sf] = pids = new HashSet<long>();
            if (pids.Add(pid)) job.Work.Add((sf, pid, rel));
        }
        bool all = _bxAllTypes?.ButtonPressed == true;
        void AddSf(SerializedFile sf, string rel)
        {
            if (sf == null) return;
            var cont = BxContainer(sf).ToDictionary(c => c.pid, c => c.path);
            foreach (var info in sf.m_Objects)
            {
                var ct = (ClassIDType)info.classID;
                if (cont.TryGetValue(info.m_PathID, out var cp)) AddWork(sf, info.m_PathID, cp);
                else if (all || BxAssetTypes.Contains(ct)) AddWork(sf, info.m_PathID, System.IO.Path.Combine(rel, ct.ToString()));
            }
        }
        foreach (var m in items)
        {
            if (m == null) continue;
            switch (m.Kind)
            {
                case 0: foreach (var n in m.B.Nodes) if (!n.name.EndsWith(".resS") && !n.name.EndsWith(".resource")) AddSf(BxSf(n.name), System.IO.Path.GetFileNameWithoutExtension(m.B.Rel)); break;
                case 1: AddSf(m.Sf ?? BxSf(m.Node), m.Node); break;
                case 3:
                    if (m.Sf == null) break;
                    if (m.Folder == null) { AddSf(m.Sf, m.Sf.fileName); break; }
                    foreach (var (p, pid) in BxContainer(m.Sf).Where(c => c.path.StartsWith(m.Folder, System.StringComparison.Ordinal))) AddWork(m.Sf, pid, p);
                    break;
                case 4: foreach (var info in m.Sf.m_Objects.Where(o => o.classID == m.ClassId)) AddWork(m.Sf, info.m_PathID, ((ClassIDType)m.ClassId).ToString()); break;
                case 5: AddWork(m.Sf, m.PathId, ""); break;
                case 7: AddWork(m.Sf, m.PathId, m.Path); break;
            }
        }
        if (job.Work.Count == 0) { BxProgress("Nothing to extract here."); return "empty"; }
        _bxJob = job;
        _bxCancel.Visible = true;
        if (_bxBar != null) { _bxBar.Visible = true; _bxBar.MaxValue = Math.Max(1, job.Work.Count); _bxBar.Value = 0; }
        BxProgress($"Extracting {job.Work.Count:N0} objects…");
        return $"queued {job.Work.Count}";
    }

    string BxRawCopy(string bundlePath, List<string> names, string dir)
    {
        var fr = new FileReader(bundlePath);
        try
        {
            var bf = new BundleFile(fr);
            int n = 0;
            foreach (var node in bf.Nodes)
            {
                if (!names.Contains(System.IO.Path.GetFileName(node.path))) continue;
                using var src = bf.GetNodeStream(node);
                using var dst = System.IO.File.Create(System.IO.Path.Combine(dir, System.IO.Path.GetFileName(node.path)));
                var buf = new byte[1 << 20]; int r;
                while ((r = src.Read(buf, 0, buf.Length)) > 0)
                {
                    if (_bxRawCancel) return "Cancelled.";
                    dst.Write(buf, 0, r);
                    System.Threading.Interlocked.Add(ref _bxRawDone, r);
                }
                n++;
            }
            return $"Saved {n} raw file{(n == 1 ? "" : "s")} ({BxSize(_bxRawDone)}) to {dir}.";
        }
        finally { fr.Dispose(); }
    }

    void BxJobStep()
    {
        var job = _bxJob;
        if (job == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int total = job.Work.Count + job.FWork.Count;
        while (job.Done < total && sw.ElapsedMilliseconds < 25)
        {
            if (job.FWork.Count > 0)
            {
                var (ff, fe) = job.FWork[job.Done++];
                try { job.Files += BxExportFerrite(ff, fe, job.Dir, job.Raw); }
                catch (System.Exception ex) { job.Failed++; if (job.Failed <= 5) GD.Print($"[bundles] extract {BxFPathOf(ff, fe)}: {ex.Message}"); }
                continue;
            }
            var (sf, pid, rel) = job.Work[job.Done++];
            try { job.Files += BxExportOne(sf, pid, job.Dir, rel, job.Raw); }
            catch (System.Exception ex) { job.Failed++; if (job.Failed <= 5) GD.Print($"[bundles] extract #{pid}: {ex.Message}"); }
        }
        if (job.Done >= total)
        {
            _bxJob = null; _bxCancel.Visible = false;
            if (_bxBar != null) _bxBar.Visible = false;
            BxProgress($"Saved {job.Files:N0} file{(job.Files == 1 ? "" : "s")} to {job.Dir} in {job.Sw.Elapsed.TotalSeconds:F0} s" + (job.Failed > 0 ? $" ({job.Failed} could not be written)." : "."));
            _bxLastJob = $"files={job.Files} failed={job.Failed} objects={total}";
        }
        else
        {
            if (_bxBar != null) { _bxBar.Visible = true; _bxBar.MaxValue = Math.Max(1, total); _bxBar.Value = job.Done; }
            BxProgress($"Extracting… {job.Done:N0} of {total:N0} ({job.Files:N0} files)");
        }
    }
    string _bxLastJob = "";

    static string BxSafe(string s)
    {
        if (string.IsNullOrEmpty(s)) return "unnamed";
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 120 ? s.Substring(0, 120) : s;
    }

    // One object to file(s). rel: an asset path (assets/…/x.prefab → that folder) or a sub folder. Returns files written.
    int BxExportOne(SerializedFile sf, long pid, string dir, string rel, bool raw)
    {
        var o = bundles.Manager.LoadObjectByPathID(sf, pid);
        string sub = dir, stem;
        if (!string.IsNullOrEmpty(rel) && rel.StartsWith("assets/"))
        {
            var parts = rel.Split('/');
            sub = System.IO.Path.Combine(new[] { dir }.Concat(parts.Take(parts.Length - 1).Select(BxSafe)).ToArray());
            stem = BxSafe(System.IO.Path.GetFileNameWithoutExtension(parts[^1]));
        }
        else
        {
            if (!string.IsNullOrEmpty(rel)) sub = System.IO.Path.Combine(dir, rel);
            string n = o is NamedObject no ? no.m_Name : o is MonoBehaviour mb ? mb.m_Name : null;
            string kind = o is MonoBehaviour mb2 && mb2.m_Script.TryGet(out var ms2) ? ms2.m_ClassName : ((ClassIDType)sf.m_ObjectsDic[pid].classID).ToString();
            stem = BxSafe(string.IsNullOrEmpty(n) ? $"{kind}_{pid}" : n);
        }
        System.IO.Directory.CreateDirectory(sub);
        string F(string ext)
        {
            var p = System.IO.Path.Combine(sub, stem + ext);
            for (int k = 2; System.IO.File.Exists(p); k++) p = System.IO.Path.Combine(sub, $"{stem}_{k}{ext}");
            return p;
        }
        if (raw)
        {
            var info = sf.m_ObjectsDic[pid];
            var r = sf.reader;
            lock (r) { r.Position = info.byteStart; System.IO.File.WriteAllBytes(F(".bytes"), r.ReadBytes((int)info.byteSize)); }
            return 1;
        }
        switch (o)
        {
            case AssetStudio.Texture2D t:
            {
                var img = BxUprightImage(GetGodotTexture(new PPtr<ASMTEX>(0, pid, sf), out _));
                if (img == null) break;
                if (img.GetFormat() != Image.Format.Rgba8 && img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgba8);
                img.SavePng(F(".png"));
                return 1;
            }
            case AssetStudio.Sprite sp:
            {
                var img = SpriteImage(sp);
                if (img == null) break;
                img = (Image)img.Duplicate();
                if (img.IsCompressed()) img.Decompress();
                img.ClearMipmaps();
                if (img.GetFormat() != Image.Format.Rgba8 && img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgba8);
                img.SavePng(F(".png"));
                return 1;
            }
            case AudioClip ac:
            {
                var data = ac.m_AudioData?.GetData();
                if (data == null || data.Length == 0) break;
                var s = FsbVorbis.ParseFsb5(data);
                if (s != null && s.Mode == 15 && FsbVorbis.ToOgg(s, out _) is { } ogg) { System.IO.File.WriteAllBytes(F(".ogg"), ogg); return 1; }
                if (s != null && s.Mode == 2 && Fsb5Pcm16(data) is { Length: >= 4 } pcm) { BxWriteWav(F(".wav"), pcm, s.Rate, s.Channels); return 1; }
                System.IO.File.WriteAllBytes(F(".fsb"), data);
                return 1;
            }
            case AssetStudio.Mesh me:
            {
                var am = GetArrayMesh(me);
                if (am == null || am.GetSurfaceCount() == 0) break;
                System.IO.File.WriteAllText(F(".obj"), BxObj(am, me.m_Name));
                return 1;
            }
            case TextAsset ta:
            {
                string ext = System.IO.Path.HasExtension(ta.m_Name) ? "" : (BxTextOf(ta.m_Script, 64).StartsWith("(binary") ? ".bytes" : ".txt");
                System.IO.File.WriteAllBytes(F(ext), ta.m_Script ?? new byte[0]);
                return 1;
            }
            case GameObject g:
                System.IO.File.WriteAllText(F(".prefab.json"), BxJson(BxGameObjectTree(g, 0, 1), 0, 64 << 20));
                return 1;
        }
        System.IO.File.WriteAllText(F(".json"), BxJson(o?.ToType(), 0, 64 << 20));
        return 1;
    }

    static void BxWriteWav(string path, byte[] pcm, int rate, int ch)
    {
        using var f = new System.IO.BinaryWriter(System.IO.File.Create(path));
        f.Write("RIFF"u8.ToArray()); f.Write(36 + pcm.Length); f.Write("WAVEfmt "u8.ToArray());
        f.Write(16); f.Write((short)1); f.Write((short)ch); f.Write(rate); f.Write(rate * ch * 2); f.Write((short)(ch * 2)); f.Write((short)16);
        f.Write("data"u8.ToArray()); f.Write(pcm.Length); f.Write(pcm);
    }

    // Wavefront OBJ of a mesh (Godot space: metres, Y up), one group per part.
    static string BxObj(ArrayMesh am, string name)
    {
        var sb = new System.Text.StringBuilder($"# {name} — extracted by RustBuild\n");
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        int vbase = 1;
        for (int s = 0; s < am.GetSurfaceCount(); s++)
        {
            var a = am.SurfaceGetArrays(s);
            var v = a[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array();
            var n = a[(int)Godot.Mesh.ArrayType.Normal].VariantType == Variant.Type.Nil ? null : a[(int)Godot.Mesh.ArrayType.Normal].AsVector3Array();
            var uv = a[(int)Godot.Mesh.ArrayType.TexUV].VariantType == Variant.Type.Nil ? null : a[(int)Godot.Mesh.ArrayType.TexUV].AsVector2Array();
            var idx = a[(int)Godot.Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : a[(int)Godot.Mesh.ArrayType.Index].AsInt32Array();
            sb.Append($"o {name}_{s}\n");
            foreach (var p in v) sb.Append(string.Format(ci, "v {0} {1} {2}\n", p.X, p.Y, p.Z));
            if (uv != null) foreach (var t in uv) sb.Append(string.Format(ci, "vt {0} {1}\n", t.X, 1f - t.Y));
            if (n != null) foreach (var t in n) sb.Append(string.Format(ci, "vn {0} {1} {2}\n", t.X, t.Y, t.Z));
            int cnt = idx?.Length ?? v.Length;
            for (int i = 0; i + 2 < cnt; i += 3)
            {
                int a0 = (idx?[i] ?? i) + vbase, a1 = (idx?[i + 2] ?? i + 2) + vbase, a2 = (idx?[i + 1] ?? i + 1) + vbase;   // Godot clockwise → OBJ counter-clockwise
                string Fv(int k) => uv != null && n != null ? $"{k}/{k}/{k}" : uv != null ? $"{k}/{k}" : n != null ? $"{k}//{k}" : $"{k}";
                sb.Append($"f {Fv(a0)} {Fv(a1)} {Fv(a2)}\n");
            }
            vbase += v.Length;
        }
        return sb.ToString();
    }



}
