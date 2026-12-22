using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

public partial class Main
{
    sealed class CmoSettings
    {
        public bool Simplify = true; public float Keep = 0.75f;
        public int MaxTex; public string Format = "Lossy WebP"; public float Quality = 0.85f;
        public bool DropTangents, DropColors;
    }

    sealed class CmoPrepared
    {
        public CmRaw Raw; public string Id; public byte[] Glb, Deflated; public uint Crc;
        public Aabb Box; public int Tris, Textures;
    }

    sealed class CmoMapEntry
    {
        public string Name = "", File = ""; public long Bytes, Packed; public int Tris, Textures;
        public bool External, Missing;
    }

    sealed class CmoRow
    {
        public string Id, Name, Source;
        public CmModel Model;
        public int Placements, Tris, Textures;
        public long StoredBytes, GlbBytes;
        public bool InMap, External, Missing;
    }

    sealed class CmoRunResult
    {
        public CmoOptimizeOp Op; public CmModel Made; public int Targets;
        public long BeforeBytes, AfterBytes; public bool Cancelled, Big, Same; public string Error;
    }

    PanelContainer _cmoWin;
    Tree _cmoTree;
    Label _cmoInfo, _cmoDetail, _cmoStatus, _cmoKeepLbl, _cmoQualLbl;
    Button _cmoCleanBtn, _cmoRunBtn, _cmoPreviewBtn, _cmoSelectAllBtn;
    CheckBox _cmoSimplify, _cmoDropTan, _cmoDropCol;
    HSlider _cmoKeep, _cmoQuality;
    OptionButton _cmoTexSize, _cmoTexFmt;
    ConfirmationDialog _cmoConfirm;
    PanelContainer _cmoPrevWin;
    Label _cmoPrevInfo, _cmoPrevStats;
    Button _cmoPrevApplyBtn;
    SubViewport _cmoPrevVpOld, _cmoPrevVpNew;
    Node3D _cmoPrevRootOld, _cmoPrevRootNew;
    Camera3D _cmoPrevCamOld, _cmoPrevCamNew;
    CmoRow _cmoPrevRow;
    CmoPrepared _cmoPrevPrepared;
    CmoSettings _cmoPrevSettings;
    byte[] _cmoPrevSource;
    readonly List<CmoRow> _cmoRows = new();
    readonly HashSet<string> _cmoSelIds = new(StringComparer.Ordinal);
    string _cmoSelId;
    bool _cmoSync, _cmoBusy, _cmoTickOn, _cmoSelPend;
    int _cmoSortCol;
    bool _cmoSortAsc = true;
    long _cmoSerial, _cmoSig;
    double _cmoNext;
    static readonly int[] CmoTexSizes = { 0, 4096, 2048, 1024, 512, 256 };
    static readonly string[] CmoFormats = { "PNG", "Lossy WebP", "JPEG" };
    static readonly string[] CmoTitles = { "Model", "Placed", "Triangles", "Textures", "Stored" };

    void OpenCmOptimizeWindow()
    {
        if (_cmoWin == null) BuildCmOptimizeWindow();
        _cmoWin.Visible = true;
        _cmoWin.MoveToFront();
        CmoRefresh(true);
    }

    void BuildCmOptimizeWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _cmoWin = new PanelContainer { Name = "ModelOptimizerWindow", Position = new Vector2(80, 116), CustomMinimumSize = new Vector2(860, 0), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 7);
        _cmoWin.AddChild(vb);

