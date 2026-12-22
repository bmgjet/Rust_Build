using Godot;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Scene Hierarchy (hier20): the list follows every change on its own (delete / undo / redo / paste / place / co-op / map load)
// with one throttled rebuild per frame at most, and a Prefabs / Paths switch. The Paths view lists roads, rails, rivers,
// powerlines, trails and the ocean / APC paths; multi-select, Select All and Delete (one undo step, co-op synced by the diff).
public partial class Main
{
    int _hierView;   // 0 prefabs, 1 paths (prefs [hier] view)
    TabBar _hierTabs;
    ItemList _hierPathList;
    readonly List<PathViz> _hierPathRows = new();
    bool _hierTickOn, _hierDirty, _hierTabGuard;
    long _hierFastSig, _hierSlowSig; double _hierLastBuild = -1, _hierBuildMs, _hierSlowAt;
    PathViz _hierLastSelPath;

    void LoadPrefsHierLive(ConfigFile cf) { _hierView = System.Math.Clamp((int)(long)cf.GetValue("hier", "view", 0L), 0, 1); if (_hierTabs != null) HierSetView(_hierView, false); LoadPrefsHierView(cf); }
    void SavePrefsHierLive(ConfigFile cf) { cf.SetValue("hier", "view", (long)_hierView); SavePrefsHierView(cf); }

    // Called from BuildHierarchyExtras: tab bar above the search box; the path list is attached once _hierList exists.
    void BuildHierTabs(VBoxContainer box)
    {
        _hierTabs = new TabBar { FocusMode = Control.FocusModeEnum.None, TabAlignment = TabBar.AlignmentMode.Left };
        _hierTabs.AddTab("Prefabs"); _hierTabs.AddTab("Paths");
        _hierTabs.SetTabTooltip(0, "List placed prefabs grouped by type");
        _hierTabs.SetTabTooltip(1, "List roads, rails, rivers, powerlines and other paths");
        box.AddChild(_hierTabs);
        box.MoveChild(_hierTabs, System.Math.Min(1, box.GetChildCount() - 1));
        _hierTabs.TabChanged += t => { if (!_hierTabGuard) HierSetView((int)t, true); };
        Callable.From(HierAttachPathList).CallDeferred();
        if (!_hierTickOn) { _hierTickOn = true; GetTree().ProcessFrame += HierTick; }
    }

    void HierAttachPathList()
    {
        if (_hierPathList != null || _hierList == null) return;
        _hierPathList = new ItemList { SelectMode = ItemList.SelectModeEnum.Multi, SizeFlagsVertical = Control.SizeFlags.ExpandFill, Visible = false };
        _hierPathList.ItemClicked += (long idx, Vector2 at, long btn) => { if (btn == (long)MouseButton.Left) Callable.From(() => HierPathClicked((int)idx)).CallDeferred(); };
        _hierPathList.GuiInput += e =>
        {
            if (e is InputEventKey k && k.Pressed && !k.Echo && KB("edit.delete", k) && _hierPathList.GetSelectedItems().Length > 0)
            { HierDeleteSelectedPaths(); _hierPathList.AcceptEvent(); }
        };
        var parent = _hierList.GetParent();
        parent.AddChild(_hierPathList);
        parent.MoveChild(_hierPathList, _hierList.GetIndex() + 1);
        if (_hierCount != null) { _hierCount.ClipText = true; _hierCount.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis; _hierCount.MouseFilter = Control.MouseFilterEnum.Pass; }   // long type list: no window widening (a wrapping label here made the window scroll)
        HierSetView(_hierView, false);
    }

    void HierSetView(int v, bool save)
    {
        _hierView = System.Math.Clamp(v, 0, 1);
        bool paths = _hierView == 1;
        if (_hierTabs != null && _hierTabs.CurrentTab != _hierView) { _hierTabGuard = true; _hierTabs.CurrentTab = _hierView; _hierTabGuard = false; }
        if (_hierList != null) _hierList.Visible = !paths;
        if (_hierPathList != null) _hierPathList.Visible = paths;
        if (_hierSortOpt?.GetParent() is Control sortRow) sortRow.Visible = !paths;   // sort / Hidden-Locked filter / refresh: prefabs only
        if (_hierSearch != null) _hierSearch.PlaceholderText = paths ? "Filter paths by name or type..." : "Filter prefab types...";
        if (_hierSelAllBtn != null) _hierSelAllBtn.TooltipText = paths ? "Select every path in the list below (follows the search)" : "Select every prefab in the list below (follows the search and the Hidden / Locked filter)";
        if (_hierDelBtn != null) _hierDelBtn.TooltipText = paths ? "Delete the selected paths (Del; Ctrl+Z undoes)" : "Delete the selected prefabs (Del; Ctrl+Z undoes)";
        _hierLastSelPath = null;
        RefreshHierarchy(_hierSearch?.Text);
        if (save) SavePrefs();
    }

