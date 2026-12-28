using Godot;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// freeze23.
// Causes found (1500-piece group of mine tunnels, 7500 effects): every selected prefab's particle effects were built and
// started in one frame (4–5 s) and then simulated every frame (frames 250 → 1300 ms); ExpandGroup tested membership with
// List.Contains (O(n²): 20 000 PNG cubes ≈ 200 M compares); the selection boxes were measured 1500 per frame regardless of
// cost. Now: a big selection plays only the effects nearest the camera (re-picked as the camera moves); group expansion is
// one set lookup per member; boxes are measured within a time budget per frame.
// Long tasks: work split over frames (LongYield) with a "This is taking a long time" panel after 2 s that never blocks
// the editor: progress, OK (keep going, hide it) and Cancel (stop and roll back what the task did).
//   var t = LongBegin("Selecting 5000 prefabs", onCancel: () => …);
//   for (…) { …; LongReport(t, i / (float)n); await LongYield(t); if (t.Cancelled) break; }
//   LongEnd(t);
public partial class Main
{
    // ---------------------------------------------------------------- effects of big selections
    const int FzFxMaxPlay = 48;
    HashSet<FxMarker> _fzFxAllow;
    Vector3 _fzFxCam; double _fzFxAt;

    // FxTick hook after FxSelRebuild: with more than FzFxMaxPlay effects under the selection only the nearest ones play.
    void FzFxPlan()
    {
        _fzFxAllow = null; _fzFxBuilds = 0; _fzFxMore = false;
        if (!_fxEnabled || (_fxSelRoots.Count == 0 && !_fxLive) || _cam == null) return;
        var cp = _cam.GlobalPosition;
        var cand = new List<(float d, FxMarker m)>();
        foreach (var m in _fxMarkers)
            if (GodotObject.IsInstanceValid(m.Node) && m.Node.IsInsideTree()
                && (_fxSelRoots.Count > 0 && FxUnderSelection(m.Node) || _fxLive && m.Node.IsVisibleInTree() && FxLiveNear(m.Node, FxLiveDist + FxLiveRadius(m))))
                cand.Add((m.Node.GlobalPosition.DistanceSquaredTo(cp), m));
        if (cand.Count <= FzFxMaxPlay && !_fxLive) return;
        cand.Sort((a, b) => a.d.CompareTo(b.d));
        _fzFxAllow = new HashSet<FxMarker>();
        for (int i = 0; i < Math.Min(FzFxMaxPlay, cand.Count); i++) _fzFxAllow.Add(cand[i].m);
        _fzFxCam = cp; _fzFxAt = Time.GetTicksMsec() / 1000.0;
    }

    // Effects that still have to be built start a few per frame (building 48 at once was a 1.5 s frame); the rest next frames.
    const int FzFxBuildsPerFrame = 6; const double FzFxBuildMs = 10;
    readonly System.Diagnostics.Stopwatch _fzFxSw = new();
    int _fzFxBuilds; bool _fzFxMore;
    bool FzFxWant(FxMarker m)
    {
        if (!(_fzFxAllow != null ? _fzFxAllow.Contains(m) : FxUnderSelection(m.Node))) return false;
        if (m.Playing || (m.Gp != null && GodotObject.IsInstanceValid(m.Gp))) return true;
        if (_fzFxBuilds == 0) _fzFxSw.Restart();
        if (_fzFxBuilds >= FzFxBuildsPerFrame || _fzFxSw.Elapsed.TotalMilliseconds > FzFxBuildMs) { _fzFxMore = true; return m.Playing; }
        _fzFxBuilds++;
        return true;
    }

