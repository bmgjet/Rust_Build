using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Ferrite.Content;
using Ferrite.Content.Format;
using RustBuild.Core;
using Node = Godot.Node;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Tools ▸ Compare Bundles… — diff the GameManifest string pools of two Rust installs / Bundles folders (main vs
// staging) or saved pool snapshots: added / removed / moved / same-id-new-path / same-path-new-id prefabs,
// filterable, exportable (CSV / text), with the open map's affected prefabs flagged.
// Plus the prefab id history (prefab_id_history.tsv in the user data folder): every prefab id → path ever seen,
// updated at boot; warns (non-blocking notice) when ids disappear from the game, change path, or when an opened
// map uses ids the current game does not have. Comparison / history logic: RustBuild.Core PoolCompare.cs.
public partial class Main
{
    const int CmpMenuId = 60, PidMenuId = 61;
    static string PoolSnapshotCacheDir => System.IO.Path.Combine(UserDataDir, "pool_snapshots");
    string PidHistoryFile = System.IO.Path.Combine(UserDataDir, "prefab_id_history.tsv");
    static string CmpCfgPath => UserFile("compare_bundles.cfg");

    PanelContainer _cmpPanel;
    LineEdit _cmpPathA, _cmpPathB, _cmpFilter;
    OptionButton _cmpKind;
    CheckBox _cmpPrefabsOnly, _cmpMapOnly;
    Tree _cmpTree;
    Label _cmpStatus, _cmpSummary, _cmpMapLabel;
    FileDialog _cmpDirDlg, _cmpFileDlg, _cmpSaveDlg;
    LineEdit _cmpDlgTarget;
    PoolDiff _cmpDiff;
    bool _cmpBusy;
    static readonly string[] CmpKinds = { "All changes", "Added", "Removed", "Moved", "Same id, new path", "Same path, new id" };

    public void ToggleComparePanel()
    {
        if (_cmpPanel == null) BuildComparePanel();
        _cmpPanel.Visible = !_cmpPanel.Visible;
        if (_cmpPanel.Visible) { _cmpPanel.MoveToFront(); RefreshCmpTree(); }
    }

    void BuildComparePanel()
    {
        _cmpPanel = new PanelContainer { Name = "CompareBundles", Position = new Vector2(220, 80), Size = new Vector2(900, 600) };
        var box = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 4);
        var cfg = new ConfigFile(); cfg.Load(CmpCfgPath);
        _cmpPathA = CmpSourceRow(box, "Main (A)", (string)cfg.GetValue("compare", "a", ClientRoot));
        _cmpPathB = CmpSourceRow(box, "Staging (B)", (string)cfg.GetValue("compare", "b", ""));
        var act = new HBoxContainer();
        var swap = new Button { Text = "⇅ Swap", TooltipText = "Swap A and B" };
        swap.Pressed += () => { (_cmpPathA.Text, _cmpPathB.Text) = (_cmpPathB.Text, _cmpPathA.Text); };
        var run = new Button { Text = "Compare", TooltipText = "Read both GameManifests (≈10 s per Rust install the first time, then cached) and diff the prefab id tables" };
        run.Pressed += () => _ = RunCompareAsync(_cmpPathA.Text.Trim(), _cmpPathB.Text.Trim());
        _cmpStatus = new Label { Text = "Pick two Rust installs (or Bundles folders / saved pool snapshots) and press Compare.", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(200, 0) };
        act.AddChild(swap); act.AddChild(run); act.AddChild(_cmpStatus);
        box.AddChild(act);
        var flt = new HBoxContainer();
        _cmpFilter = new LineEdit { PlaceholderText = "Filter (path or id)…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClearButtonEnabled = true };
        _cmpFilter.TextChanged += _ => RefreshCmpTree();
        _cmpKind = new OptionButton();
        foreach (var k in CmpKinds) _cmpKind.AddItem(k);
        _cmpKind.ItemSelected += _ => RefreshCmpTree();
        _cmpMapOnly = new CheckBox { Text = "Used by map", TooltipText = "Only prefabs the open map uses" };
        _cmpMapOnly.Toggled += _ => RefreshCmpTree();
        _cmpPrefabsOnly = new CheckBox { Text = "Prefabs only", ButtonPressed = true, TooltipText = "Off: every pooled string (sounds, materials, effects…)" };
        _cmpPrefabsOnly.Toggled += _ => { if (_cmpDiff != null) { _cmpDiff = PoolDiff.Compare(_cmpDiff.A, _cmpDiff.B, _cmpPrefabsOnly.ButtonPressed); RefreshCmpTree(); } };
        flt.AddChild(_cmpFilter); flt.AddChild(_cmpKind); flt.AddChild(_cmpMapOnly); flt.AddChild(_cmpPrefabsOnly);
        box.AddChild(flt);
        _cmpTree = new Tree { Columns = 6, ColumnTitlesVisible = true, HideRoot = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(880, 380), SelectMode = Tree.SelectModeEnum.Row };
        string[] titles = { "Change", "A id", "A path", "B id", "B path", "Map" };
        int[] widths = { 130, 108, 0, 108, 0, 48 };
        for (int i = 0; i < titles.Length; i++)
        {
            _cmpTree.SetColumnTitle(i, titles[i]);
            _cmpTree.SetColumnExpand(i, widths[i] == 0);
            if (widths[i] > 0) _cmpTree.SetColumnCustomMinimumWidth(i, widths[i]);
            _cmpTree.SetColumnClipContent(i, true);
        }
        _cmpTree.ItemActivated += () =>
        {
            var it = _cmpTree.GetSelected();
            if (it == null) return;
            string p = it.GetText(4).Length > 0 ? it.GetText(4) : it.GetText(2);
            DisplayServer.ClipboardSet(p);
            _cmpStatus.Text = "Copied " + p;
        };
        box.AddChild(_cmpTree);
        _cmpSummary = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(880, 0) };
        box.AddChild(_cmpSummary);
        _cmpMapLabel = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(880, 0), Modulate = new Color(1f, 0.82f, 0.5f) };
        box.AddChild(_cmpMapLabel);
        var bottom = new HBoxContainer();
        var csv = new Button { Text = "Export CSV…" }; csv.Pressed += () => CmpExport(".csv");
        var txt = new Button { Text = "Export text…" }; txt.Pressed += () => CmpExport(".txt");
        var snap = new Button { Text = "Save B as snapshot…", TooltipText = "Keep B's pool as a .txt snapshot so a later build can be compared against it" };
        snap.Pressed += () => CmpExport(".snapshot");
        bottom.AddChild(csv); bottom.AddChild(txt); bottom.AddChild(snap);
        bottom.AddChild(new Label { Text = "Double-click a row: copy its path", Modulate = new Color(0.7f, 0.72f, 0.76f) });
        box.AddChild(bottom);
        _cmpPanel.AddChild(box);
        _uiLayer.AddChild(_cmpPanel);
        MakeFloating(_cmpPanel, "Compare Bundles — prefab string pool (main vs staging)", 900, 600);
        _cmpPanel.Visible = false;
    }

    LineEdit CmpSourceRow(VBoxContainer box, string label, string value)
    {
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(90, 0) });
        var le = new LineEdit { Text = value, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = @"Rust install folder (Unity Bundles\ or Ferrite data\content\), or a stringpool .txt snapshot" };
        row.AddChild(le);
        var dir = new Button { Text = "Folder…" };
        dir.Pressed += () =>
        {
            _cmpDirDlg ??= CmpDialog(FileDialog.FileModeEnum.OpenDir, "Select a Rust install or its Bundles folder", null);
            _cmpDlgTarget = le; _cmpDirDlg.PopupCenteredRatio(0.7f);
        };
        var file = new Button { Text = "Snapshot…" };
        file.Pressed += () =>
        {
            _cmpFileDlg ??= CmpDialog(FileDialog.FileModeEnum.OpenFile, "Select a string pool snapshot (stringpool.txt format)", new[] { "*.txt ; String pool snapshot" });
            _cmpDlgTarget = le; _cmpFileDlg.PopupCenteredRatio(0.7f);
        };
        var cur = new Button { Text = "Current", TooltipText = "The Rust client this editor loaded: " + ClientRoot };
        cur.Pressed += () => le.Text = ClientRoot;
        row.AddChild(dir); row.AddChild(file); row.AddChild(cur);
        box.AddChild(row);
        return le;
    }

    FileDialog CmpDialog(FileDialog.FileModeEnum mode, string title, string[] filters)
    {
        var d = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = mode, Title = title };
        if (filters != null) d.Filters = filters;
        d.DirSelected += p => { if (_cmpDlgTarget != null) _cmpDlgTarget.Text = p; };
        d.FileSelected += p => { if (_cmpDlgTarget != null) _cmpDlgTarget.Text = p; };
        AddChild(d);
        return d;
    }

    bool IsCurrentClient(string src)
    {
        if (string.IsNullOrEmpty(src) || pool == null || pool.Count == 0) return false;
        try
        {
            if (ClientLayout.IsFerrite(src))
            {
                // ferrite installs compare by their content folder (the string pool lives in the packs)
                return string.Equals(System.IO.Path.GetFullPath(ClientLayout.ContentDir(src)).TrimEnd('\\', '/'),
                    System.IO.Path.GetFullPath(ClientLayout.ContentDir(ClientRoot)).TrimEnd('\\', '/'), System.StringComparison.OrdinalIgnoreCase);
            }
            var a = PoolSnapshot.ResolveBundlesDir(src); var b = PoolSnapshot.ResolveBundlesDir(ClientRoot);
            return a != null && b != null && string.Equals(System.IO.Path.GetFullPath(a).TrimEnd('\\', '/'), System.IO.Path.GetFullPath(b).TrimEnd('\\', '/'), System.StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // Snapshot of the editor's own loaded client (no bundle read needed).
    PoolSnapshot CurrentPoolSnapshot()
    {
        var s = PoolSnapshot.FromPool(pool, bundles.GuidToPath);
        string dir = PoolSnapshot.ResolveBundlesDir(ClientRoot) ?? ClientLayout.ContentDir(ClientRoot);
        try { (s.Build, s.Branch, s.Date) = PoolSnapshot.DetectBuild(dir); } catch { }
        s.Source = dir; s.Label = System.IO.Path.GetFileName(ClientRoot.TrimEnd('\\', '/'));
        return s;
    }

    PoolSnapshot LoadPoolSource(string src)
    {
        if (IsCurrentClient(src)) return CurrentPoolSnapshot();
        if (System.IO.File.Exists(src)) return PoolSnapshot.LoadFile(src);
        if (ClientLayout.IsFerrite(src)) return FerritePoolSnapshot(src);   // the packs' StringPool IS the pool — same id space as the Unity manifest
        return PoolSnapshot.ReadFromBundles(src, PoolSnapshotCacheDir, s => GD.Print(s));
    }

    // A Ferrite install's string pool comes straight from its client packs' StringPool table; no GameManifest
    // needed. Opens a temporary store for a non-current install (the current one goes through CurrentPoolSnapshot).
    unsafe PoolSnapshot FerritePoolSnapshot(string src)
    {
        string content = ClientLayout.ContentDir(src);
        using var fs = FerriteStore.Open(content);
        byte[] sp = fs.ReadTable(AssetId.StringPool);
        if (sp == null) throw new System.InvalidOperationException($"{src}: its content packs carry no StringPool table");
        var s = new PoolSnapshot { Source = src, Label = System.IO.Path.GetFileName(src.TrimEnd('\\', '/')) };
        using (var pin = fs.Pin(sp))
        fixed (byte* pd = pin.Data)
        {
            if (!StringPoolView.TryOpen(pd, pin.Length, out StringPoolView v))
                throw new System.InvalidOperationException($"{src}: unreadable StringPool");
            for (int i = 0; i < v.Count; i++)
                s.Add(v.IdAt(i), System.Text.Encoding.UTF8.GetString(v.StringAt(i).ToArray()));
        }
        try { (s.Build, s.Branch, s.Date) = PoolSnapshot.DetectBuild(content); }
        catch { s.Date = System.IO.Directory.GetLastWriteTimeUtc(content); }
        return s;
    }

    async Task RunCompareAsync(string a, string b)
    {
        if (_cmpBusy) return;
        if (a.Length == 0 || b.Length == 0) { CmpStatus("Pick both A and B first."); return; }
        _cmpBusy = true;
        var cfg = new ConfigFile(); cfg.Load(CmpCfgPath); cfg.SetValue("compare", "a", a); cfg.SetValue("compare", "b", b); cfg.Save(CmpCfgPath);
        CmpStatus("Reading game manifests… (first read of a Rust install takes ≈10 s)");
        PoolSnapshot sa = null, sb = null; string err = null;
        bool curA = IsCurrentClient(a), curB = IsCurrentClient(b);
        if (curA) sa = CurrentPoolSnapshot();
        if (curB) sb = CurrentPoolSnapshot();
        try
        {
            await Task.Run(() => { sa ??= LoadPoolSource(a); sb ??= LoadPoolSource(b); });
        }
        catch (System.Exception ex) { err = ex.Message; }
        _cmpBusy = false;
        if (err != null || sa == null || sb == null) { CmpStatus("Failed: " + (err ?? "no data")); return; }
        if (sa.Count == 0 || sb.Count == 0) { CmpStatus($"Failed: empty string pool ({sa.Count} / {sb.Count})"); return; }
        SetCompareDiff(PoolDiff.Compare(sa, sb, _cmpPrefabsOnly?.ButtonPressed ?? true));
    }

    void SetCompareDiff(PoolDiff d)
    {
        _cmpDiff = d;
        CmpStatus($"A = {d.A.Label} [{d.A.BuildLabel}]   B = {d.B.Label} [{d.B.BuildLabel}]");
        GD.Print("[pooldiff] " + d.Summary());
        RefreshCmpTree();
    }

    void CmpStatus(string s) { if (_cmpStatus != null) _cmpStatus.Text = s; GD.Print("[pooldiff] " + s); }

    // Prefab ids of the open map (live: deleted ones excluded, new placements included).
    HashSet<uint> MapPrefabIds()
    {
        var ids = new HashSet<uint>();
        if (_world?.prefabs == null || string.IsNullOrEmpty(MapFile)) return ids;
        for (int i = 0; i < _world.prefabs.Count; i++)
            if (_world.prefabs[i] != null && !deletedMapIndices.Contains(i)) ids.Add(_world.prefabs[i].id);
        foreach (var ins in instances)
            if (ins.IsNew && !ins.Deleted && !string.IsNullOrEmpty(ins.NewPath) && pool.TryGetId(ins.NewPath) is uint nid) ids.Add(nid);
        return ids;
    }

    IEnumerable<PoolDiffEntry> CmpFiltered(HashSet<uint> mapIds)
    {
        if (_cmpDiff == null) return System.Array.Empty<PoolDiffEntry>();
        IEnumerable<PoolDiffEntry> rows = _cmpDiff.Entries;
        int k = _cmpKind?.Selected ?? 0;
        if (k > 0) { var kind = (PoolChange)(k - 1); rows = rows.Where(e => e.Kind == kind); }
        if (_cmpMapOnly?.ButtonPressed == true) { var touch = _cmpDiff.Touching(mapIds).ToHashSet(); rows = rows.Where(touch.Contains); }
        string f = _cmpFilter?.Text.Trim() ?? "";
        if (f.Length > 0)
            rows = rows.Where(e => e.OldPath.Contains(f, System.StringComparison.OrdinalIgnoreCase) || e.NewPath.Contains(f, System.StringComparison.OrdinalIgnoreCase)
                || e.OldId.ToString() == f || e.NewId.ToString() == f);
        return rows;
    }

    static readonly Dictionary<PoolChange, Color> CmpColors = new()
    {
        [PoolChange.Added] = new Color(0.55f, 0.9f, 0.55f), [PoolChange.Removed] = new Color(1f, 0.5f, 0.45f),
        [PoolChange.Moved] = new Color(0.55f, 0.75f, 1f), [PoolChange.PathChanged] = new Color(1f, 0.8f, 0.4f), [PoolChange.IdChanged] = new Color(0.95f, 0.6f, 1f),
    };

    static string CmpKindName(PoolChange k) => k switch
    {
        PoolChange.PathChanged => "Same id, new path", PoolChange.IdChanged => "Same path, new id", _ => k.ToString(),
    };

    void RefreshCmpTree()
    {
        if (_cmpTree == null) return;
        _cmpTree.Clear();
        var root = _cmpTree.CreateItem();
        if (_cmpDiff == null) { _cmpSummary.Text = ""; _cmpMapLabel.Text = ""; return; }
        var mapIds = MapPrefabIds();
        var rows = CmpFiltered(mapIds).ToList();
        const int cap = 4000;
        foreach (var e in rows.Take(cap))
        {
            var it = _cmpTree.CreateItem(root);
            it.SetText(0, CmpKindName(e.Kind));
            it.SetCustomColor(0, CmpColors[e.Kind]);
            if (e.Kind != PoolChange.Added) { it.SetText(1, e.OldId.ToString()); it.SetText(2, e.OldPath); it.SetTooltipText(2, e.OldPath); }
            if (e.Kind != PoolChange.Removed) { it.SetText(3, e.NewId.ToString()); it.SetText(4, e.NewPath); it.SetTooltipText(4, e.NewPath + (e.Note.Length > 0 ? "\n(" + e.Note + ")" : "")); }
            bool onMap = mapIds.Contains(e.OldId) && e.Kind != PoolChange.Added || mapIds.Contains(e.NewId) && e.Kind != PoolChange.Removed;
            if (onMap) { it.SetText(5, "MAP"); it.SetCustomColor(5, new Color(1f, 0.8f, 0.3f)); }
        }
        if (rows.Count > cap) _cmpTree.CreateItem(root).SetText(2, $"… {rows.Count - cap} more rows — narrow the filter (exports include every row)");
        _cmpSummary.Text = _cmpDiff.Summary() + $"   |   showing {System.Math.Min(rows.Count, cap)} of {rows.Count}";
        _cmpMapLabel.Text = CmpMapReport(mapIds, false);
    }

    // Map flags: open-map prefab ids that B removed / moved / re-ided (or that only exist in B).
    string CmpMapReport(HashSet<uint> mapIds, bool full)
    {
        if (_cmpDiff == null) return "";
        if (mapIds.Count == 0) return "No map open — open a map to flag the prefabs it uses.";
        var hit = _cmpDiff.Touching(mapIds).ToList();
        int missA = mapIds.Count(id => !_cmpDiff.A.IdToPath.ContainsKey(id)), missB = mapIds.Count(id => !_cmpDiff.B.IdToPath.ContainsKey(id));
        if (hit.Count == 0) return $"Open map: {mapIds.Count} distinct prefab ids — none changed between A and B." + (missB > 0 ? $" ({missB} ids are in neither pool's table: custom/unknown)" : "");
        var by = hit.GroupBy(e => e.Kind).Select(g => $"{g.Count()} {CmpKindName(g.Key).ToLowerInvariant()}");
        string s = $"⚠ Open map: {hit.Count} of its {mapIds.Count} prefab ids change from A to B ({string.Join(", ", by)}). Missing from A: {missA}, from B: {missB}. Tick \"Used by map\" to list them.";
        if (full) s += "\n" + string.Join("\n", hit.Select(e => PoolDiff.Line(e)));
        return s;
    }

    void CmpExport(string kind)
    {
        if (_cmpDiff == null) { CmpStatus("Compare first."); return; }
        if (_cmpSaveDlg == null)
        {
            _cmpSaveDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export" };
            _cmpSaveDlg.FileSelected += p => { try { CmpWriteExport((string)_cmpSaveDlg.GetMeta("kind"), p); } catch (System.Exception ex) { CmpStatus("Export failed: " + ex.Message); } };
            AddChild(_cmpSaveDlg);
        }
        _cmpSaveDlg.SetMeta("kind", kind);
        _cmpSaveDlg.Filters = kind == ".csv" ? new[] { "*.csv ; CSV" } : new[] { "*.txt ; Text" };
        _cmpSaveDlg.CurrentFile = kind == ".snapshot" ? $"stringpool_{SafeName(_cmpDiff.B.BuildLabel)}.txt" : $"pooldiff_{SafeName(_cmpDiff.A.Label)}_vs_{SafeName(_cmpDiff.B.Label)}{kind}";
        _cmpSaveDlg.PopupCenteredRatio(0.7f);
    }

    static string SafeName(string s) => new string(s.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '.' ? c : '_').ToArray()).Trim('_');

    // Writes the CURRENTLY FILTERED rows (csv / txt) or B's whole pool (.snapshot).
    public string CmpWriteExport(string kind, string path)
    {
        if (_cmpDiff == null) return "no diff";
        var mapIds = MapPrefabIds();
        var rows = CmpFiltered(mapIds).ToList();
        if (kind == ".snapshot") _cmpDiff.B.Save(path);
        else if (kind == ".csv") System.IO.File.WriteAllText(path, PoolDiff.ToCsv(rows, mapIds.Count > 0 ? mapIds : null));
        else System.IO.File.WriteAllText(path, PoolDiff.ToText(rows, _cmpDiff.Summary() + "\n" + CmpMapReport(mapIds, true), mapIds.Count > 0 ? mapIds : null));
        CmpStatus($"Exported {(kind == ".snapshot" ? _cmpDiff.B.Count + " pool strings" : rows.Count + " rows")} → {path}");
        return path;
    }

    // ---- Prefab id history ---------------------------------------------------------------------
    PrefabIdHistory _pidHistory;
    PrefabIdHistory.UpdateResult _pidUpdate;
    CanvasLayer _pidLayer;
    PanelContainer _pidNotice, _pidListPanel;
    Label _pidNoticeLabel;
    RichTextLabel _pidListText;
    string _pidNoticeDetail = "";

    // Boot hook (after the string pool is loaded): merge this build's prefab ids into the history and queue a notice
    // for ids that disappeared / changed path since the previously recorded build.
    void UpdatePrefabIdHistory()
    {
        try
        {
            if (pool == null || pool.Count == 0) return;
            _pidHistory = PrefabIdHistory.Load(PidHistoryFile);
            // only record a pool read from this client's bundles (a stringpool.txt fallback may be from another build)
            string sigPath = GeneratedPoolPath + ".sig", sig = System.IO.File.Exists(sigPath) ? BundleSignature() : "";   // (a Ferrite client has no such file)
            if (sig == "" || System.IO.File.ReadAllText(sigPath).Trim() != sig)
            { GD.Print($"[pidhist] string pool not read from the client's bundles — history not updated ({_pidHistory.Count} ids)"); return; }
            _pidUpdate = _pidHistory.Update(CurrentPoolSnapshot(), System.DateTime.UtcNow, out bool changed);
            if (changed) _pidHistory.Save(PidHistoryFile);
            GD.Print($"[pidhist] {_pidUpdate} — {_pidHistory.Count} ids in {PidHistoryFile}{(changed ? " (saved)" : "")}");
            if (!_pidUpdate.FirstRun && _pidUpdate.HasWarnings)
                _ = ShowPidNoticeWhenReady($"⚠ Game update ({_pidUpdate.Build}): {_pidUpdate.NewlyRemoved.Count} prefab id(s) removed from the game, {_pidUpdate.PathChanged.Count} changed path.",
                    PidUpdateReport(_pidUpdate), "Prefab ids changed by the game update");
        }
        catch (System.Exception ex) { GD.PrintErr($"[pidhist] update failed: {ex.Message}"); }
    }

    string PidUpdateReport(PrefabIdHistory.UpdateResult r)
    {
        var sb = new System.Text.StringBuilder($"Game {r.Build} vs the previously recorded build.\n");
        if (r.NewlyRemoved.Count > 0)
        {
            sb.Append($"\nREMOVED from the game ({r.NewlyRemoved.Count}) — maps using these ids lose those prefabs:\n");
            foreach (var e in r.NewlyRemoved.OrderBy(e => e.Path)) sb.Append($"  {e.Id}  {e.Path}  (first seen {e.FirstBuild})\n");
        }
        if (r.PathChanged.Count > 0)
        {
            sb.Append($"\nPATH CHANGED, same id ({r.PathChanged.Count}):\n");
            foreach (var (e, old) in r.PathChanged) sb.Append($"  {e.Id}  {old}\n      → {e.Path}\n");
        }
        if (r.Returned.Count > 0) sb.Append($"\n{r.Returned.Count} previously removed id(s) are back.\n");
        if (r.Added > 0) sb.Append($"\n{r.Added} new prefab id(s).\n");
        return sb.ToString();
    }

    string PidHistoryReport()
    {
        if (_pidHistory == null) return "No history loaded (the string pool was not available at startup).";
        var gone = _pidHistory.Entries.Values.Where(e => e.Removed).OrderBy(e => e.Path).ToList();
        var moved = _pidHistory.Entries.Values.Where(e => !e.Removed && e.PrevPaths.Count > 0).OrderBy(e => e.Path).ToList();
        var sb = new System.Text.StringBuilder($"{PidHistoryFile}\n{_pidHistory.Count} prefab ids recorded, current build: {_pidHistory.CurrentBuild}\n");
        sb.Append($"Builds seen ({_pidHistory.Builds.Count}):\n");
        foreach (var b in _pidHistory.Builds) sb.Append("  ").Append(b.Replace('\t', ' ')).Append('\n');
        sb.Append($"\nIds no longer in the game ({gone.Count}):\n");
        foreach (var e in gone) sb.Append("  ").Append(_pidHistory.Describe(e.Id)).Append('\n');
        sb.Append($"\nIds whose path changed ({moved.Count}):\n");
        foreach (var e in moved) sb.Append("  ").Append(_pidHistory.Describe(e.Id)).Append('\n');
        if (_pidUpdate != null) sb.Append("\nThis session: ").Append(_pidUpdate).Append('\n');
        return sb.ToString();
    }

    // Map-load hook: warn about prefab ids the map uses that the current game does not have (or whose path changed).
    public string CheckMapPrefabIds()
    {
        var ids = MapPrefabIds();
        if (ids.Count == 0 || pool == null || pool.Count == 0) return "no map";
        var missing = ids.Where(id => pool.TryGet(id) == null).ToList();
        var renamed = _pidHistory == null ? new List<PrefabIdHistory.Entry>() : ids.Select(_pidHistory.Get).Where(e => e != null && !e.Removed && e.PrevPaths.Count > 0).ToList();
        var known = missing.Where(id => _pidHistory?.Get(id) != null).ToList();
        string res = $"map ids={ids.Count} missing={missing.Count} (known removed={known.Count}) renamed={renamed.Count}";
        GD.Print("[pidhist] " + res);
        if (known.Count == 0 && renamed.Count == 0 && missing.Count == 0) return res;
        var counts = new Dictionary<uint, int>();
        if (_world?.prefabs != null) foreach (var p in _world.prefabs) if (p != null) counts[p.id] = counts.TryGetValue(p.id, out var c) ? c + 1 : 1;
        var sb = new System.Text.StringBuilder($"Map: {System.IO.Path.GetFileName(MapFile)} — {ids.Count} distinct prefab ids, current game {_pidHistory?.CurrentBuild}.\n");
        if (known.Count > 0)
        {
            sb.Append($"\nREMOVED from the game ({known.Count}) — these prefabs will not spawn:\n");
            foreach (var id in known.OrderBy(id => _pidHistory.Get(id).Path)) sb.Append($"  ×{counts.GetValueOrDefault(id)}  {_pidHistory.Describe(id)}\n");
        }
        var unknown = missing.Except(known).ToList();
        if (unknown.Count > 0)
        {
            sb.Append($"\nUnknown ids ({unknown.Count}) — not in this game build and never recorded in the id history (custom / modded / very old):\n");
            foreach (var id in unknown.OrderBy(i => i)) sb.Append($"  ×{counts.GetValueOrDefault(id)}  {id}  {PidName(id)}\n");
        }
        if (renamed.Count > 0)
        {
            sb.Append($"\nPATH CHANGED since first seen ({renamed.Count}) — same id, the game now uses a different prefab path:\n");
            foreach (var e in renamed) sb.Append($"  ×{counts.GetValueOrDefault(e.Id)}  {e.Id}  {PidName(e.Id)}  {string.Join(" → ", e.PrevPaths)} → {e.Path}\n");
        }
        string head = known.Count > 0 ? $"⚠ This map uses {known.Count} prefab id(s) that were removed from the game" : missing.Count > 0 ? $"⚠ This map uses {missing.Count} prefab id(s) the current game does not have" : "This map uses";
        if (renamed.Count > 0) head += (known.Count > 0 || missing.Count > 0 ? $", {renamed.Count}" : $" {renamed.Count}") + " whose path changed";
        _ = ShowPidNoticeWhenReady(head + ".", sb.ToString(), "Map prefab id check");
        return res;
    }

    // id → prefab name from every string pool seen: the id history (every build recorded), the current pool, the
    // embedded fallback stringpool.txt and saved pool snapshots; "unknown_name" when none of them has the id.
    Dictionary<uint, string> _pidNameIndex;
    string PidName(uint id)
    {
        string p = _pidHistory?.Get(id)?.Path ?? pool?.TryGet(id);
        if (p == null)
        {
            if (_pidNameIndex == null)
            {
                _pidNameIndex = new();
                var files = new List<string>();
                if (EmbeddedFile("stringpool.txt") is string emb) files.Add(emb);
                if (System.IO.Directory.Exists(PoolSnapshotCacheDir)) files.AddRange(System.IO.Directory.GetFiles(PoolSnapshotCacheDir, "*.txt"));
                foreach (var f in files)
                    try { foreach (var kv in new StringPool(f).Entries) _pidNameIndex.TryAdd(kv.Key, kv.Value); } catch (System.Exception ex) { GD.Print($"[pidhist] names from {f}: {ex.Message}"); }
            }
            _pidNameIndex.TryGetValue(id, out p);
        }
        return string.IsNullOrEmpty(p) ? "unknown_name" : PrefabIdHistory.NameOf(p);
    }

    async Task ShowPidNoticeWhenReady(string head, string detail, string title)
    {
        for (int i = 0; i < 3000 && (_uiLayer == null || (_loadLayer != null && _loadLayer.Visible)); i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        ShowPidNotice(head, detail, title);
    }

    void EnsurePidLayer()
    {
        if (_pidLayer != null) return;
        _pidLayer = new CanvasLayer { Name = "PrefabIdNotices", Layer = 11 };   // above the start screen (9) and loading (10)
        AddChild(_pidLayer);
    }

    // Non-blocking notice (bottom-right): headline + "Show list" / "Dismiss".
    void ShowPidNotice(string head, string detail, string title)
    {
        EnsurePidLayer();
        if (_pidNotice == null)
        {
            _pidNotice = new PanelContainer { Name = "PidNotice" };
            _pidNotice.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = new Color(0.2f, 0.14f, 0.07f, 0.96f), BorderColor = new Color(1f, 0.7f, 0.3f),
                BorderWidthLeft = 2, BorderWidthTop = 2, BorderWidthRight = 2, BorderWidthBottom = 2,
                CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
                ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 8, ContentMarginBottom = 8,
            });
            var vb = new VBoxContainer();
            _pidNoticeLabel = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
            _pidNoticeLabel.AddThemeColorOverride("font_color", new Color(1f, 0.9f, 0.7f));
            vb.AddChild(_pidNoticeLabel);
            var hb = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
            var show = new Button { Text = "Show list" };
            show.Pressed += () => { ShowPidList(_pidNoticeDetail, (string)_pidNotice.GetMeta("title")); _pidNotice.Visible = false; };
            var cmp = new Button { Text = "Compare Bundles…" };
            cmp.Pressed += () => { if (_cmpPanel == null || !_cmpPanel.Visible) ToggleComparePanel(); };
            var dismiss = new Button { Text = "Dismiss" };
            dismiss.Pressed += () => _pidNotice.Visible = false;
            hb.AddChild(show); hb.AddChild(cmp); hb.AddChild(dismiss);
            vb.AddChild(hb);
            _pidNotice.AddChild(vb);
            _pidLayer.AddChild(_pidNotice);
        }
        _pidNoticeDetail = detail;
        _pidNotice.SetMeta("title", title);
        _pidNoticeLabel.Text = head;
        _pidNotice.Visible = true;
        _pidNotice.ResetSize();
        var vs = GetViewport().GetVisibleRect().Size;
        _pidNotice.Position = new Vector2(vs.X - 460, vs.Y - 150);
        GD.Print("[pidhist] notice: " + head);
    }

    void ShowPidList(string text, string title)
    {
        EnsurePidLayer();
        if (_pidListPanel == null)
        {
            _pidListPanel = new PanelContainer { Name = "PidList", Position = new Vector2(260, 90), Size = new Vector2(820, 520) };
            var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
            _pidListText = new RichTextLabel { BbcodeEnabled = false, SelectionEnabled = true, ContextMenuEnabled = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(800, 440) };
            vb.AddChild(_pidListText);
            var hb = new HBoxContainer();
            var copy = new Button { Text = "Copy all" };
            copy.Pressed += () => DisplayServer.ClipboardSet(_pidListText.Text);
            var save = new Button { Text = "Save as text…" };
            save.Pressed += () =>
            {
                var d = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Save list", Filters = new[] { "*.txt ; Text" }, CurrentFile = "prefab_id_report.txt" };
                d.FileSelected += p => { try { System.IO.File.WriteAllText(p, _pidListText.Text); } catch (System.Exception ex) { GD.PrintErr($"[pidhist] save failed: {ex.Message}"); } d.QueueFree(); };
                _pidLayer.AddChild(d);
                d.PopupCenteredRatio(0.7f);
            };
            var close = new Button { Text = "Close" };
            close.Pressed += () => _pidListPanel.Visible = false;
            hb.AddChild(copy); hb.AddChild(save); hb.AddChild(close);
            vb.AddChild(hb);
            _pidListPanel.AddChild(vb);
            _pidLayer.AddChild(_pidListPanel);
            MakeFloating(_pidListPanel, "Prefab IDs", 820, 520);
        }
        if (_pidListPanel.FindChild("TitleBar", true, false) is Control bar && bar.FindChild("*", true, false) is HBoxContainer hbx && hbx.GetChild(0) is Label l) l.Text = title;
        _pidListText.Text = text;
        _pidListPanel.Visible = true;
        _pidListPanel.MoveToFront();
    }


}