    // ---- auto refresh: cheap per-frame signature + a live-count poll (co-op edits) every 0.5 s; rebuild throttled ----
    long HierFastSig()
    {
        unchecked
        {
            long h = instances.Count;
            h = h * 31 + _undoTop; h = h * 31 + _undoStack.Count;
            h = h * 31 + (_undoTop > 0 && _undoTop <= _undoStack.Count ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_undoStack[_undoTop - 1]) : 0);
            h = h * 31 + (_world?.paths?.Count ?? -1); h = h * 31 + _pathVizes.Count; h = h * 31 + _apcVizes.Count; h = h * 31 + (_oceanViz != null ? 1 : 0);
            h = h * 31 + (_world != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_world) : 0);
            return h;
        }
    }

    long HierSlowSig()
    {
        unchecked
        {
            long h = 17;
            if (_hierView == 0) { int live = 0; foreach (var i in instances) if (!i.Deleted) live++; h = h * 31 + live; h = h * 31 + _selHidden.Count; h = h * 31 + _selLocked.Count; }
            else foreach (var pv in _pathVizes) { h = h * 31 + (pv.Data?.nodes?.Length ?? 0); h = h * 31 + (pv.Data?.name?.GetHashCode() ?? 0); }
            return h;
        }
    }

    // Every RefreshHierarchy passes here (RefreshHierarchyExt hook): the list now matches the state.
    void HierNoteRefresh(double ms)
    {
        _hierFastSig = HierFastSig(); _hierSlowSig = HierSlowSig(); _hierDirty = false;
        _hierLastBuild = Time.GetTicksMsec() / 1000.0; if (ms >= 0) _hierBuildMs = ms;
    }

    void HierTick()
    {
        if (_hier == null || !GodotObject.IsInstanceValid(_hier) || !_hier.IsVisibleInTree()) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (HierFastSig() != _hierFastSig) _hierDirty = true;
        else if (now >= _hierSlowAt) { _hierSlowAt = now + 0.5; if (HierSlowSig() != _hierSlowSig) _hierDirty = true; }
        if (_hierView == 1 && _hierPathList != null && _selPath != _hierLastSelPath) HierSyncPathRow();
        if (!_hierDirty) return;
        double wait = System.Math.Clamp(_hierBuildMs * 4 / 1000.0, 0, 1.0);   // 100k prefabs ≈ tens of ms → a few rebuilds a second at most
        if (now - _hierLastBuild < wait) return;
        HierRebuildKeepScroll();
    }

    void HierRebuildKeepScroll()
    {
        var list = _hierView == 1 ? _hierPathList : _hierList;
        double scroll = list?.GetVScrollBar()?.Value ?? 0;
        var sw = Stopwatch.StartNew();
        RefreshHierarchy(_hierSearch?.Text);
        _hierBuildMs = sw.Elapsed.TotalMilliseconds;
        if (list != null && scroll > 0) Callable.From(() => { if (GodotObject.IsInstanceValid(list)) list.GetVScrollBar().Value = scroll; }).CallDeferred();
    }

    // ---- Paths view ----
    string HierPathType(PathViz pv) => pv.BlobKind == 0 && IsTrailPath(pv.Data) ? "Trail" : PathTypeOf(pv);
    static readonly string[] HierPathTypeOrder = { "Road", "Trail", "Rail", "River", "Powerline", "Ocean", "APC" };

    static int NaturalCompare(string a, string b)
    {
        a ??= ""; b ??= "";
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                string na = a[si..i].TrimStart('0'), nb = b[sj..j].TrimStart('0');
                int c = na.Length != nb.Length ? na.Length.CompareTo(nb.Length) : string.CompareOrdinal(na, nb);
                if (c != 0) return c;
                continue;
            }
            int d = char.ToLowerInvariant(a[i]).CompareTo(char.ToLowerInvariant(b[j]));
            if (d != 0) return d;
            i++; j++;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    void RefreshHierPaths(string filter)
    {
        if (_hierPathList == null) return;
        var keep = new HashSet<PathViz>();
        foreach (int ix in _hierPathList.GetSelectedItems()) if (ix < _hierPathRows.Count) keep.Add(_hierPathRows[ix]);
        _hierPathList.Clear(); _hierPathRows.Clear();
        var tokens = SearchTokens((filter ?? "").Trim().ToLowerInvariant());
        bool any = (filter ?? "").Trim().Length > 0;
        var all = _pathVizes.Where(p => p?.Data != null).Select(p => (pv: p, type: HierPathType(p))).ToList();
        all.Sort((x, y) =>
        {
            int tx = System.Array.IndexOf(HierPathTypeOrder, x.type), ty = System.Array.IndexOf(HierPathTypeOrder, y.type);
            if (tx < 0) tx = 99; if (ty < 0) ty = 99;
            return tx != ty ? tx.CompareTo(ty) : NaturalCompare(x.pv.Data.name, y.pv.Data.name);
        });
        var byType = new Dictionary<string, int>();
        foreach (var (pv, type) in all)
        {
            byType[type] = byType.GetValueOrDefault(type) + 1;
            string name = pv.Data.name ?? (pv.BlobKind == 1 ? "Ocean path" : "APC path");
            if (any && !SearchMatch($"{name} {type}", tokens)) continue;
            int n = pv.Data.nodes?.Length ?? 0;
            float len = 0; for (int i = 1; i < n; i++) { var a = pv.Data.nodes[i - 1]; var b = pv.Data.nodes[i]; len += Mathf.Sqrt((a.x - b.x) * (a.x - b.x) + (a.z - b.z) * (a.z - b.z)); }
            _hierPathRows.Add(pv);
            int row = _hierPathList.AddItem($"{name}   {type} · {n} nodes");
            _hierPathList.SetItemTooltip(row, $"{name}\ntype: {type}\nnodes: {n}   length: {(len >= 1000 ? $"{len / 1000:0.0} km" : $"{len:0} m")}   width: {pv.Data.width:0.#} m\nclick: select in Path Tools and frame it · Ctrl/Shift+click: add to the selection");
            if (keep.Contains(pv)) _hierPathList.Select(row, false);
        }
        int orphan = (_world?.paths?.Count(p => p.nodes == null || p.nodes.Length < 2)) ?? 0;
        string types = string.Join(" · ", HierPathTypeOrder.Concat(byType.Keys.Except(HierPathTypeOrder)).Where(byType.ContainsKey).Select(t => $"{t} {byType[t]}"));
        if (_hierCount != null) { _hierCount.Text = $"{_hierPathRows.Count} of {all.Count} paths{(types.Length > 0 ? "  (" + types + ")" : "")}{(orphan > 0 ? $"  +{orphan} empty" : "")}"; _hierCount.TooltipText = _hierCount.Text.Replace("  (", "\n").Replace(" · ", "\n").TrimEnd(')'); }
        _hierLastSelPath = null;
    }

    void HierSyncPathRow()
    {
        _hierLastSelPath = _selPath;
        int ix = _selPath == null ? -1 : _hierPathRows.IndexOf(_selPath);
        if (ix < 0 || _hierPathList.IsSelected(ix)) return;
        _hierPathList.Select(ix, true);
        _hierPathList.EnsureCurrentIsVisible();
    }

    void HierPathClicked(int ix)
    {
        if (_hierPathList == null || ix < 0 || ix >= _hierPathRows.Count || !_hierPathList.IsSelected(ix)) return;
        var pv = _hierPathRows[ix];
        if (!_pathVizes.Contains(pv)) return;
        if (_pathPanel?.Visible != true) TogglePathPanel();
        SelectPath(pv);
        _hierLastSelPath = pv;
        var b = pv.Bounds;
        if (b.Size.LengthSquared() > 0.01f) FocusEntity(b.GetCenter(), Mathf.Clamp(b.Size.Length() * 0.55f, 30f, 3000f));
        else if (pv.Data.nodes?.Length > 0) { var n = pv.Data.nodes[0]; FocusEntity(new Vector3(n.x, n.y, -n.z), 60f); }
        GD.Print($"[hier] path '{pv.Data.name}' selected + framed");
    }

    int HierSelectAllPaths()
    {
        if (_hierPathList == null) return 0;
        _hierSearch?.ReleaseFocus();
        for (int i = 0; i < _hierPathList.ItemCount; i++) _hierPathList.Select(i, false);
        _hierPathList.GrabFocus();   // Del now deletes the selected rows
        int n = _hierPathList.ItemCount;
        Notify(n == 0 ? "No paths listed to select" : $"Selected {n:N0} path(s) — Delete removes them");
        return n;
    }

    int HierDeleteSelectedPaths()
    {
        var targets = new List<PathViz>();
        if (_hierPathList != null) foreach (int ix in _hierPathList.GetSelectedItems()) if (ix < _hierPathRows.Count && _pathVizes.Contains(_hierPathRows[ix])) targets.Add(_hierPathRows[ix]);
        if (targets.Count == 0 && _selPath != null) targets.Add(_selPath);
        if (targets.Count == 0) { Notify("No paths selected to delete"); return 0; }
        if (CoopViewOnly) { Notify("You are view-only in this co-op session", LogWarn); return 0; }
        var ops = new List<IUndoable>();
        if (_selPath != null && targets.Contains(_selPath)) DeselectPath();
        foreach (var pv in targets)
        {
            int kind = pv.BlobKind;
            int idx = kind == 0 ? _world.paths.IndexOf(pv.Data) : -1;
            _pathVizes.Remove(pv);
            if (kind == 1) { if (_oceanViz == pv) _oceanViz = null; _oceanDirty = true; }
            else if (kind == 2) { _apcVizes.Remove(pv); _apcDirty = true; }
            else _world.paths.Remove(pv.Data);
            if (GodotObject.IsInstanceValid(pv.Mesh) && pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh);
            ops.Add(new DeletePathOp(this, pv, kind, idx));
        }
        _hierPathList?.DeselectAll();
        Push(ops.Count == 1 ? ops[0] : new CompositeOp($"delete {ops.Count} paths", ops));
        UpdatePathStatus();
        GD.Print($"[hier] deleted {ops.Count} path(s) pathsNow={_world?.paths?.Count} undo={_undoTop}/{_undoStack.Count}");
        Notify($"Deleted {ops.Count:N0} path(s) — Ctrl+Z undoes");
        return ops.Count;
    }

    // ---- verifier: auto refresh after delete / undo / redo in both views, paths view counts, Select All + Del, view memory ----
    string _hierarchyLiveResult;

    async Task HierarchyLiveFrames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }

    async Task HierarchyLiveAsync()
    {
        var f = new List<string>(); var info = new List<string>();
        try
        {
            if (_hier == null) BuildHierarchy();
            _hier.Visible = true; _hierSearch.Text = "";
            HierSetView(0, false); _hierFilterMode = 0; _hierSortMode = 0;
            await HierarchyLiveFrames(2);
            int live0 = instances.Count(i => !i.Deleted);
            int rows0 = _hierList.ItemCount;
            if (rows0 == 0 || live0 == 0) f.Add($"no prefabs to test (rows={rows0} live={live0})");
            HierSelectAll(); DeleteSelected();   // what Select All + the Del key do (no explicit refresh)
            await HierarchyLiveFrames(2);
            int rows1 = _hierList.ItemCount; string cnt1 = _hierCount.Text;
            if (rows1 != 0) f.Add($"after delete rows={rows1}");
            Undo(); await HierarchyLiveFrames(2);
            int rows2 = _hierList.ItemCount;
            if (rows2 != rows0) f.Add($"after undo rows={rows2} want {rows0}");
            Redo(); await HierarchyLiveFrames(2);
            if (_hierList.ItemCount != 0) f.Add($"after redo rows={_hierList.ItemCount}");
            Undo(); await HierarchyLiveFrames(2);
            info.Add($"prefabs rows {rows0}->{rows1} ('{cnt1}')->undo {rows2}->redo/undo {_hierList.ItemCount} build {_hierBuildMs:0.0} ms for {instances.Count} inst");
            // co-op style change (no undo push): poll picks it up within 0.5 s
            var victim = instances.FirstOrDefault(i => !i.Deleted && i.Node != null && i.Node.IsInsideTree());
            if (victim != null)
            {
                string c0 = _hierCount.Text;
                var parent = victim.Node.GetParent(); victim.Deleted = true; parent.RemoveChild(victim.Node);
                await HierarchyLiveFrames(45);
                string c = _hierCount.Text;
                victim.Deleted = false; parent.AddChild(victim.Node);
                await HierarchyLiveFrames(45);
                if (c == c0 || _hierCount.Text != c0) f.Add($"remote delete not picked up: '{c0}' -> '{c}' -> '{_hierCount.Text}'");
                info.Add($"remote change '{c0}' -> '{c}' -> '{_hierCount.Text}'");
            }
            // paths: one of each type
            int types = 0;
            foreach (var (t, k) in new[] { ("Road", 0), ("River", 1), ("Rail", 2), ("Powerline", 3), ("APC", 5), ("Ocean", 4) })
            {
                if (t == "Ocean" && _oceanViz != null) continue;
                StartNewPath(); SetPathType(k);
                float o = -300 + types * 80;
                for (int i = 0; i < 4; i++) { float x = o + i * 15, z = -200 + i * 120; _draftNodes.Add(new RustBuild.MapIO.VectorData { x = x, y = SampleTerrain(x, -z), z = z }); }
                UpdateDraftMesh(); FinishNewPath(); types++;
            }
            DeselectPath();
            _hierTabs.CurrentTab = 1;   // TabChanged → view switch
            await HierarchyLiveFrames(2);
            int expect = _pathVizes.Count, worldPaths = _world.paths.Count(p => p.nodes != null && p.nodes.Length >= 2);
            int blobs = _apcVizes.Count + (_oceanViz != null ? 1 : 0);
            int prow = _hierPathList.ItemCount;
            if (!_hierPathList.Visible || _hierList.Visible) f.Add("paths list not shown");
            if (prow != expect || prow != worldPaths + blobs) f.Add($"path rows={prow} vizes={expect} world={worldPaths}+blob {blobs}");
            var typesListed = string.Join(",", _hierPathRows.Select(p => HierPathType(p)).Distinct());
            info.Add($"paths rows={prow} (world {worldPaths} + blob {blobs}) types={typesListed} '{_hierCount.Text}'");
            _hierSearch.Text = "powerline"; RefreshHierarchy("powerline");
            int railRows = _hierPathList.ItemCount, railWant = _pathVizes.Count(p => $"{p.Data.name} {HierPathType(p)}".ToLowerInvariant().Contains("powerline"));
            if (railRows != railWant || railRows == 0) f.Add($"search powerline rows={railRows} want {railWant}");
            _hierSearch.Text = ""; RefreshHierarchy("");
            HierPathClicked(-1);
            _hierPathList.Select(0, true); HierPathClicked(0);
            if (_selPath != _hierPathRows[0]) f.Add("click did not select the path");
            if (_pathPanel?.Visible != true) f.Add("Path Tools not opened");
            await HierarchyLiveFrames(2);
            int u0 = _undoTop;
            HierSelectAllPaths();
            if (_hierPathList.GetSelectedItems().Length != prow) f.Add($"select all {_hierPathList.GetSelectedItems().Length}/{prow}");
            _hierPathList.EmitSignal(Control.SignalName.GuiInput, new InputEventKey { Keycode = Key.Delete, PhysicalKeycode = Key.Delete, Pressed = true });
            await HierarchyLiveFrames(2);
            int pAfter = _world.paths.Count, vAfter = _pathVizes.Count, rAfter = _hierPathList.ItemCount;
            if (pAfter != 0 || vAfter != 0 || rAfter != 0 || _apcVizes.Count != 0 || _oceanViz != null) f.Add($"after delete paths={pAfter} viz={vAfter} rows={rAfter}");
            if (_undoTop != u0 + 1) f.Add($"undo steps {_undoTop - u0}");
            Undo(); await HierarchyLiveFrames(2);
            int pUndo = _hierPathList.ItemCount;
            if (pUndo != prow || _pathVizes.Count != expect || _world.paths.Count(p => p.nodes != null && p.nodes.Length >= 2) != worldPaths) f.Add($"after undo rows={pUndo} viz={_pathVizes.Count}");
            Redo(); await HierarchyLiveFrames(2);
            if (_hierPathList.ItemCount != 0) f.Add($"after redo rows={_hierPathList.ItemCount}");
            Undo(); await HierarchyLiveFrames(2);
            info.Add($"paths delete {prow}->{rAfter} (one undo step) ->undo {pUndo} ->redo/undo {_hierPathList.ItemCount}");
            // view memory
            var cf = new ConfigFile(); SavePrefsHierLive(cf);
            if ((long)cf.GetValue("hier", "view", -1L) != 1) f.Add("view not saved");
            cf.SetValue("hier", "view", 0L); LoadPrefsHierLive(cf);
            if (_hierView != 0 || !_hierList.Visible || _hierTabs.CurrentTab != 0) f.Add("view not restored");
            SavePrefs();   // shared prefs back to the default view
        }
        catch (System.Exception ex) { f.Add("exception " + ex.Message); }
        _hierarchyLiveResult = (f.Count == 0 ? "ok " : "FAIL " + string.Join("; ", f) + " | ") + string.Join(" | ", info);
        GD.Print("[hierarchy] " + _hierarchyLiveResult);
    }
}