    // FxTick hook: the camera moved 20 m since the nearest effects were picked → pick again (at most twice a second).
    void FzFxRecheck()
    {
        if (_fzFxMore) { _fzFxMore = false; _fxSelRoots.Clear(); _fxForce = true; return; }   // more effects to start: next batch this frame
        if (_fzFxAllow == null || _cam == null) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now - _fzFxAt < 0.5 || _cam.GlobalPosition.DistanceSquaredTo(_fzFxCam) < 400f) return;
        _fzFxAt = now;
        _fxSelRoots.Clear(); _fxForce = true;   // FxSelChanged → rebuild + FzFxPlan this frame
    }

    // a big effect (mountain fog) plays when the camera is within its own radius too; unparsed specs count as small
    float FxLiveRadius(FxMarker m) => m.Spec?.Ok == true ? m.Spec.Radius0 * FxColScale(m.Node.GlobalTransform.Basis).Length() * 0.58f : 0f;

    // ---------------------------------------------------------------- group expansion
    bool FzExpandGroup(Inst ins)
    {
        var have = new HashSet<Inst>(_selection);
        int gid = ins.GroupId;
        foreach (var i in instances)
        {
            if (i.GroupId != gid || i == ins || i.Deleted || i.Node == null || !i.Node.IsInsideTree()) continue;
            if (have.Add(i)) _selection.Add(i);
        }
        return true;
    }

    // ---------------------------------------------------------------- long tasks
    public sealed class LongTask
    {
        public string Title, Text = "";
        public volatile float Frac = -1f;   // < 0 = unknown
        public bool Cancelled, Hidden, Ended;
        public Action OnCancel;             // roll back (main thread), run once by Cancel
        internal ulong StartMs;
    }

    readonly List<LongTask> _longTasks = new();
    const ulong LongShowAfterMs = 2000;
    const double LongBudgetMs = 8.0;
    CanvasLayer _ltLayer; PanelContainer _ltPanel; Label _ltTask, _ltText, _ltTime; ProgressBar _ltBar; Button _ltOk, _ltCancel;
    LongTask _ltShown;
    ServerSpawnsTicker _ltTicker;
    long _ltFrameStart = System.Diagnostics.Stopwatch.GetTimestamp();

    public LongTask LongBegin(string title, Action onCancel = null)
    {
        LongEnsure();
        var t = new LongTask { Title = title, OnCancel = onCancel, StartMs = Time.GetTicksMsec() };
        _longTasks.Add(t);
        GD.Print($"[longtask] {title}");
        return t;
    }

    public void LongReport(LongTask t, float frac, string text = null) { if (t == null) return; t.Frac = frac; if (text != null) t.Text = text; }

    public void LongEnd(LongTask t)
    {
        if (t == null || t.Ended) return;
        t.Ended = true;
        _longTasks.Remove(t);
        GD.Print($"[longtask] {t.Title} {(t.Cancelled ? "cancelled" : "done")} in {Time.GetTicksMsec() - t.StartMs} ms");
        LongTick();
    }

    public void LongCancel(LongTask t)
    {
        if (t == null || t.Ended || t.Cancelled) return;
        t.Cancelled = true;
        try { t.OnCancel?.Invoke(); } catch (Exception e) { GD.PrintErr("[longtask] rollback: " + e.Message); }
        if (t.OnCancel != null) LongEnd(t);   // ticker-driven tasks end here; loop-driven ones see Cancelled and end themselves
    }

    // Time used in this frame by long-task slices (ms since the frame began).
    double LongFrameMs => (System.Diagnostics.Stopwatch.GetTimestamp() - _ltFrameStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    bool LongOverBudget => LongFrameMs > LongBudgetMs;

    // Main-thread loops call this often: once the frame's budget is used it waits for the next frame.
    public async Task LongYield(LongTask t)
    {
        if (!LongOverBudget) return;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    void LongEnsure()
    {
        if (_ltTicker != null) return;
        _ltTicker = new ServerSpawnsTicker { Name = "LongTaskTicker", ProcessPriority = int.MinValue, OnTick = _ => { _ltFrameStart = System.Diagnostics.Stopwatch.GetTimestamp(); LongTick(); } };
        AddChild(_ltTicker);
    }

    void LongBuildUi()
    {
        _ltLayer = new CanvasLayer { Name = "LongTask", Layer = 16, Visible = false };
        AddChild(_ltLayer);
        _ltPanel = new PanelContainer { Name = "LongTaskPanel", CustomMinimumSize = new Vector2(440, 0), MouseFilter = Control.MouseFilterEnum.Stop };
        _ltPanel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.125f, 0.15f, 0.97f), BorderColor = new Color(0.86f, 0.62f, 0.25f),
            BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
            ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 10, ContentMarginBottom = 10,
        });
        _ltLayer.AddChild(_ltPanel);
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6); _ltPanel.AddChild(vb);
        var top = new HBoxContainer();
        var head = new Label { Text = "This is taking a long time", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        head.AddThemeFontSizeOverride("font_size", 15);
        _ltTime = new Label { Modulate = new Color(1, 1, 1, 0.6f) };
        top.AddChild(head); top.AddChild(_ltTime); vb.AddChild(top);
        _ltTask = new Label { ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(410, 0) };
        vb.AddChild(_ltTask);
        _ltBar = new ProgressBar { MinValue = 0, MaxValue = 100, CustomMinimumSize = new Vector2(410, 18) };
        _ltBar.AddThemeStyleboxOverride("fill", new StyleBoxFlat { BgColor = new Color(0.86f, 0.42f, 0.18f), CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
        _ltBar.AddThemeStyleboxOverride("background", new StyleBoxFlat { BgColor = new Color(0.06f, 0.07f, 0.09f), CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
        vb.AddChild(_ltBar);
        _ltText = new Label { ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(410, 0), Modulate = new Color(1, 1, 1, 0.75f),
            Text = "The editor keeps working meanwhile." };
        vb.AddChild(_ltText);
        var bb = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End }; bb.AddThemeConstantOverride("separation", 8);
        _ltOk = new Button { Text = "OK", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(80, 0), TooltipText = "Keep going in the background and hide this message" };
        _ltOk.Pressed += () => { if (_ltShown != null) _ltShown.Hidden = true; LongTick(); };
        _ltCancel = new Button { Text = "Cancel", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(80, 0), TooltipText = "Stop and undo what it did so far" };
        _ltCancel.Pressed += () => LongCancel(_ltShown);
        bb.AddChild(_ltOk); bb.AddChild(_ltCancel); vb.AddChild(bb);
    }

    // Every frame: show the oldest long task that has run for 2 s and was not hidden with OK.
    void LongTick()
    {
        ulong now = Time.GetTicksMsec();
        LongTask show = null;
        foreach (var t in _longTasks) if (!t.Hidden && !t.Cancelled && now - t.StartMs >= LongShowAfterMs) { show = t; break; }
        _ltShown = show;
        if (show == null) { if (_ltLayer != null && _ltLayer.Visible) _ltLayer.Visible = false; return; }
        if (_ltLayer == null) LongBuildUi();
        _ltTask.Text = show.Title;
        _ltText.Text = string.IsNullOrEmpty(show.Text) ? "The editor keeps working meanwhile." : show.Text;
        float f = show.Frac;
        _ltBar.Indeterminate = f < 0f; _ltBar.ShowPercentage = f >= 0f;
        if (f >= 0f) _ltBar.Value = Mathf.Clamp(f, 0f, 1f) * 100.0;
        _ltTime.Text = $"{(now - show.StartMs) / 1000.0:0} s";
        var vs = GetViewport().GetVisibleRect().Size;
        var sz = _ltPanel.GetCombinedMinimumSize();
        _ltPanel.Size = sz;
        _ltPanel.Position = new Vector2(Mathf.Round((vs.X - sz.X) * 0.5f), 96f);
        if (!_ltLayer.Visible) _ltLayer.Visible = true;
    }

    // ---------------------------------------------------------------- big selections (SelMulti.cs hooks)
    LongTask _fzSelTask;
    List<Inst> _fzSelPrev = new(); Inst _fzSelPrevPrim;
    const int FzSelTaskMin = 200;

    // SelMultiTick hook: per-frame time budget for measuring boxes (was a fixed 1500 per frame).
    bool FzSmBudgetHit(long t0)
    {
        if (_fzSlowUs > 0) { long w = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(_fzSlowUs * System.Diagnostics.Stopwatch.Frequency / 1e6); while (System.Diagnostics.Stopwatch.GetTimestamp() < w) { } }
        return (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency > LongBudgetMs;
    }
    double _fzSlowUs;   // verifier: simulated cost per measured prefab

    // SelMultiReset hook (before the box list is rebuilt for a new selection): the old selection is what Cancel restores.
    void FzSelReset()
    {
        if (_fzSelTask != null && !_fzSelTask.Ended) { var t = _fzSelTask; _fzSelTask = null; t.OnCancel = null; LongEnd(t); }
        if (_smList.Count > 0) { _fzSelPrev = new List<Inst>(_smList); _fzSelPrevPrim = _smPrim; }
        else if (_fzPrevSmall != null) { _fzSelPrev = _fzPrevSmall; _fzSelPrevPrim = _fzPrevSmallPrim; }
    }

    // SelMultiTick hook after measuring: progress of a big selection; finished → the task ends.
    void FzSelProgress(int n)
    {
        if (n < FzSelTaskMin) return;
        if (_smMeasured >= n) { if (_fzSelTask != null) { LongEnd(_fzSelTask); _fzSelTask = null; } return; }
        if (_fzSelTask == null)
        {
            var prev = _fzSelPrev; var prim = _fzSelPrevPrim;
            _fzSelTask = LongBegin($"Selecting {n} prefabs", () => FzSelRollback(prev, prim));
        }
        LongReport(_fzSelTask, _smMeasured / (float)n, $"{_smMeasured} / {n} ready — you can keep working");
    }

    void FzSelRollback(List<Inst> prev, Inst prim)
    {
        _fzSelTask = null;
        _selection.Clear();
        foreach (var i in prev) if (InstAlive(i)) _selection.Add(i);
        if (!InstAlive(prim) || !_selection.Contains(prim)) prim = _selection.Count > 0 ? _selection[^1] : null;
        SetPrimaryBox(prim);
        if (_status != null) _status.Text = "Selection cancelled.";
        GD.Print($"[longtask] selection rolled back to {_selection.Count}");
    }

    // SelMultiTick hook (start of the frame's tick): the last small selection (≤ 64) is what a click on a big group rolls back to.
    List<Inst> _fzPrevSmall; Inst _fzPrevSmallPrim;
    void FzTrackSmall()
    {
        if (_selection.Count > 64) return;
        if (_fzPrevSmall != null && _fzPrevSmallPrim == _selected && _fzPrevSmall.Count == _selection.Count)
        {
            bool same = true;
            for (int i = 0; i < _selection.Count && same; i++) same = _fzPrevSmall[i] == _selection[i];
            if (same) return;
        }
        _fzPrevSmall = new List<Inst>(_selection); _fzPrevSmallPrim = _selected;
    }
}