        var hint = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(840, 0),
            Modulate = new Color(0.88f, 0.94f, 1f),
            Text = "Every imported 3D model stored in this map. Ctrl / Shift-click selects several models; Optimize Selected rebuilds them all. Preview shows the highlighted model before anything changes. Click a column header to sort. Clean Map Data removes model files no placement uses. Save the map to write the result into the file.",
        };
        vb.AddChild(hint);

        _cmoInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(840, 0), Modulate = new Color(0.85f, 0.88f, 0.92f) };
        _cmoInfo.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_cmoInfo);

        _cmoTree = new Tree
        {
            HideRoot = true, Columns = 5, ColumnTitlesVisible = true, SelectMode = Tree.SelectModeEnum.Multi,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(840, 270), FocusMode = Control.FocusModeEnum.Click,
            TooltipText = "The 3D models in this map. Click selects one model; Ctrl / Shift-click selects several. Optimize Selected rebuilds every selected model. Clean Map Data removes the models nothing uses.",
        };
        _cmoTree.AddThemeFontSizeOverride("font_size", 13);
        int[] widths = { 360, 70, 100, 80, 140 };
        for (int c = 0; c < CmoTitles.Length; c++)
        {
            _cmoTree.SetColumnTitle(c, CmoTitles[c]);
            _cmoTree.SetColumnTitleAlignment(c, HorizontalAlignment.Left);
            _cmoTree.SetColumnCustomMinimumWidth(c, widths[c]);
            _cmoTree.SetColumnExpand(c, c == 0);
            _cmoTree.SetColumnExpandRatio(c, c == 0 ? 3 : 1);
            _cmoTree.SetColumnClipContent(c, true);
        }
        _cmoTree.ColumnTitleClicked += (col, btn) =>
        {
            if (btn != (long)MouseButton.Left) return;
            int c = (int)col;
            if (_cmoSortCol == c) _cmoSortAsc = !_cmoSortAsc;
            else { _cmoSortCol = c; _cmoSortAsc = c == 0; }
            CmoSortRows();
            CmoUpdateTitles();
            CmoBuildTree();
        };
        _cmoTree.MultiSelected += CmoSelectSignal;
        _cmoTree.CellSelected += CmoSelectionDirty;
        _cmoTree.ItemMouseSelected += (pos, btn) => { if (btn == (long)MouseButton.Left) CmoSelectionDirty(); };
        _cmoTree.NothingSelected += () => CmoSelectionCleared();
        vb.AddChild(_cmoTree);

        _cmoDetail = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(840, 48),
            Modulate = new Color(0.92f, 0.95f, 1f),
        };
        _cmoDetail.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_cmoDetail);

        var grid = new GridContainer { Columns = 2 }; grid.AddThemeConstantOverride("h_separation", 10); grid.AddThemeConstantOverride("v_separation", 6);
        vb.AddChild(grid);

        _cmoSimplify = new CheckBox { Text = "Simplify the mesh", ButtonPressed = true };
        _cmoSimplify.Toggled += _ => CmoUpdateSettingsUi();
        CmoGridRow(grid, "Geometry", _cmoSimplify, "Merges nearby vertices and drops the triangles that collapse, which lowers both the vertex and triangle count. 100 % leaves the mesh as it is.");

        var keepRow = new HBoxContainer(); keepRow.AddThemeConstantOverride("separation", 8);
        _cmoKeep = new HSlider { MinValue = 5, MaxValue = 100, Step = 5, Value = 75, ExpEdit = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(220, 0), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        _cmoKeepLbl = new Label { CustomMinimumSize = new Vector2(70, 0), Text = "75 %" };
        _cmoKeep.ValueChanged += _ => CmoUpdateSettingsUi();
        keepRow.AddChild(_cmoKeep); keepRow.AddChild(_cmoKeepLbl);
        CmoGridRow(grid, "Keep triangles", keepRow, "Approximate share of the original triangles to keep. Lower values make smaller files but lose more shape; 100 % does not simplify.");

        _cmoTexSize = new OptionButton { FitToLongestItem = false };
        foreach (var s in new[] { "Original (no size change)", "4096 px", "2048 px", "1024 px", "512 px", "256 px" }) _cmoTexSize.AddItem(s);
        _cmoTexSize.Selected = 0;
        CmoGridRow(grid, "Max texture size", _cmoTexSize, "Textures bigger than this are scaled down. Smaller textures are the biggest saving when a model has large images.");

        _cmoTexFmt = new OptionButton { FitToLongestItem = false };
        _cmoTexFmt.AddItem("PNG (lossless, any glTF loader)");
        _cmoTexFmt.AddItem("WebP (smallest, needs EXT_texture_webp)");
        _cmoTexFmt.AddItem("JPEG (small, no transparency)");
        _cmoTexFmt.Selected = 1;
        _cmoTexFmt.ItemSelected += _ => CmoUpdateSettingsUi();
        CmoGridRow(grid, "Texture format", _cmoTexFmt, "How the textures are stored. WebP and JPEG shrink photographs a lot; PNG keeps every pixel and transparency exactly.");

        var qualRow = new HBoxContainer(); qualRow.AddThemeConstantOverride("separation", 8);
        _cmoQuality = new HSlider { MinValue = 10, MaxValue = 100, Step = 5, Value = 85, ExpEdit = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(220, 0), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        _cmoQualLbl = new Label { CustomMinimumSize = new Vector2(70, 0), Text = "85 %" };
        _cmoQuality.ValueChanged += _ => CmoUpdateSettingsUi();
        qualRow.AddChild(_cmoQuality); qualRow.AddChild(_cmoQualLbl);
        CmoGridRow(grid, "Texture quality", qualRow, "WebP / JPEG quality. Lower values save more space and show more blocky or blurry texture detail.");

        _cmoDropTan = new CheckBox { Text = "Drop tangents" };
        CmoGridRow(grid, "Tangent data", _cmoDropTan, "Tangents are extra per-vertex data for normal maps. Dropping them saves space, but normal-mapped surfaces may look wrong.");
        _cmoDropCol = new CheckBox { Text = "Drop vertex colours" };
        CmoGridRow(grid, "Vertex colours", _cmoDropCol, "Remove per-vertex colour data. Do this only when the model's textures carry all of its colour.");

        var actions = new HBoxContainer(); actions.AddThemeConstantOverride("separation", 7);
        _cmoCleanBtn = new Button { Text = "Clean Map Data…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Remove every stored model not used by a placement on this map, and fold the model layers into one entry." };
        _cmoCleanBtn.Pressed += CmoCleanAsk;
        actions.AddChild(_cmoCleanBtn);
        _cmoSelectAllBtn = new Button { Text = "Select All", FocusMode = Control.FocusModeEnum.None, TooltipText = "Select every imported model in the list for batch optimizing." };
        _cmoSelectAllBtn.Pressed += CmoSelectAll;
        actions.AddChild(_cmoSelectAllBtn);
        _cmoPreviewBtn = new Button
        {
            Text = "Preview…", FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Optimize a copy of the highlighted model and compare it with the original before changing the map.",
        };
        _cmoPreviewBtn.Pressed += CmoPreview;
        actions.AddChild(_cmoPreviewBtn);
        _cmoRunBtn = new Button
        {
            Text = "Optimize Selected", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Rebuild every selected model with the settings above. Placements keep their position, rotation and scale.",
        };
        _cmoRunBtn.Pressed += CmoRun;
        actions.AddChild(_cmoRunBtn);
        var close = new Button { Text = "Close", FocusMode = Control.FocusModeEnum.None };
        close.Pressed += () => _cmoWin.Visible = false;
        actions.AddChild(close);
        vb.AddChild(actions);

        _cmoStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(840, 0), Modulate = new Color(1f, 0.78f, 0.35f), Text = "Ready." };
        _cmoStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_cmoStatus);

        var help = new Label
        {
            Text = "Each optimized model gets a new content ID, so the map can keep the old model until you clean or save. Ctrl+Z restores the whole selection in one step. Clean Map Data is also undoable.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(840, 0), Modulate = new Color(1f, 1f, 1f, 0.65f),
        };
        help.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(help);

        _uiLayer.AddChild(_cmoWin);
        MakeFloating(_cmoWin, "Optimize 3D Model Data", 860, 0);
        if (!_cmoTickOn)
        {
            _cmoTickOn = true;
            var timer = new Godot.Timer { WaitTime = 0.75, Autostart = true };
            timer.Timeout += CmoTick;
            _cmoWin.AddChild(timer);
        }
        CmoUpdateSettingsUi();
    }

    static void CmoGridRow(GridContainer grid, string label, Control control, string tip)
    {
        var lab = new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass };
        grid.AddChild(lab);
        control.TooltipText = tip;
        control.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        grid.AddChild(control);
    }

    void CmoUpdateSettingsUi()
    {
        if (_cmoKeepLbl != null) _cmoKeepLbl.Text = $"{_cmoKeep.Value:0} %";
        if (_cmoQualLbl != null) _cmoQualLbl.Text = $"{_cmoQuality.Value:0} %";
        bool simplify = _cmoSimplify?.ButtonPressed ?? true;
        if (_cmoKeep != null) _cmoKeep.Editable = simplify && !_cmoBusy && _cmjJob == null;
        bool lossy = _cmoTexFmt != null && _cmoTexFmt.Selected != 0;
        if (_cmoQuality != null) _cmoQuality.Editable = lossy && !_cmoBusy && _cmjJob == null;
        if (_cmoSimplify != null) _cmoSimplify.Disabled = _cmoBusy || _cmjJob != null;
        if (_cmoDropTan != null) _cmoDropTan.Disabled = _cmoBusy || _cmjJob != null;
        if (_cmoDropCol != null) _cmoDropCol.Disabled = _cmoBusy || _cmjJob != null;
        if (_cmoTexSize != null) _cmoTexSize.Disabled = _cmoBusy || _cmjJob != null;
        if (_cmoTexFmt != null) _cmoTexFmt.Disabled = _cmoBusy || _cmjJob != null;
        if (_cmoCleanBtn != null) _cmoCleanBtn.Disabled = _world == null || _cmoBusy || _cmjJob != null;
        if (_cmoSelectAllBtn != null) _cmoSelectAllBtn.Disabled = _world == null || _cmoBusy || _cmjJob != null || _cmoRows.Count == 0;
        if (_cmoPreviewBtn != null) _cmoPreviewBtn.Disabled = _world == null || _cmoBusy || _cmjJob != null || CmoSelectedRow() == null;
        CmoUpdateDetail();
    }

    CmoSettings CmoReadSettings()
    {
        var ti = _cmoTexSize?.Selected ?? 0;
        var fi = _cmoTexFmt?.Selected ?? 1;
        return new CmoSettings
        {
            Simplify = _cmoSimplify?.ButtonPressed ?? true,
            Keep = Mathf.Clamp((float)(_cmoKeep?.Value ?? 75) / 100f, 0.05f, 1f),
            MaxTex = ti >= 0 && ti < CmoTexSizes.Length ? CmoTexSizes[ti] : 0,
            Format = fi >= 0 && fi < CmoFormats.Length ? CmoFormats[fi] : "Lossy WebP",
            Quality = Mathf.Clamp((float)(_cmoQuality?.Value ?? 85) / 100f, 0.1f, 1f),
            DropTangents = _cmoDropTan?.ButtonPressed ?? false,
            DropColors = _cmoDropCol?.ButtonPressed ?? false,
        };
    }

    void CmoTick()
    {
        if (_cmoWin == null || !GodotObject.IsInstanceValid(_cmoWin) || !_cmoWin.Visible || _cmoBusy || _cmjJob != null) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _cmoNext) return;
        _cmoNext = now + 1.5;
        CmoRefresh(false);
    }

    long CmoSignature()
    {
        long h = 17;
        h = h * 31 + _cmoSerial;
        h = h * 31 + _undoTop;
        h = h * 31 + instances.Count;
        h = h * 31 + _cmModels.Count;
        h = h * 31 + (_world?.maps?.Count ?? 0);
        h = h * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_world);
        h = h * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_world?.maps);
        return h;
    }

    void CmoRefresh(bool force)
    {
        if (_cmoTree == null || !GodotObject.IsInstanceValid(_cmoTree)) return;
        long sig = CmoSignature();
        if (!force && sig == _cmoSig) return;
        _cmoSig = sig;

        _cmoSync = true;
        try
        {
            var liveBy = instances
                .Where(i => InstAlive(i) && i.Node.IsInsideTree() && CmIsPath(InstPath(i)))
                .GroupBy(i => CmIdOf(InstPath(i)))
                .Where(g => !string.IsNullOrEmpty(g.Key))
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var entries = CmoMapEntries();
            var ids = new HashSet<string>(liveBy.Keys, StringComparer.Ordinal);
            foreach (var id in entries.Keys) ids.Add(id);

            _cmoRows.Clear();
            foreach (var id in ids)
            {
                entries.TryGetValue(id, out var e);
                _cmModels.TryGetValue(id, out var m);
                if (m == null && e == null) continue;
                liveBy.TryGetValue(id, out var mine);
                var row = new CmoRow
                {
                    Id = id,
                    Name = m?.Name ?? e?.Name ?? id,
                    Source = m?.Source ?? "",
                    Model = m,
                    Placements = mine?.Count ?? 0,
                    Tris = m?.Tris ?? e?.Tris ?? 0,
                    Textures = m?.Textures ?? e?.Textures ?? 0,
                    InMap = e != null,
                    External = e?.External ?? m?.External ?? false,
                    Missing = e?.Missing ?? false,
                    StoredBytes = e?.Packed ?? 0,
                    GlbBytes = m?.Glb?.Length ?? e?.Bytes ?? m?.ByteCount ?? 0,
                };
                _cmoRows.Add(row);
            }
            CmoSortRows();
            CmoUpdateTitles();
            CmoBuildTree();

            int liveModels = liveBy.Values.SelectMany(x => x).Count();
            long mapBytes = CmModelLayers(_world).Sum(x => (long)(x.data?.Length ?? 0));
            long modelBytes = _cmoRows.Sum(x => x.GlbBytes);
            int noPlace = _cmoRows.Count(x => x.Placements == 0);
            int missing = _cmoRows.Count(x => x.Missing);
            if (_world == null) _cmoInfo.Text = "No map open. Open a Rust map first.";
            else if (_cmoRows.Count == 0) _cmoInfo.Text = "This map has no imported 3D model data.";
            else _cmoInfo.Text = $"{_cmoRows.Count:N0} model(s), {liveModels:N0} placement(s); {modelBytes / 1024:N0} KB of GLB, {mapBytes / 1024:N0} KB stored in the map{(noPlace > 0 ? $"; {noPlace:N0} model(s) with no placement" : "")}{(missing > 0 ? $"; {missing:N0} with a missing file" : "")}. Clean removes the model files with no placement.";
        }
        finally { _cmoSync = false; }
    }

    void CmoSortRows()
    {
        _cmoRows.Sort((a, b) =>
        {
            int c = _cmoSortCol switch
            {
                1 => a.Placements.CompareTo(b.Placements),
                2 => a.Tris.CompareTo(b.Tris),
                3 => a.Textures.CompareTo(b.Textures),
                4 => a.StoredBytes.CompareTo(b.StoredBytes),
                _ => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
            };
            if (c == 0) c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            if (c == 0) c = string.Compare(a.Id, b.Id, StringComparison.Ordinal);
            return _cmoSortAsc ? c : -c;
        });
    }

    void CmoUpdateTitles()
    {
        if (_cmoTree == null) return;
        for (int c = 0; c < CmoTitles.Length; c++)
            _cmoTree.SetColumnTitle(c, CmoTitles[c] + (c == _cmoSortCol ? (_cmoSortAsc ? " ▲" : " ▼") : ""));
    }

    void CmoBuildTree()
    {
        if (_cmoTree == null) return;
        _cmoSync = true;
        try
        {
            _cmoTree.Clear();
            var root = _cmoTree.CreateItem();
            foreach (var (row, ix) in _cmoRows.Select((r, i) => (r, i)))
            {
                var it = _cmoTree.CreateItem(root);
                it.SetText(0, row.Name);
                it.SetText(1, row.Placements > 0 ? row.Placements.ToString("N0") : "—");
                it.SetText(2, row.Tris > 0 ? row.Tris.ToString("N0") : "?");
                it.SetText(3, row.Textures > 0 ? row.Textures.ToString("N0") : "0");
                it.SetText(4, !row.InMap ? (row.Placements > 0 ? "not saved yet" : "—") : row.External ? "external library" : row.Missing ? "missing" : $"{row.StoredBytes / 1024:N0} KB");
                it.SetMetadata(0, ix);
                it.SetTooltipText(0, CmoTooltip(row));
                for (int c = 1; c <= 4; c++) it.SetTooltipText(c, CmoTooltip(row));
                Color col = row.External ? new Color(1f, 0.78f, 0.35f) : row.Missing ? new Color(1f, 0.45f, 0.4f) : row.Placements == 0 ? new Color(0.66f, 0.7f, 0.78f) : new Color(0.55f, 0.9f, 0.65f);
                it.SetCustomColor(1, col);
                it.SetCustomColor(4, row.External ? col : new Color(0.78f, 0.84f, 0.92f));
            }
            var wanted = new HashSet<string>(_cmoSelIds, StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(_cmoSelId)) wanted.Add(_cmoSelId);
            if (wanted.Count == 0 && _cmoRows.Count > 0) wanted.Add(_cmoRows[0].Id);
            var primary = _cmoRows.FirstOrDefault(r => r.Id == _cmoSelId) ?? _cmoRows.FirstOrDefault(r => wanted.Contains(r.Id));
            _cmoSelId = primary?.Id;
            _cmoSelIds.Clear();
            TreeItem primaryItem = null;
            foreach (var it in _cmoTree.GetRoot().GetChildren())
            {
                int ix = it.GetMetadata(0).AsInt32();
                if (ix < 0 || ix >= _cmoRows.Count) continue;
                var id = _cmoRows[ix].Id;
                if (!wanted.Contains(id)) continue;
                _cmoSelIds.Add(id);
                for (int c = 0; c < CmoTitles.Length; c++) it.Select(c, true);
                if (id == _cmoSelId) primaryItem = it;
            }
            if (primaryItem != null) _cmoTree.ScrollToItem(primaryItem);
            CmoUpdateDetail();
        }
        finally { _cmoSync = false; }
    }

    static string CmoTooltip(CmoRow row) =>
        $"{row.Name}\nID: {row.Id}\n{row.Placements:N0} placement(s)\n{row.Tris:N0} triangles, {row.Textures} texture(s)\nGLB: {(row.GlbBytes > 0 ? $"{row.GlbBytes / 1024:N0} KB" : "unknown")}\n" +
        (row.InMap ? row.External ? "External library file; the map stores only the manifest." : row.Missing ? "The model file is missing." : $"In the map: {row.StoredBytes / 1024:N0} KB packed." : "Not in the map yet.") +
        (string.IsNullOrEmpty(row.Source) ? "" : $"\nFrom: {row.Source}");

    static bool CmoCanOptimize(CmoRow row) =>
        row != null && row.Model != null && !row.External && !row.Missing && row.Placements > 0;

    List<CmoRow> CmoSelectedRows()
    {
        var rows = new List<CmoRow>();
        if (_cmoTree == null || !GodotObject.IsInstanceValid(_cmoTree)) return rows;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var it = _cmoTree.GetNextSelected(null); it != null; it = _cmoTree.GetNextSelected(it))
        {
            int ix = it.GetMetadata(0).AsInt32();
            if (ix < 0 || ix >= _cmoRows.Count) continue;
            var row = _cmoRows[ix];
            if (seen.Add(row.Id)) rows.Add(row);
        }
        return rows;
    }

    void CmoSelectSignal(TreeItem clicked, long col, bool selected)
    {
        if (_cmoSync) return;
        // A plain click only moves the focus cursor. Ctrl / Shift clicks are the only ones
        // that may remove a whole row, so clear every column of that row before Godot
        // finishes its per-cell deselect loop.
        if (!selected && clicked != null && (Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Meta) || Input.IsKeyPressed(Key.Shift)))
            CmoRowDeselect(clicked);
        CmoSelectionDirty();
    }

    void CmoRowDeselect(TreeItem it)
    {
        if (it == null) return;
        _cmoSync = true;
        try
        {
            for (int c = 0; c < CmoTitles.Length; c++) it.Deselect(c);
        }
        finally { _cmoSync = false; }
    }

    void CmoSelectionDirty()
    {
        if (_cmoSync || _cmoSelPend) return;
        if (_cmoTree == null || !GodotObject.IsInstanceValid(_cmoTree)) return;
        _cmoSelPend = true;
        Callable.From(CmoSelectionApplyDeferred).CallDeferred();
    }

    void CmoSelectionApplyDeferred()
    {
        _cmoSelPend = false;
        if (_cmoTree == null || !GodotObject.IsInstanceValid(_cmoTree) || _cmoSync) return;
        var items = new List<TreeItem>();
        for (var it = _cmoTree.GetNextSelected(null); it != null; it = _cmoTree.GetNextSelected(it)) items.Add(it);
        _cmoSync = true;
        try
        {
            foreach (var it in items)
                for (int c = 0; c < CmoTitles.Length; c++)
                    if (it.IsSelectable(c) && !it.IsSelected(c)) it.Select(c, true);
        }
        finally { _cmoSync = false; }

        _cmoSelIds.Clear();
        foreach (var it in items)
        {
            int ix = it.GetMetadata(0).AsInt32();
            if (ix >= 0 && ix < _cmoRows.Count) _cmoSelIds.Add(_cmoRows[ix].Id);
        }
        int focused = _cmoTree.GetSelected()?.GetMetadata(0).AsInt32() ?? -1;
        if (focused >= 0 && focused < _cmoRows.Count && _cmoSelIds.Contains(_cmoRows[focused].Id)) _cmoSelId = _cmoRows[focused].Id;
        else if (_cmoSelId == null || !_cmoSelIds.Contains(_cmoSelId)) _cmoSelId = _cmoRows.FirstOrDefault(r => _cmoSelIds.Contains(r.Id))?.Id;
        CmoUpdateDetail();
    }

    void CmoSelectionCleared()
    {
        if (_cmoSync) return;
        _cmoSelIds.Clear();
        _cmoSelId = null;
        CmoUpdateDetail();
    }

    void CmoSelectAll()
    {
        if (_cmoTree == null || _cmoBusy || _cmjJob != null) return;
        _cmoSync = true;
        try
        {
            var root = _cmoTree.GetRoot();
            if (root != null) foreach (var it in root.GetChildren()) for (int c = 0; c < CmoTitles.Length; c++) it.Select(c, true);
        }
        finally { _cmoSync = false; }
        _cmoSelIds.Clear();
        foreach (var row in _cmoRows) _cmoSelIds.Add(row.Id);
        _cmoSelId = _cmoRows.FirstOrDefault()?.Id;
        CmoUpdateDetail();
    }

    CmoRow CmoSelectedRow() => _cmoRows.FirstOrDefault(r => r.Id == _cmoSelId);

    void CmoUpdateDetail()
    {
        var rows = CmoSelectedRows();
        if (_cmoSelectAllBtn != null) _cmoSelectAllBtn.Disabled = _world == null || _cmoBusy || _cmjJob != null || _cmoRows.Count == 0;
        if (_cmoDetail == null) return;
        if (rows.Count == 0)
        {
            _cmoDetail.Text = "Select one or more models to see details and optimize them.";
            if (_cmoRunBtn != null) { _cmoRunBtn.Disabled = true; _cmoRunBtn.TooltipText = "Select a placed model first."; }
            if (_cmoPreviewBtn != null) { _cmoPreviewBtn.Disabled = true; _cmoPreviewBtn.TooltipText = "Select one model to preview it."; }
            return;
        }
        bool busy = _world == null || _cmoBusy || _cmjJob != null;
        var row = CmoSelectedRow() ?? rows[0];
        if (rows.Count > 1)
        {
            int valid = rows.Count(CmoCanOptimize);
            long placements = rows.Sum(x => (long)x.Placements);
            long tris = rows.Sum(x => (long)x.Tris);
            long textures = rows.Sum(x => (long)x.Textures);
            long glb = rows.Sum(x => x.GlbBytes);
            var sb = new System.Text.StringBuilder();
            sb.Append(rows.Count.ToString("N0")).Append(" models selected  ·  ").Append(placements.ToString("N0")).Append(" placement(s)  ·  ")
              .Append(tris.ToString("N0")).Append(" triangles  ·  ").Append(textures.ToString("N0")).Append(" texture(s)  ·  ")
              .Append((glb / 1024.0).ToString("0.#")).Append(" KB of GLB\n");
            sb.Append(valid.ToString("N0")).Append(valid == 1 ? " model can be optimized" : " models can be optimized").Append(" with the settings above.");
            int skipped = rows.Count - valid;
            if (skipped > 0) sb.Append(" ").Append(skipped.ToString("N0")).Append(" will be skipped (external, missing, unreadable or unused).");
            _cmoDetail.Text = sb.ToString();
            bool canBatch = !busy && valid > 0;
            if (_cmoRunBtn != null)
            {
                _cmoRunBtn.Disabled = !canBatch;
                _cmoRunBtn.TooltipText = canBatch ? $"Rebuild {valid:N0} selected model(s) with the settings above. Placements keep their position, rotation and scale." : "No selected model can be optimized.";
            }
            if (_cmoPreviewBtn != null)
            {
                _cmoPreviewBtn.Disabled = true;
                _cmoPreviewBtn.TooltipText = "Preview shows one model at a time. Select a single model to preview it.";
            }
            return;
        }
        var m = row.Model;
        var det = new System.Text.StringBuilder();
        det.Append(row.Name).Append("  ·  ").Append(row.Placements).Append(" placement(s)  ·  ").Append(row.Tris.ToString("N0")).Append(" triangles  ·  ").Append(row.Textures).Append(" texture(s)\n");
        if (m != null)
        {
            var s = m.Box.Size;
            det.Append("Size ").Append(s.X.ToString("0.##")).Append(" × ").Append(s.Y.ToString("0.##")).Append(" × ").Append(s.Z.ToString("0.##")).Append(" m  ·  GLB ").Append((row.GlbBytes / 1024.0).ToString("0.#")).Append(" KB\n");
        }
        if (!string.IsNullOrEmpty(row.Source)) det.Append("From ").Append(row.Source).Append('\n');
        if (row.External) det.Append("External library model: its GLB is outside the map, so optimizing it here is not available.");
        else if (row.Missing) det.Append("The GLB is missing, so this model cannot be optimized.");
        else if (row.Model == null) det.Append("This model could not be read, so it cannot be optimized.");
        else if (row.Placements == 0) det.Append("No placement uses this model. Clean Map Data removes it.");
        else if (!row.InMap) det.Append("This model is new in this session; save the map to store it.");
        else det.Append("In the map: ").Append((row.StoredBytes / 1024.0).ToString("0.#")).Append(" KB packed. Optimizing creates a smaller new model; the old one stays until Clean Map Data or Save.");
        _cmoDetail.Text = det.ToString();
        bool can = !busy && CmoCanOptimize(row);
        if (_cmoRunBtn != null)
        {
            _cmoRunBtn.Disabled = !can;
            _cmoRunBtn.TooltipText = row.External ? "External library models are outside the map and cannot be optimized here."
                : row.Missing ? "The model file is missing."
                : row.Model == null ? "This model could not be read."
                : row.Placements == 0 ? "Nothing uses this model; Clean Map Data removes it."
                : "Rebuild the selected model with the settings above.";
        }
        if (_cmoPreviewBtn != null)
        {
            _cmoPreviewBtn.Disabled = !can;
            _cmoPreviewBtn.TooltipText = _cmoRunBtn?.TooltipText ?? "Preview the optimized model before changing the map.";
        }
    }

    Dictionary<string, CmoMapEntry> CmoMapEntries()
    {
        var map = new Dictionary<string, CmoMapEntry>(StringComparer.Ordinal);
        var layers = CmModelLayers(_world);
        if (layers.Count == 0) return map;
        try
        {
            using var zip = CmOpenModelZip(layers);
            var mf = zip.GetEntry("manifest.json");
            if (mf == null) return map;
            var man = JsonNode.Parse(new StreamReader(mf.Open()).ReadToEnd());
            var extRoot = (string)man[CmExternalRootKey] ?? "";
            if (!string.IsNullOrEmpty(extRoot) && !System.IO.Path.IsPathRooted(extRoot) && !string.IsNullOrEmpty(MapFile))
            {
                var dir = System.IO.Path.GetDirectoryName(MapFile);
                if (!string.IsNullOrEmpty(dir)) extRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, extRoot));
            }
            foreach (var mj in man["models"]?.AsArray() ?? new JsonArray())
            {
                string id = (string)mj["id"];
                if (string.IsNullOrEmpty(id)) continue;
                string file = (string)mj["file"] ?? $"models/{id}.glb";
                var ze = zip.GetEntry(file);
                long bytes = 0, packed = 0; bool external = false, missing = false;
                if (ze != null) { bytes = ze.Length; packed = ze.CompressedLength; }
                else if (!string.IsNullOrEmpty(extRoot))
                {
                    var fp = System.IO.Path.Combine(extRoot, file.Replace('/', System.IO.Path.DirectorySeparatorChar));
                    if (File.Exists(fp)) { bytes = new FileInfo(fp).Length; external = true; }
                    else { missing = true; bytes = mj["bytes"] is JsonValue jv && jv.TryGetValue<long>(out var n) ? n : 0; }
                }
                else { missing = true; bytes = mj["bytes"] is JsonValue jv && jv.TryGetValue<long>(out var n) ? n : 0; }
                map[id] = new CmoMapEntry
                {
                    Name = (string)mj["name"] ?? id, File = file, Bytes = bytes, Packed = packed,
                    Tris = (int?)mj["triangles"] ?? 0, Textures = (int?)mj["textures"] ?? 0,
                    External = external, Missing = missing,
                };
            }
        }
        catch (Exception ex) { GD.Print($"[models] optimizer cannot read the model manifest: {ex.Message}"); }
        return map;
    }

    void CmoCleanAsk()
    {
        if (CoopViewOnly) { Notify("Clean Map Data changes the map: you are view-only.", LogWarn); return; }
        if (_world == null) { _cmoStatus.Text = "Open a Rust map first."; return; }
        if (_cmjJob != null || _cmoBusy) return;
        var layers = (_world?.maps ?? new List<MapData>()).Where(CmoIsModelLayer).ToList();
        int live = instances.Count(i => InstAlive(i) && i.Node.IsInsideTree() && CmIsPath(InstPath(i)));
        if (layers.Count == 0 && live == 0) { _cmoStatus.Text = "Nothing to clean: this map has no 3D model data."; return; }
        if (_cmoConfirm == null)
        {
            _cmoConfirm = new ConfirmationDialog { Title = "Clean 3D model data", OkButtonText = "Clean" };
            _cmoConfirm.Confirmed += CmoClean;
            AddChild(_cmoConfirm);
        }
        var entries = CmoMapEntries();
        var used = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && CmIsPath(InstPath(i))).Select(i => CmIdOf(InstPath(i))).Where(x => x != null).ToHashSet(StringComparer.Ordinal);
        int unused = entries.Keys.Count(id => !used.Contains(id));
        long unusedBytes = entries.Where(kv => !used.Contains(kv.Key)).Sum(kv => kv.Value.Packed);
        _cmoConfirm.DialogText = unused > 0
            ? $"Remove {unused:N0} model(s) that no placement uses (about {unusedBytes / 1024:N0} KB packed)?\n\nEvery model a placement uses stays, and the model layers are folded into one entry. Unreadable model data kept from earlier saves is dropped too. The map is not saved until you save it; Ctrl+Z restores the data."
            : "Fold the model data into one entry and drop any unreadable data kept from earlier saves?\n\nEvery model a placement uses stays. The map is not saved until you save it; Ctrl+Z restores the data.";
        _cmoConfirm.PopupCentered();
    }

    async void CmoClean()
    {
        if (_world == null || _cmoBusy || _cmjJob != null) return;
        if (CoopViewOnly) { Notify("Clean Map Data changes the map: you are view-only.", LogWarn); return; }
        var before = new List<MapData>(_world.maps ?? new List<MapData>());
        var layers = before.Where(CmoIsModelLayer).ToList();
        var live = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && CmIsPath(InstPath(i))).ToList();
        if (layers.Count == 0 && live.Count == 0) { _cmoStatus.Text = "Nothing to clean."; return; }
        var (used, inst) = CmPackCollect(live);
        var job = CmJobBegin("Cleaning 3D model data");
        _cmoBusy = true;
        CmoUpdateSettingsUi();
        string info = null;
        byte[] data = null;
        bool cancelled = false;
        try
        {
            data = await Task.Run(() =>
            {
                CmoHydrate(used, layers, job);
                if (used.Count == 0) return null;
                return CmPackUsed(used, inst, out info, job);
            });
        }
        catch (Exception ex)
        {
            cancelled = job.Cts.IsCancellationRequested;
            if (!cancelled) { info = ex is AggregateException a ? a.InnerException?.Message ?? a.Message : ex.Message; GD.Print($"[models] clean failed: {ex}"); }
        }
        CmJobEnd(job, false);
        _cmoBusy = false;
        if (cancelled) { _cmoStatus.Text = "Cleaning cancelled."; Notify("Cancelled cleaning the 3D model data.", LogInfo); CmoRefresh(true); return; }
        if (data == null && info != null) { _cmoStatus.Text = "Could not clean: " + info; Notify("Clean 3D model data failed: " + info, LogWarn); CmoRefresh(true); return; }
        var after = before.Where(m => !CmoIsModelLayer(m)).ToList();
        if (data != null) after.Add(new MapData { name = CmBlobName, data = data });
        long beforeBytes = layers.Sum(m => (long)(m.data?.Length ?? 0));
        long afterBytes = data?.Length ?? 0;
        byte[] keptBefore = _cmKept, keptAfter = null;
        bool same = data == null ? layers.Count == 0 : layers.Count == 1 && layers[0].name == CmBlobName && layers[0].data != null && layers[0].data.AsSpan().SequenceEqual(data);
        if (same && keptBefore == null)
        {
            _cmoStatus.Text = "The model data is already clean: no unused model files and no unreadable data.";
            CmoRefresh(true);
            return;
        }
        var op = new CmoCleanOp(this, before, after, keptBefore, keptAfter);
        op.DoRedo();
        Push(op);
        CmoRefresh(true);
        _cmoStatus.Text = $"Cleaned the 3D model data: {beforeBytes / 1024:N0} KB → {afterBytes / 1024:N0} KB. Save the map to write it. Ctrl+Z undoes.";
        Notify($"Cleaned 3D model data: {beforeBytes / 1024:N0} KB → {afterBytes / 1024:N0} KB.", LogNotice);
    }

    static bool CmoIsModelLayer(MapData m) =>
        m?.name == CmBlobName || m?.name == CmKeptName || (m?.name != null && m.name.StartsWith(CmPartPrefix, StringComparison.OrdinalIgnoreCase));

    void CmoHydrate(List<CmModel> used, List<MapData> layers, CmJob job)
    {
        if (used.Count == 0) return;
        bool externalMode = !string.IsNullOrEmpty(_cmExternalRoot) && used.All(m => m.External);
        if (externalMode) return;
        if (used.All(m => m.Glb != null)) return;
        Dictionary<string, string> files = null;
        string extRoot = _cmExternalRoot ?? "";
        {
            if (layers.Count > 0)
            {
                using var zip = CmOpenModelZip(layers);
                var mf = zip.GetEntry("manifest.json");
                if (mf != null)
                {
                    var man = JsonNode.Parse(new StreamReader(mf.Open()).ReadToEnd());
                    var er = (string)man[CmExternalRootKey] ?? "";
                    if (!string.IsNullOrEmpty(er))
                    {
                        if (!System.IO.Path.IsPathRooted(er) && !string.IsNullOrEmpty(MapFile))
                        {
                            var dir = System.IO.Path.GetDirectoryName(MapFile);
                            if (!string.IsNullOrEmpty(dir)) er = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, er));
                        }
                        extRoot = er;
                    }
                    files = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var mj in man["models"]?.AsArray() ?? new JsonArray())
                    {
                        string id = (string)mj["id"];
                        if (!string.IsNullOrEmpty(id)) files[id] = (string)mj["file"] ?? $"models/{id}.glb";
                    }
                }
                int n = used.Count, done = 0;
                foreach (var m in used)
                {
                    job?.Report(0.04f + 0.06f * done / n, $"Reading the model files: {done + 1} of {n}");
                    if (m.Glb != null) { done++; continue; }
                    if (m.External && !string.IsNullOrEmpty(extRoot) && !string.IsNullOrEmpty(m.ExternalFile))
                    {
                        var ext = System.IO.Path.Combine(extRoot, m.ExternalFile.Replace('/', System.IO.Path.DirectorySeparatorChar));
                        if (File.Exists(ext)) m.Glb = File.ReadAllBytes(ext);
                    }
                    else if (files != null && files.TryGetValue(m.Id, out var file))
                    {
                        var ze = zip.GetEntry(file);
                        if (ze != null)
                        {
                            using var ms = new MemoryStream();
                            using (var s = ze.Open()) s.CopyTo(ms);
                            m.Glb = ms.ToArray();
                        }
                    }
                    if (m.Glb == null)
                    {
                        var cache = System.IO.Path.Combine(CmDir, m.Id + ".glb");
                        if (File.Exists(cache)) m.Glb = File.ReadAllBytes(cache);
                    }
                    if (m.Glb != null) m.ByteCount = m.Glb.Length;
                    done++;
                }
            }
            else
            {
                foreach (var m in used)
                {
                    if (m.Glb == null) CmEnsureGlb(m);
                    if (m.Glb == null && m.External && !string.IsNullOrEmpty(extRoot) && !string.IsNullOrEmpty(m.ExternalFile))
                    {
                        var ext = System.IO.Path.Combine(extRoot, m.ExternalFile.Replace('/', System.IO.Path.DirectorySeparatorChar));
                        if (File.Exists(ext)) m.Glb = File.ReadAllBytes(ext);
                    }
                }
            }
            job?.Check();
        }
    }

    void CmoPreview()
    {
        if (_cmjJob != null || _cmoBusy) { Notify("Another model is still being processed. Wait for it or cancel it first.", LogWarn); return; }
        var row = CmoSelectedRow();
        if (row == null) { _cmoStatus.Text = "Select a model first."; return; }
        if (row.Model == null) { _cmoStatus.Text = "This model could not be read."; return; }
        if (row.External) { _cmoStatus.Text = "External library models are not stored in the map and cannot be optimized here."; return; }
        if (row.Missing) { _cmoStatus.Text = "The model file is missing."; return; }
        if (row.Placements == 0) { _cmoStatus.Text = "Nothing uses this model. Clean Map Data removes it."; return; }
        var settings = CmoReadSettings();
        var job = CmJobBegin("Previewing " + row.Name);
        CmoPreviewAsync(row, settings, job);
    }

    async void CmoPreviewAsync(CmoRow row, CmoSettings settings, CmJob job)
    {
        _cmoBusy = true;
        CmoUpdateSettingsUi();
        var old = row.Model;
        CmoPrepared prep = null;
        byte[] source = null;
        Node3D built = null;
        string error = null;
        bool cancelled = false;
        try
        {
            source = old.Glb;
            if (source == null) source = await Task.Run(() => CmoReadModelGlb(row, job));
            if (source == null) throw new Exception("the GLB could not be found in the map or the model library");
            job.Report(0.01f, "Reading the model");
            var glb = source;
            prep = await Task.Run(() => CmoOptimizePipeline(glb, old.Name, settings, job));
            job.Report(0.9f, "Building the preview");
            var builder = new CmBuilder(prep.Raw.Surfs, old.Name, CmMaterialMaker(prep.Raw));
            built = builder.Root;
            ulong t0 = Time.GetTicksMsec();
            while (builder.Step())
            {
                job.Check();
                if (Time.GetTicksMsec() - t0 >= 12) { await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); t0 = Time.GetTicksMsec(); }
            }
            CmoShowPreview(row, prep, source, built, settings);
            built = null;
        }
        catch (Exception ex)
        {
            cancelled = job.Cts.IsCancellationRequested;
            if (!cancelled) { error = ex is AggregateException a ? a.InnerException?.Message ?? a.Message : ex.Message; GD.Print($"[models] preview {old?.Name}: {ex}"); }
        }
        if (built != null && GodotObject.IsInstanceValid(built)) built.QueueFree();
        CmJobEnd(job, source != null && source.Length > 64L << 20);
        _cmoBusy = false;
        if (cancelled) { _cmoStatus.Text = "Preview cancelled."; Notify($"Cancelled previewing {old?.Name}.", LogInfo); }
        else if (error != null) { _cmoStatus.Text = "Could not preview: " + error; Notify($"Could not preview {old?.Name}: {error}", LogWarn); }
        else _cmoStatus.Text = $"Previewed {old.Name}. The map is unchanged until you apply it.";
        CmoUpdateSettingsUi();
    }

    void CmoShowPreview(CmoRow row, CmoPrepared prep, byte[] source, Node3D built, CmoSettings settings)
    {
        if (_cmoPrevWin == null) BuildCmPreviewWindow();
        Node3D original = null;
        try { original = row.Model?.Template != null ? (Node3D)row.Model.Template.Duplicate() : null; }
        catch (Exception ex) { GD.Print($"[models] preview original: {ex.Message}"); }
        BreakPreviewFill(_cmoPrevVpOld, _cmoPrevRootOld, _cmoPrevCamOld, () => original);
        BreakPreviewFill(_cmoPrevVpNew, _cmoPrevRootNew, _cmoPrevCamNew, () => built);

        long oldPacked = row.StoredBytes;
        long newPacked = prep.Deflated?.Length ?? prep.Glb.Length;
        long oldGlb = source.Length;
        double pct = oldGlb > 0 ? (1.0 - prep.Glb.Length / (double)oldGlb) * 100.0 : 0;
        string glbChange = oldGlb == prep.Glb.Length ? "same" : pct >= 0 ? $"{pct:0}% smaller" : $"{(-pct):0}% larger";
        long saved = oldPacked - newPacked;
        double savedPct = oldPacked > 0 ? saved * 100.0 / oldPacked : 0;
        string fileSize = oldPacked <= 0
            ? $"File size after Save: {UndoFmtBytes(newPacked)} packed (this model is not in the map yet)"
            : saved > 0
                ? $"File size savings after Save: {UndoFmtBytes(saved)} ({savedPct:0}% smaller), {UndoFmtBytes(oldPacked)} → {UndoFmtBytes(newPacked)} packed"
                : saved < 0
                    ? $"File size after Save: {UndoFmtBytes(oldPacked)} → {UndoFmtBytes(newPacked)} packed (adds {UndoFmtBytes(-saved)}, {-savedPct:0}% larger)"
                    : $"File size after Save: unchanged at {UndoFmtBytes(newPacked)} packed";
        _cmoPrevInfo.Text = $"{row.Name}: original on the left, optimized result on the right. Preview only — the map is not changed until you apply it.";
        _cmoPrevStats.Text = $"{fileSize}\n" +
                             $"GLB {oldGlb / 1024:N0} KB → {prep.Glb.Length / 1024:N0} KB ({glbChange})  ·  Triangles {row.Tris:N0} → {prep.Tris:N0}  ·  Textures {row.Textures} → {prep.Textures}";
        _cmoPrevRow = row;
        _cmoPrevPrepared = prep;
        _cmoPrevSource = source;
        _cmoPrevSettings = settings;
        if (_cmoPrevApplyBtn != null)
        {
            _cmoPrevApplyBtn.Disabled = CoopViewOnly || prep.Id == row.Model?.Id;
            _cmoPrevApplyBtn.TooltipText = _cmoPrevApplyBtn.Disabled
                ? (CoopViewOnly ? "View-only session: applying changes is disabled." : "These settings produce the same model: nothing to apply.")
                : "Use this previewed model and repoint its placements. Undo restores the original.";
        }
        _cmoPrevWin.Visible = true;
        _cmoPrevWin.MoveToFront();
    }

    void CmoPreviewApply()
    {
        if (_cmoPrevRow == null || _cmoPrevPrepared == null || _cmoPrevSource == null) return;
        if (_cmjJob != null || _cmoBusy) { Notify("Another model is still being processed. Wait for it or cancel it first.", LogWarn); return; }
        if (CoopViewOnly) { Notify("Applying an optimized model changes the map: you are view-only.", LogWarn); return; }
        var row = _cmoPrevRow; var prep = _cmoPrevPrepared; var source = _cmoPrevSource; var settings = _cmoPrevSettings ?? CmoReadSettings();
        _cmoPrevWin.Visible = false;
        var job = CmJobBegin("Optimizing " + row.Name);
        _ = CmoOptimizeAsync(row, settings, job, prep, source);
    }

    void BuildCmPreviewWindow()
    {
        _cmoPrevWin = new PanelContainer { Name = "ModelOptimizePreview", Position = new Vector2(140, 150), CustomMinimumSize = new Vector2(760, 0), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        _cmoPrevWin.AddChild(vb);
        _cmoPrevInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(740, 0) };
        vb.AddChild(_cmoPrevInfo);
        _cmoPrevStats = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(740, 0), Modulate = new Color(0.82f, 0.9f, 1f) };
        _cmoPrevStats.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_cmoPrevStats);
        var pv = new HBoxContainer(); pv.AddThemeConstantOverride("separation", 10);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        (_cmoPrevVpOld, _cmoPrevRootOld, _cmoPrevCamOld) = BreakMakeVp();
        (_cmoPrevVpNew, _cmoPrevRootNew, _cmoPrevCamNew) = BreakMakeVp();
        _uiLayer.AddChild(_cmoPrevVpOld);
        _uiLayer.AddChild(_cmoPrevVpNew);
        TextureRect Pane(string title, SubViewport vp)
        {
            var box = new VBoxContainer();
            box.AddChild(new Label { Text = title });
            var tr = new TextureRect { CustomMinimumSize = new Vector2(360, 260), StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, Texture = vp.GetTexture() };
            box.AddChild(tr); pv.AddChild(box);
            return tr;
        }
        Pane("Original", _cmoPrevVpOld);
        Pane("Optimized preview", _cmoPrevVpNew);
        vb.AddChild(pv);
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 8);
        _cmoPrevApplyBtn = new Button { Text = "Apply Optimized", FocusMode = Control.FocusModeEnum.None };
        _cmoPrevApplyBtn.Pressed += CmoPreviewApply;
        row.AddChild(_cmoPrevApplyBtn);
        var close = new Button { Text = "Close", FocusMode = Control.FocusModeEnum.None };
        close.Pressed += () => _cmoPrevWin.Visible = false;
        row.AddChild(close);
        vb.AddChild(row);
        _uiLayer.AddChild(_cmoPrevWin);
        MakeFloating(_cmoPrevWin, "Optimize 3D Model Data — Preview", 780, 0);
        _cmoPrevWin.VisibilityChanged += () => { if (!_cmoPrevWin.Visible) CmoPreviewRelease(); };
    }

    void CmoPreviewRelease()
    {
        CmoClearPreviewRoot(_cmoPrevRootOld);
        CmoClearPreviewRoot(_cmoPrevRootNew);
        _cmoPrevRow = null; _cmoPrevPrepared = null; _cmoPrevSource = null; _cmoPrevSettings = null;
        if (_cmoPrevApplyBtn != null) _cmoPrevApplyBtn.Disabled = true;
    }

    static void CmoClearPreviewRoot(Node3D root)
    {
        if (root == null || !GodotObject.IsInstanceValid(root)) return;
        foreach (var c in root.GetChildren()) { root.RemoveChild(c); c.QueueFree(); }
    }

    void CmoRun()
    {
        if (_cmjJob != null || _cmoBusy) { Notify("Another model is still being processed. Wait for it or cancel it first.", LogWarn); return; }
        if (CoopViewOnly) { Notify("Optimizing model data changes the map: you are view-only.", LogWarn); return; }
        var rows = CmoSelectedRows().Where(CmoCanOptimize).ToList();
        if (rows.Count == 0) { _cmoStatus.Text = "Select one or more placed models that can be optimized first."; return; }
        var settings = CmoReadSettings();
        if (rows.Count == 1)
        {
            var job = CmJobBegin("Optimizing " + rows[0].Name);
            _ = CmoOptimizeAsync(rows[0], settings, job);
            return;
        }
        CmoRunBatch(rows, settings);
    }

    async void CmoRunBatch(List<CmoRow> rows, CmoSettings settings)
    {
        _cmoBusy = true;
        CmoUpdateSettingsUi();
        var ops = new List<CmoOptimizeOp>();
        var newIds = new List<string>();
        int failed = 0, unchanged = 0, done = 0;
        long before = 0, after = 0;
        bool cancelled = false;
        string lastError = null;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var job = CmJobBegin($"Optimizing {row.Name} ({i + 1}/{rows.Count})");
            var res = await CmoOptimizeCoreAsync(row, settings, job);
            CmJobEnd(job, res.Big);
            if (res.Cancelled) { cancelled = true; break; }
            if (res.Error != null) { failed++; lastError = res.Error; continue; }
            if (res.Op == null) { unchanged++; continue; }
            ops.Add(res.Op);
            done++;
            before += res.BeforeBytes; after += res.AfterBytes;
            if (!string.IsNullOrEmpty(res.Made?.Id)) newIds.Add(res.Made.Id);
        }
        _cmoBusy = false;
        if (ops.Count > 0)
        {
            Push(ops.Count == 1 ? ops[0] : new CmoBatchOptimizeOp(this, ops));
            _cmoSelIds.Clear();
            foreach (var id in newIds) _cmoSelIds.Add(id);
            _cmoSelId = newIds.FirstOrDefault();
            RebuildPrefabTree(_search?.Text ?? "");
        }
        CmoRefresh(true);
        string saving = before > 0 && after > 0 ? $"{UndoFmtBytes(before)} → {UndoFmtBytes(after)} ({(1.0 - after / (double)before) * 100:0}% smaller)" : "";
        if (cancelled)
        {
            _cmoStatus.Text = $"Optimizing cancelled after {done} of {rows.Count} model(s).";
            Notify($"Cancelled the model batch after {done} of {rows.Count} model(s).", LogInfo);
        }
        else if (ops.Count == 0)
        {
            _cmoStatus.Text = lastError != null ? "Could not optimize: " + lastError : "These settings produce the same models: nothing to change.";
            if (lastError != null) Notify("Could not optimize the model batch: " + lastError, LogWarn);
        }
        else
        {
            string extra = failed > 0 ? $"; {failed} failed" : unchanged > 0 ? $"; {unchanged} unchanged" : "";
            _cmoStatus.Text = $"Optimized {done} model(s): {saving}{extra}. Save the map to store them.";
            Notify($"Optimized {done} model(s): {saving}{extra}. Use Clean Map Data to drop the old copies.", failed > 0 ? LogWarn : LogNotice);
        }
        CmoUpdateSettingsUi();
    }

    async Task CmoOptimizeAsync(CmoRow row, CmoSettings settings, CmJob job, CmoPrepared prepared = null, byte[] preparedSource = null)
    {
        _cmoBusy = true;
        CmoUpdateSettingsUi();
        var res = await CmoOptimizeCoreAsync(row, settings, job, prepared, preparedSource);
        CmJobEnd(job, res.Big);
        _cmoBusy = false;
        if (res.Cancelled) { _cmoStatus.Text = "Optimizing cancelled."; Notify($"Cancelled optimizing {row?.Name}.", LogInfo); }
        else if (res.Error != null) { _cmoStatus.Text = "Could not optimize: " + res.Error; Notify($"Could not optimize {row?.Name}: {res.Error}", LogWarn); }
        else if (res.Op == null) { _cmoStatus.Text = "These settings produce the same model: nothing to change."; }
        else
        {
            Push(res.Op);
            _cmoSelIds.Clear(); _cmoSelIds.Add(res.Made.Id); _cmoSelId = res.Made.Id;
            RebuildPrefabTree(_search?.Text ?? "");
            long beforeKb = res.BeforeBytes / 1024, afterKb = res.AfterBytes / 1024;
            string saving = res.AfterBytes < res.BeforeBytes ? $"{beforeKb:N0} KB → {afterKb:N0} KB ({(1.0 - res.AfterBytes / (double)res.BeforeBytes) * 100:0}% smaller)" : $"{beforeKb:N0} KB → {afterKb:N0} KB (not smaller)";
            _cmoStatus.Text = $"Optimized {res.Made.Name}: {saving}, {res.Made.Tris:N0} triangles, {res.Made.Textures} texture(s), {res.Targets:N0} placement(s). Save the map to store it.";
            Notify($"Optimized {res.Made.Name}: {saving}. Use Clean Map Data to drop the old copy.", res.AfterBytes < res.BeforeBytes ? LogNotice : LogWarn);
        }
        CmoUpdateSettingsUi();
        CmoRefresh(true);
    }

    async Task<CmoRunResult> CmoOptimizeCoreAsync(CmoRow row, CmoSettings settings, CmJob job, CmoPrepared prepared = null, byte[] preparedSource = null)
    {
        var res = new CmoRunResult();
        var old = row?.Model;
        if (old == null) { res.Error = "the model could not be read"; return res; }
        CmoPrepared prep = null;
        CmModel made = null;
        Node3D root = null;
        byte[] source = preparedSource;
        try
        {
            if (source == null) source = old.Glb;
            if (source == null) source = await Task.Run(() => CmoReadModelGlb(row, job));
            if (source == null) throw new Exception("the GLB could not be found in the map or the model library");
            job.Report(0.01f, "Reading the model");
            var glb = source;
            prep = prepared ?? await Task.Run(() => CmoOptimizePipeline(glb, old.Name, settings, job));
            res.BeforeBytes = source.Length; res.AfterBytes = prep.Glb.Length;
            if (prep.Id == old.Id) { res.Same = true; return res; }
            var targets = instances.Where(i => InstAlive(i) && CmIdOf(InstPath(i)) == old.Id).ToList();
            if (targets.Count == 0) throw new Exception("no placement uses this model any more");
            if (_cmModels.TryGetValue(prep.Id, out var existing)) made = existing;
            else
            {
                job.Report(0.9f, "Preparing the model for the view");
                var builder = new CmBuilder(prep.Raw.Surfs, old.Name, CmMaterialMaker(prep.Raw));
                root = builder.Root;
                ulong t0 = Time.GetTicksMsec();
                while (builder.Step())
                {
                    job.Check();
                    if (Time.GetTicksMsec() - t0 >= 12) { await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); t0 = Time.GetTicksMsec(); }
                }
                made = CmAdd(prep.Glb, root, old.Name, old.Source, false, prep.Id,
                    sourceAsset: old.SourceAsset, category: old.Category);
                made.Deflated = prep.Deflated; made.Crc = prep.Crc;
                made.ByteCount = prep.Glb.Length;
                made.Tris = prep.Tris; made.Box = prep.Box; made.Textures = prep.Textures;
                root = null;
            }
            if (made.Template == null) throw new Exception("the optimized model has no scene");
            var paths = targets.Select(ins => (ins, ins.NewPath, ins.IsNew)).ToList();
            var op = new CmoOptimizeOp(this, old, made, paths);
            op.DoRedo(false);
            res.Op = op; res.Made = made; res.Targets = targets.Count;
        }
        catch (Exception ex)
        {
            res.Cancelled = job.Cts.IsCancellationRequested;
            if (!res.Cancelled) { res.Error = ex is AggregateException a ? a.InnerException?.Message ?? a.Message : ex.Message; GD.Print($"[models] optimize {old?.Name}: {ex}"); }
        }
        if (root != null && GodotObject.IsInstanceValid(root)) root.QueueFree();
        res.Big = source != null && source.Length > 64L << 20;
        return res;
    }

    byte[] CmoReadModelGlb(CmoRow row, CmJob job)
    {
        if (row.Model?.Glb != null) return row.Model.Glb;
        if (row.External)
        {
            if (!string.IsNullOrEmpty(_cmExternalRoot) && !string.IsNullOrEmpty(row.Model?.ExternalFile))
            {
                var f = System.IO.Path.Combine(_cmExternalRoot, row.Model.ExternalFile.Replace('/', System.IO.Path.DirectorySeparatorChar));
                if (File.Exists(f)) return File.ReadAllBytes(f);
            }
            return null;
        }
        var layers = CmModelLayers(_world);
        if (layers.Count > 0)
        {
            using var zip = CmOpenModelZip(layers);
            var mf = zip.GetEntry("manifest.json");
            if (mf != null)
            {
                var man = JsonNode.Parse(new StreamReader(mf.Open()).ReadToEnd());
                string file = null;
                foreach (var mj in man["models"]?.AsArray() ?? new JsonArray())
                    if ((string)mj["id"] == row.Id) { file = (string)mj["file"] ?? $"models/{row.Id}.glb"; break; }
                if (file != null)
                {
                    var ze = zip.GetEntry(file);
                    if (ze != null)
                    {
                        job?.Report(0.04f, "Reading the model file");
                        using var ms = new MemoryStream();
                        using (var s = ze.Open()) s.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
            }
        }
        var cache = System.IO.Path.Combine(CmDir, row.Id + ".glb");
        return File.Exists(cache) ? File.ReadAllBytes(cache) : null;
    }

    static CmoPrepared CmoOptimizePipeline(byte[] glb, string name, CmoSettings set, CmJob job)
    {
        job.Report(0.03f, "Reading the model");
        CmRaw raw;
        if (CmGlbIsFast(glb)) raw = CmGlbRead(glb, job);
        else
        {
            var doc = new GltfDocument(); var st = new GltfState();
            var e = doc.AppendFromBuffer(glb, "", st);
            if (e != Error.Ok) throw new Exception("the GLB could not be read: " + e);
            job.Report(0.08f, "Reading meshes");
            raw = CmGltfToRaw(st, name, job) ?? throw new Exception("this model has a skeleton or is too large to optimize");
        }
        if (raw == null || raw.Surfs.Count == 0) throw new Exception("the model has no meshes");
        raw.Name = name;

        if (set.Simplify && set.Keep < 0.995f)
        {
            job.Report(0.12f, "Simplifying the mesh");
            int count = raw.Surfs.Count, done = 0;
            var surfs = new CmRawSurf[count];
            Parallel.For(0, count, CmPar(job), i =>
            {
                var s = raw.Surfs[i];
                var hadTan = s.Tan != null;
                var d = CmoDecimateSurface(s, set.Keep, job);
                if (d != s)
                {
                    d.Tan = null;
                    if (hadTan && d.Uv != null && d.Nrm != null) CmTangents(d);
                }
                surfs[i] = d;
                job?.Report(0.12f + 0.2f * System.Threading.Interlocked.Increment(ref done) / Math.Max(1, count), $"Simplifying the mesh: {done} of {count}");
            });
            raw.Surfs.Clear();
            raw.Surfs.AddRange(surfs.Where(s => s != null && s.Idx != null && s.Idx.Length >= 3));
            if (raw.Surfs.Count == 0) throw new Exception("simplifying left no triangles");
        }
        if (set.DropTangents) foreach (var s in raw.Surfs) s.Tan = null;
        if (set.DropColors) { foreach (var s in raw.Surfs) s.Col = null; foreach (var m in raw.Mats) m.VertexColors = false; }

        CmoPrune(raw);
        if (!set.DropTangents) CmoNormalMaps(raw);
        CmoRecalc(raw);

        job.Report(0.34f, "Textures");
        var o = new CmOpts { MaxTex = set.MaxTex, Format = set.Format, LossyQuality = set.Quality };
        CmRawTextures(raw, o, job, 0.34f, 0.58f);
        int texCount = raw.Texs.Count(t => t.Encoded != null);
        int tris = raw.Tris;

        var outGlb = CmGlbWrite(raw, job, 0.58f, 0.72f);
        var deflated = CmDeflate(outGlb, job, 0.72f, 0.94f);
        job.Report(0.95f, "Finishing");
        var id = CmHash(outGlb);
        var box = CmoBox(raw);
        CmFlip(raw.Surfs, job);
        foreach (var t in raw.Texs) t.Encoded = null;
        return new CmoPrepared { Raw = raw, Id = id, Glb = outGlb, Deflated = deflated, Crc = CmCrc(outGlb), Box = box, Tris = tris, Textures = texCount };
    }

    static CmRawSurf CmoDecimateSurface(CmRawSurf s, float keep, CmJob job)
    {
        int tris = s.Idx?.Length / 3 ?? 0;
        if (s.Pos == null || s.Pos.Length < 4 || tris < 12) return s;
        int target = (int)MathF.Round(tris * keep);
        if (target >= tris - 1) return s;
        var min = Vector3.Inf; var max = -Vector3.Inf;
        foreach (var p in s.Pos) { min = min.Min(p); max = max.Max(p); }
        float size = MathF.Max(max.X - min.X, MathF.Max(max.Y - min.Y, max.Z - min.Z));
        if (size < 1e-5f) return s;
        int targetVerts = Math.Max(8, (int)(s.Pos.Length * keep));
        int n = Math.Max(2, (int)MathF.Ceiling(MathF.Pow(targetVerts, 1f / 3f)));
        float cell = size / n;
        CmRawSurf best = s; int bestTris = tris;
        for (int pass = 0; pass < 4; pass++)
        {
            job?.Check();
            var r = CmoCluster(s, cell, min, max);
            if (r != null)
            {
                int rt = r.Idx.Length / 3;
                if (MathF.Abs(MathF.Log((rt + 1f) / (target + 1f))) < MathF.Abs(MathF.Log((bestTris + 1f) / (target + 1f)))) { best = r; bestTris = rt; }
                if (rt <= target * 1.1f && rt >= target * 0.9f) break;
                if (rt > target) cell *= 1.25f; else cell /= 1.25f;
            }
            else cell /= 1.4f;
            if (cell <= 0f) break;
        }
        return bestTris < tris ? best : s;
    }

    static CmRawSurf CmoCluster(CmRawSurf s, float cell, Vector3 min, Vector3 max)
    {
        float inv = 1f / MathF.Max(cell, 1e-6f);
        var slots = new Dictionary<(int, int, int), int>(Math.Max(16, s.Pos.Length / 4));
        var pos = new List<Vector3>(); var nrm = s.Nrm != null ? new List<Vector3>() : null;
        var uv = s.Uv != null ? new List<Vector2>() : null; var col = s.Col != null ? new List<Color>() : null;
        var cnt = new List<int>(); var vmap = new int[s.Pos.Length];
        for (int i = 0; i < s.Pos.Length; i++)
        {
            var p = s.Pos[i];
            var key = ((int)MathF.Floor((p.X - min.X) * inv), (int)MathF.Floor((p.Y - min.Y) * inv), (int)MathF.Floor((p.Z - min.Z) * inv));
            if (!slots.TryGetValue(key, out int ix))
            {
                ix = pos.Count; slots[key] = ix;
                pos.Add(p); cnt.Add(1);
                if (nrm != null) nrm.Add(i < s.Nrm.Length ? s.Nrm[i] : Vector3.Up);
                if (uv != null) uv.Add(i < s.Uv.Length ? s.Uv[i] : Vector2.Zero);
                if (col != null) col.Add(i < s.Col.Length ? s.Col[i] : Colors.White);
            }
            else
            {
                pos[ix] += p; cnt[ix]++;
                if (nrm != null) nrm[ix] += i < s.Nrm.Length ? s.Nrm[i] : Vector3.Up;
                if (uv != null) uv[ix] += i < s.Uv.Length ? s.Uv[i] : Vector2.Zero;
                if (col != null)
                {
                    var c = i < s.Col.Length ? s.Col[i] : Colors.White;
                    var a = col[ix];
                    col[ix] = new Color(a.R + c.R, a.G + c.G, a.B + c.B, a.A + c.A);
                }
            }
            vmap[i] = ix;
        }
        for (int i = 0; i < pos.Count; i++)
        {
            float k = cnt[i];
            pos[i] /= k;
            if (nrm != null) { var v = nrm[i] / k; nrm[i] = v.LengthSquared() > 1e-20f ? v.Normalized() : Vector3.Up; }
            if (uv != null) uv[i] /= k;
            if (col != null) { var c = col[i]; col[i] = new Color(c.R / k, c.G / k, c.B / k, c.A / k); }
        }
        var idx = new List<int>(s.Idx.Length);
        for (int t = 0; t + 2 < s.Idx.Length; t += 3)
        {
            int a = vmap[s.Idx[t]], b = vmap[s.Idx[t + 1]], c = vmap[s.Idx[t + 2]];
            if (a == b || b == c || a == c) continue;
            var e1 = pos[b] - pos[a]; var e2 = pos[c] - pos[a];
            if (e1.Cross(e2).LengthSquared() < 1e-20f) continue;
            idx.Add(a); idx.Add(b); idx.Add(c);
        }
        if (idx.Count == 0) return null;
        var res = new CmRawSurf
        {
            Name = s.Name, Mat = s.Mat,
            Pos = pos.ToArray(), Nrm = nrm?.ToArray(), Uv = uv?.ToArray(), Col = col?.ToArray(), Idx = idx.ToArray(),
        };
        if (res.Nrm == null) CmSmoothNormals(res, null);
        return res;
    }

    static void CmoPrune(CmRaw r)
    {
        if (r.Mats.Count == 0) r.Mats.Add(new CmRawMat { Name = "default" });
        var matMap = new Dictionary<int, int>();
        var mats = new List<CmRawMat>();
        foreach (var s in r.Surfs)
        {
            int old = s.Mat;
            if (old < 0 || old >= r.Mats.Count) old = 0;
            if (!matMap.TryGetValue(old, out int ni)) { ni = mats.Count; matMap[old] = ni; mats.Add(r.Mats[old]); }
            s.Mat = ni;
        }
        r.Mats.Clear(); r.Mats.AddRange(mats);
        int texCount = r.Texs.Count;
        if (texCount == 0) return;
        var used = new bool[texCount];
        foreach (var m in r.Mats)
        {
            if (m.Normal >= 0 && m.Normal < texCount) r.Texs[m.Normal].IsNormal = true;
            if (m.MetalRough >= 0 && m.MetalRough < texCount) r.Texs[m.MetalRough].IsNormal = true;
            foreach (var i in new[] { m.Base, m.Normal, m.Emissive, m.MetalRough, m.Occlusion })
                if (i >= 0 && i < texCount) used[i] = true;
        }
        if (!used.Any(x => x)) { r.Texs.Clear(); foreach (var m in r.Mats) { m.Base = -1; m.Normal = -1; m.Emissive = -1; m.MetalRough = -1; m.Occlusion = -1; } return; }
        var map = new int[texCount]; for (int i = 0; i < map.Length; i++) map[i] = -1;
        var texs = new List<CmRawTex>();
        for (int i = 0; i < texCount; i++) if (used[i]) { map[i] = texs.Count; texs.Add(r.Texs[i]); }
        r.Texs.Clear(); r.Texs.AddRange(texs);
        int Remap(int i) => i >= 0 && i < map.Length ? map[i] : -1;
        foreach (var m in r.Mats) { m.Base = Remap(m.Base); m.Normal = Remap(m.Normal); m.Emissive = Remap(m.Emissive); m.MetalRough = Remap(m.MetalRough); m.Occlusion = Remap(m.Occlusion); }
    }

    static void CmoNormalMaps(CmRaw r)
    {
        foreach (var s in r.Surfs)
        {
            if (s.Mat < 0 || s.Mat >= r.Mats.Count) continue;
            if (r.Mats[s.Mat].Normal < 0 || s.Pos == null || s.Nrm == null || s.Nrm.Length != s.Pos.Length) continue;
            if (s.Uv == null) CmBoxUv(s);
            if (s.Uv != null && s.Tan == null) CmTangents(s);
        }
    }

    static void CmoRecalc(CmRaw r)
    {
        var min = Vector3.Inf; var max = -Vector3.Inf; long tris = 0;
        foreach (var s in r.Surfs)
        {
            tris += s.Idx.Length / 3;
            if (s.Pos == null || s.Pos.Length == 0) continue;
            var smin = Vector3.Inf; var smax = -Vector3.Inf;
            foreach (var p in s.Pos) { smin = smin.Min(p); smax = smax.Max(p); }
            s.Min = smin; s.Max = smax;
            min = min.Min(smin); max = max.Max(smax);
        }
        if (r.Surfs.Count == 0 || tris == 0) throw new Exception("the model has no triangles");
        if (tris > int.MaxValue) throw new Exception("the model has too many triangles");
        r.Tris = (int)tris;
        r.Box = min.X <= max.X ? new Aabb(min, max - min) : new Aabb(Vector3.Zero, Vector3.One);
    }

    static Aabb CmoBox(CmRaw r) => r.Box;

    void CmoSwapInstanceModel(Inst ins, CmModel model)
    {
        if (ins?.Node == null || !GodotObject.IsInstanceValid(ins.Node)) return;
        var root = ins.Node;
        var old = root.GetNodeOrNull("Model");
        if (old != null) { root.RemoveChild(old); old.QueueFree(); }
        if (model?.Template != null)
        {
            var body = (Node3D)model.Template.Duplicate();
            body.Name = "Model";
            root.AddChild(body);
        }
        root.SetMeta("rb_model", model?.Id ?? "");
        InstGeoDirty(ins);
    }

    void CmoAfterModelEdit(Inst ins)
    {
        if (ins == null) return;
        InstGeoDirty(ins);
        if (_selected == ins && InstAlive(ins)) SelectNoRebuild(ins);
        _cmoSerial++;
    }

    void CmoMapDataChanged()
    {
        _mdSaved = null;
        _mdSavedFor = null;
        _cmoSerial++;
        if (_mdWin != null && GodotObject.IsInstanceValid(_mdWin) && _mdWin.Visible) Callable.From(() => MdRefresh(true)).CallDeferred();
    }

    sealed class CmoOptimizeOp : IUndoable
    {
        readonly Main m; readonly CmModel before, after; readonly List<(Inst ins, string oldPath, bool oldIsNew)> paths;
        public string Label => "optimize 3D model";
        public CmoOptimizeOp(Main m, CmModel before, CmModel after, List<(Inst ins, string oldPath, bool oldIsNew)> paths)
        { this.m = m; this.before = before; this.after = after; this.paths = paths; }
        public void DoUndo() { Apply(false, true); }
        public void DoRedo() { Apply(true, true); }
        public void DoRedo(bool refresh) { Apply(true, refresh); }
        public void Apply(bool toNew, bool refresh)
        {
            var model = toNew ? after : before;
            foreach (var (ins, oldPath, oldIsNew) in paths)
            {
                if (ins == null || !InstAlive(ins)) continue;
                ins.IsNew = toNew || oldIsNew;
                ins.NewPath = toNew ? after.Path : oldPath;
                ins.Node.SetMeta("rb_model", model.Id);
                m.CmoSwapInstanceModel(ins, model);
                m.CmoAfterModelEdit(ins);
            }
            if (refresh) m.CmoRefresh(true);
        }
    }

    sealed class CmoBatchOptimizeOp : IUndoable
    {
        readonly Main m; readonly List<CmoOptimizeOp> ops;
        public string Label => ops.Count == 1 ? "optimize 3D model" : $"optimize {ops.Count} 3D models";
        public CmoBatchOptimizeOp(Main m, List<CmoOptimizeOp> ops) { this.m = m; this.ops = ops; }
        public void DoUndo()
        {
            for (int i = ops.Count - 1; i >= 0; i--) ops[i].Apply(false, false);
            m.CmoRefresh(true);
        }
        public void DoRedo()
        {
            for (int i = 0; i < ops.Count; i++) ops[i].Apply(true, false);
            m.CmoRefresh(true);
        }
    }

    sealed class CmoCleanOp : IUndoable
    {
        readonly Main m; readonly List<MapData> before, after; readonly byte[] keptBefore, keptAfter;
        public string Label => "clean 3D model data";
        public CmoCleanOp(Main m, List<MapData> before, List<MapData> after, byte[] keptBefore, byte[] keptAfter)
        { this.m = m; this.before = before; this.after = after; this.keptBefore = keptBefore; this.keptAfter = keptAfter; }
        public void DoUndo() { Apply(before, keptBefore); }
        public void DoRedo() { Apply(after, keptAfter); }
        void Apply(List<MapData> maps, byte[] kept)
        {
            if (m._world == null) return;
            m._world.maps = maps;
            m._cmKept = kept;
            m.CmoMapDataChanged();
            m.CmoRefresh(true);
        }
    }
}
