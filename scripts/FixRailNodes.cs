using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Tools ▸ Map ▸ Fix Rail Nodes…: lists every rail path and the two endpoints the game joins rails at (< 0.1 m apart,
// CollateTrainTracks). A path with a loose end is not connected to another rail path or to a rail end inside a placed
// prefab (trayard / station / tunnel / track piece). Apply picks the first and last node of every such path and uses
// "Snap to nearest rail node" (PathRailSnap.cs) within the configured distance (5 m by default, remembered), aligning
// the last segment where needed. One undo step for the whole run.
public partial class Main
{
    const float FrnJoinedEpsilon = 0.1f;   // the game's TrainTrackSpline ends join when they are this close
    PanelContainer _frnWin;
    Tree _frnTree;
    Label _frnInfo, _frnStatus, _frnHint;
    SpinBox _frnDistSpin;
    Button _frnApplyBtn, _frnCheckBtn;
    readonly List<FrnRow> _frnRows = new();
    float _frnDist = 5f;
    bool _frnSync, _frnTickOn;
    long _frnSig;
    double _frnNextCheck;

    sealed class FrnEnd
    {
        public bool Joined, CanFix;
        public float Nearest;
        public RailEnd Candidate;
        public string Text = "";
    }

    sealed class FrnRow
    {
        public PathViz Pv;
        public FrnEnd First, Last;
    }

    void FixRailNodesOpen()
    {
        if (_frnWin == null) BuildFixRailNodesWindow();
        _frnWin.Visible = true;
        _frnWin.MoveToFront();
        FrnRefresh(true);
    }

    void BuildFixRailNodesWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _frnWin = new PanelContainer { Name = "FixRailNodesWindow", Position = new Vector2(70, 118), CustomMinimumSize = new Vector2(760, 0), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 7);
        _frnWin.AddChild(vb);

        _frnHint = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(740, 0),
            Modulate = new Color(0.88f, 0.94f, 1f),
            Text = "Rail paths and their ends. A joined end is within 0.1 m of another rail path's node or a rail end inside a placed prefab. Apply snaps the first and last node of every loose path onto the nearest rail end within the distance below (and turns the last segment onto its direction).",
        };
        vb.AddChild(_frnHint);

        _frnInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(740, 0), Modulate = new Color(0.85f, 0.88f, 0.92f) };
        _frnInfo.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_frnInfo);

        _frnTree = new Tree
        {
            HideRoot = true, Columns = 4, ColumnTitlesVisible = true, SelectMode = Tree.SelectModeEnum.Row,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(740, 300), FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Every rail path and the state of its first / last node. Click a row to select the path.",
        };
        _frnTree.AddThemeFontSizeOverride("font_size", 13);
        string[] titles = { "Rail path", "Nodes", "First node", "Last node" };
        int[] widths = { 260, 56, 172, 172 };
        for (int c = 0; c < titles.Length; c++)
        {
            _frnTree.SetColumnTitle(c, titles[c]);
            _frnTree.SetColumnTitleAlignment(c, HorizontalAlignment.Left);
            _frnTree.SetColumnCustomMinimumWidth(c, widths[c]);
            _frnTree.SetColumnExpand(c, c == 0);
            _frnTree.SetColumnExpandRatio(c, c == 0 ? 2 : 1);
            _frnTree.SetColumnClipContent(c, true);
        }
        _frnTree.ItemSelected += () => FrnSelectRow(_frnTree.GetSelected());
        vb.AddChild(_frnTree);

        var dr = new HBoxContainer(); dr.AddThemeConstantOverride("separation", 7);
        dr.AddChild(new Label { Text = "Snap distance", TooltipText = "How far Apply may look for the nearest rail node or prefab rail end. Raise it to fix a bigger gap." });
        _frnDistSpin = new SpinBox
        {
            Name = "FixRailDistance", MinValue = 0.1, MaxValue = 1000, Step = 0.1, Value = _frnDist, Suffix = " m",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(120, 0),
            TooltipText = "Nearest rail node / prefab rail end must be within this distance to be snapped. 5 m by default.",
        };
        _frnDistSpin.ValueChanged += x =>
        {
            if (_frnSync) return;
            _frnDist = Mathf.Clamp((float)x, 0.1f, 1000f);
            SavePrefs();   // remember the distance with the other settings
            FrnRefresh(true);
        };
        dr.AddChild(_frnDistSpin);
        vb.AddChild(dr);

        var actions = new HBoxContainer(); actions.AddThemeConstantOverride("separation", 7);
        _frnCheckBtn = new Button { Text = "Check again", FocusMode = Control.FocusModeEnum.None, TooltipText = "Re-check every rail path's ends now." };
        _frnCheckBtn.Pressed += () => FrnRefresh(true);
        actions.AddChild(_frnCheckBtn);
        _frnApplyBtn = new Button
        {
            Text = "Apply", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Snap the first and last node of every rail path whose ends aren't joined to another rail path or prefab rail end, using the distance above (one undo step).",
        };
        _frnApplyBtn.Pressed += FrnApply;
        actions.AddChild(_frnApplyBtn);
        var close = new Button { Text = "Close", FocusMode = Control.FocusModeEnum.None };
        close.Pressed += () => _frnWin.Visible = false;
        actions.AddChild(close);
        vb.AddChild(actions);

        _frnStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(740, 0), Modulate = new Color(1f, 0.78f, 0.35f), Text = "Ready." };
        _frnStatus.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_frnStatus);

        var help = new Label
        {   // keep this as the last row of the window: it explains the one non-obvious rule
            Text = "A loose end means the game would not join that rail: there is no matching rail node or prefab rail end at the same position. Apply only moves endpoints; interior nodes stay as they are. Ctrl+Z undoes the whole run.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(740, 0), Modulate = new Color(1f, 1f, 1f, 0.65f),
        };
        help.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(help);

        _uiLayer.AddChild(_frnWin);
        MakeFloating(_frnWin, "Fix Rail Nodes", 760, 0);
        if (!_frnTickOn) { _frnTickOn = true; GetTree().ProcessFrame += FrnTick; }
    }

    // Settings.cs: Preferences remembers the Fix Rail Nodes distance.
    void FrnLoadPrefs(ConfigFile cf) => _frnDist = Mathf.Clamp((float)(double)cf.GetValue("tools", "fixRailDistance", 5.0), 0.1f, 1000f);

    void FrnSavePrefs(ConfigFile cf) => cf.SetValue("tools", "fixRailDistance", (double)_frnDist);

    void FrnTick()
    {
        if (_frnWin == null || !IsInstanceValid(_frnWin) || !_frnWin.Visible) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _frnNextCheck) return;
        _frnNextCheck = now + 1.5;
        FrnRefresh(false);
    }

    List<PathViz> FrnRails()
    {
        return _pathVizes
            .Where(p => p?.BlobKind == 0 && PathTypeOf(p) == "Rail" && p.Data?.nodes is { Length: >= 2 })
            .OrderBy(p => p.Data.name ?? "", StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Nearest rail candidate for an end, even beyond the configured snap reach, so the list can say how far away it is.
    FrnEnd FrnCheckEnd(PathViz pv, int ni)
    {
        var n = pv.Data.nodes[ni];
        var p = NodeU(n);
        RailEnd best = null; float bd = float.MaxValue;
        foreach (var e in RailEnds(pv, ni))
        {
            float d = e.Pos.DistanceTo(p);
            if (d < bd) { bd = d; best = e; }
        }
        var r = new FrnEnd { Nearest = best == null ? float.PositiveInfinity : bd, Candidate = best };
        r.Joined = best != null && bd <= FrnJoinedEpsilon;
        r.CanFix = !r.Joined && best != null && bd <= _frnDist;
        r.Text = r.Joined ? $"joined to {(best.Prefab ? "prefab rail end" : "another rail path")} {best.What}"
                : best == null ? "no rail end"
                : $"loose, nearest {best.What} {bd:0.00} m";
        return r;
    }

    List<FrnRow> FrnCheckAll(out int looseEnds, out int loosePaths, out int fixableEnds)
    {
        var rails = FrnRails();
        var rows = new List<FrnRow>(rails.Count);
        looseEnds = 0; loosePaths = 0; fixableEnds = 0;
        foreach (var pv in rails)
        {
            var first = FrnCheckEnd(pv, 0);
            var lastEnd = FrnCheckEnd(pv, pv.Data.nodes.Length - 1);
            var row = new FrnRow { Pv = pv, First = first, Last = lastEnd };
            rows.Add(row);
            if (!first.Joined) looseEnds++;
            if (!lastEnd.Joined) looseEnds++;
            if (!first.Joined || !lastEnd.Joined) loosePaths++;
            if (first.CanFix) fixableEnds++;
            if (lastEnd.CanFix) fixableEnds++;
        }
        return rows;
    }

    long FrnSig()
    {
        long h = 17;
        foreach (var pv in _pathVizes)
        {
            if (pv?.Data?.nodes == null) continue;
            h = h * 31 + (long)pv.Data.nodes.Length;
            foreach (var n in pv.Data.nodes) h = h * 31 + n.x.GetHashCode() * 3 + n.y.GetHashCode() * 5 + n.z.GetHashCode() * 7;
        }
        return h * 31 + _undoTop * 17 + instances.Count * 13 + _pathVizes.Count * 7;
    }

    void FrnRefresh(bool force)
    {
        if (_frnTree == null || !IsInstanceValid(_frnTree)) return;
        long sig = FrnSig() ^ (long)(_frnDist * 10000f);
        if (!force && sig == _frnSig) return;
        _frnSig = sig;

        _frnSync = true;   // avoid the distance's ValueChanged when the spin catches up
        try
        {
            _frnRows.Clear();
            _frnTree.Clear();
            if (_world?.paths == null)
            {
                _frnInfo.Text = "No map open. Open a Rust map first.";
                _frnApplyBtn.Disabled = true;
                _frnStatus.Text = "Waiting for a map.";
                _frnDistSpin.Value = _frnDist;
                return;
            }

            var rows = FrnCheckAll(out int looseEnds, out int loosePaths, out int fixableEnds);
            _frnRows.AddRange(rows);
            var root = _frnTree.CreateItem();
            foreach (var (row, ix) in _frnRows.Select((r, i) => (r, i)))
            {
                var nodes = row.Pv.Data.nodes.Length;
                var it = _frnTree.CreateItem(root);
                it.SetText(0, row.Pv.Data.name ?? "(rail)");
                it.SetText(1, nodes.ToString("N0"));
                it.SetText(2, FrnStatusShort(row.First) + (row.First.Joined ? "  ✓" : ""));
                it.SetText(3, FrnStatusShort(row.Last) + (row.Last.Joined ? "  ✓" : ""));
                it.SetMetadata(0, ix);
                it.SetTooltipText(0, $"{row.Pv.Data.name}\n{nodes:N0} nodes\nFirst: {row.First.Text}\nLast: {row.Last.Text}");
                Color c = row.First.Joined ? new Color(0.45f, 0.95f, 0.55f) : row.First.CanFix ? new Color(1f, 0.72f, 0.2f) : new Color(1f, 0.45f, 0.4f);
                it.SetCustomColor(2, c); it.SetTooltipText(2, row.First.Text);
                Color c2 = row.Last.Joined ? new Color(0.45f, 0.95f, 0.55f) : row.Last.CanFix ? new Color(1f, 0.72f, 0.2f) : new Color(1f, 0.45f, 0.4f);
                it.SetCustomColor(3, c2); it.SetTooltipText(3, row.Last.Text);
            }

            if (rows.Count == 0) _frnInfo.Text = "No rail paths on this map.";
            else _frnInfo.Text = $"{rows.Count:N0} rail paths. {(loosePaths == 0 ? "Every end is connected to another rail path or a prefab rail end." : $"{loosePaths:N0} aren't connected to another rail path / prefab rail end: {looseEnds:N0} loose end(s), {fixableEnds:N0} within the {_frnDist:0.#} m snap distance.")}";
            _frnApplyBtn.Disabled = loosePaths == 0;
            _frnApplyBtn.TooltipText = loosePaths == 0 ? "Nothing to fix: every rail end is already joined." : $"Snap the first and last node of {loosePaths:N0} rail path(s) with loose ends ({looseEnds:N0} loose end(s)).";
            _frnDistSpin.Value = _frnDist;
        }
        finally { _frnSync = false; }
    }

    static string FrnStatusShort(FrnEnd e) =>
        e.Joined ? "joined" : e.Candidate == null ? "none" : $"loose {e.Nearest:0.00} m";

    void FrnSelectRow(TreeItem it)
    {
        if (it == null || _frnSync) return;
        int ix = it.GetMetadata(0).AsInt32();
        if (ix < 0 || ix >= _frnRows.Count) return;
        var pv = _frnRows[ix].Pv;
        if (_pathVizes.Contains(pv)) SelectPath(pv);
    }

    // Apply: select each loose path's first and last node (the same Nodes-tab Snap to nearest rail node uses), snap them
    // within the window's distance, then push one composite undo step for the whole run.
    void FrnApply()
    {
        if (_world?.paths == null) { _frnStatus.Text = "Open a Rust map first."; return; }
        var rows = FrnCheckAll(out int looseEnds, out int loosePaths, out _);
        if (loosePaths == 0) { _frnStatus.Text = "Nothing to fix: every rail end is already joined."; FrnRefresh(true); return; }

        var ops = new List<IUndoable>();
        int fixedPaths = 0, fixedEnds = 0, foundEnds = 0, missedEnds = 0;
        var oldSelPath = _selPath; var oldSelNode = _selNode; var oldPedSel = new List<int>(_pedSel);
        PathViz lastSel = null; int lastNode = -1;
        foreach (var row in rows)
        {
            if (row.First.Joined && row.Last.Joined) continue;
            var pv = row.Pv; var pd = pv.Data; int cnt = pd.nodes.Length;
            if (_selPath != pv) SelectPath(pv);   // the "Snap to nearest rail node" UI needs the path selected
            var before = CloneNodes(pd.nodes);
            var after = CloneNodes(pd.nodes);
            bool aS = pd.start, aE = pd.end;
            int endsTried = 0;
            for (int e = 0; e < 2; e++)
            {
                int ni = e == 0 ? 0 : cnt - 1;
                if (cnt == 1) break;   // no rails have fewer than 2 nodes here, but keep the guard
                // the "select first node, snap; select last node, snap" sequence
                _selNode = ni; _pedSel.Clear(); _pedSel.Add(ni);
                lastSel = pv; lastNode = ni;
                bool sFlag = aS, eFlag = aE;
                if (!RailSnapInto(pv, ni, after, _frnDist, true, ref sFlag, ref eFlag, out _, out _, out _))
                {
                    missedEnds++;
                    continue;
                }
                aS = sFlag; aE = eFlag;
                endsTried++; foundEnds++;
            }
            if (endsTried == 0) continue;
            // a prefab snap can also set the start / end flag without moving a node, so compare the flags too
            if (PedSameNodes(before, after) && aS == pd.start && aE == pd.end) continue;
            var op = new PathNodesOp(this, pv, "fix rail nodes", before, after, pd.start, pd.end, aS, aE, -1, -1);
            op.DoRedo(); ops.Add(op); fixedPaths++; fixedEnds += endsTried;
        }
        // leave the original path selected when it still exists; otherwise keep the last fixed path selected
        if (oldSelPath != null && _pathVizes.Contains(oldSelPath) && oldSelPath.Mesh != null && GodotObject.IsInstanceValid(oldSelPath.Mesh) && oldSelPath.Mesh.IsInsideTree())
        {
            SelectPath(oldSelPath);
            _selNode = oldSelNode < 0 ? -1 : Math.Min(oldSelNode, oldSelPath.Data.nodes.Length - 1);
            _pedSel.Clear(); foreach (int i in oldPedSel) if (i >= 0 && i < oldSelPath.Data.nodes.Length) _pedSel.Add(i);
        }
        else if (lastSel != null)
        {
            _selPath = lastSel; _selNode = lastNode; _pedSel.Clear(); _pedSel.Add(lastNode);
        }

        if (ops.Count > 0) Push(ops.Count == 1 ? ops[0] : new CompositeOp("fix rail nodes", ops));
        string result = ops.Count > 0
            ? $"Snapped {fixedEnds:N0} loose end(s) on {fixedPaths:N0} rail path(s) within {_frnDist:0.#} m{(missedEnds > 0 ? $"; {missedEnds:N0} end(s) had no rail end within the distance" : "")}."
            : foundEnds > 0
                ? $"Found rail ends for {foundEnds:N0} loose end(s), but they were already on that rail and nothing changed."
                : $"Nothing snapped: no rail end within {_frnDist:0.#} m for {looseEnds:N0} loose end(s). Raise Snap distance.";
        _frnStatus.Text = result;
        Notify("Fix Rail Nodes: " + result, ops.Count > 0 ? LogNotice : LogWarn);
        FrnRefresh(true);
    }
}
