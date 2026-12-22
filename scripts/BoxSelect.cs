using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Box (marquee) selection like a standard map editor's drag selection: LMB-drag from empty ground (≥ 10 px) or Alt+drag anywhere draws a
// rectangle; on release every visible, unlocked prefab whose pivot projects inside it is selected. Shift held: added to the
// current selection; Ctrl held: removed from it (v0.14; a modifier that is the box key itself does neither). Then the Box Selection Filter window lists the boxed prefabs by type with checkboxes and a
// "max distance from camera" limit; Apply rebuilds the selection from those filters. Edit ▸ Select ▸ Filter Selection…
// opens the same window for the current selection.
public partial class Main
{
    bool _mqPlain;                 // marquee started by a plain press on empty ground (shown only past MqStartPx)
    const float MqStartPx = 10f;
    bool _mqFilterOn = true;       // prefs [general] boxSelectFilter
    PanelContainer _mqPanel; VBoxContainer _mqRows; Label _mqInfo, _mqRange; SpinBox _mqMaxDist;
    readonly List<Inst> _mqCands = new();
    readonly HashSet<Inst> _mqBase = new();
    readonly Dictionary<string, CheckBox> _mqTypeChk = new();

    // LMB press on nothing (no prefab, no path): start a pending box; without Ctrl/Shift the selection is cleared now (old click behaviour).
    void MarqueePressEmpty(Vector2 p)
    {
        DeselectPath();
        if (MqMode() == MqReplace) Select(null);
        MqEnsureRelay(); EnsureMarqueeRect();
        _marquee = true; _mqPlain = true; _marqueeA = _marqueeB = p;
        _marqueeRect.Visible = false; _marqueeLine.Visible = false; UpdateMarqueeRect();
    }

    // LMB press on a road / river (selected now, as before): a drag past MqStartPx still becomes a box.
    void MarqueePressPath(Vector2 p)
    {
        MqEnsureRelay(); EnsureMarqueeRect();
        _marquee = true; _mqPlain = true; _marqueeA = _marqueeB = p;
        _marqueeRect.Visible = false; _marqueeLine.Visible = false; UpdateMarqueeRect();
    }

    // Easier to see on snow / sand: stronger fill and a 2 px border (Main.EnsureMarqueeRect makes them faint).
    bool _mqStyled;
    void MqStyle()
    {
        if (_mqStyled || _marqueeRect == null) return;
        _mqStyled = true;
        _marqueeRect.Color = new Color(0.35f, 0.65f, 1f, 0.22f);
        _marqueeLine.Width = 2f; _marqueeLine.DefaultColor = new Color(0.75f, 0.9f, 1f, 1f);
    }

    // What a box does to the selection: Ctrl held = remove the boxed prefabs, Shift held = add them, neither = replace.
    // The box key itself (Keyboard Shortcuts ▸ sel.boxmod, Alt by default) never counts as a modifier.
    const int MqReplace = 0, MqAdd = 1, MqRemove = 2;
    int MqMode()
    {
        var bk = KCode(KBKey("sel.boxmod"));
        if (Input.IsKeyPressed(Key.Ctrl) && bk != Key.Ctrl) return MqRemove;
        if (Input.IsKeyPressed(Key.Shift) && bk != Key.Shift) return MqAdd;
        return MqReplace;
    }
    bool MqAdditive() => MqMode() != MqReplace;

    void MarqueeTick()
    {
        MqStyle();
        if (!_marquee || !_mqPlain || _marqueeRect == null || _marqueeRect.Visible) return;
        if ((_marqueeB - _marqueeA).Length() >= MqStartPx) { _marqueeRect.Visible = true; _marqueeLine.Visible = true; UpdateMarqueeRect(); }
    }

    // Release of a box (plain or Alt). Alt-click cycling already ran before this.
    void MarqueeFinish()
    {
        bool plain = _mqPlain; _mqPlain = false;
        if (plain && (_marqueeB - _marqueeA).Length() < MqStartPx) return;   // a click on empty ground: just the deselect
        DeselectPath();   // a box started on a road
        MarqueeSelect(_marqueeA, _marqueeB, MqMode());
    }

    // Prefabs whose pivot projects inside the screen rect: alive, visible, not hidden/locked, in front of the camera, within the far plane.
    List<Inst> MarqueeCandidates(Vector2 a, Vector2 b)
    {
        var lo = new Vector2(Mathf.Min(a.X, b.X), Mathf.Min(a.Y, b.Y));
        var hi = new Vector2(Mathf.Max(a.X, b.X), Mathf.Max(a.Y, b.Y));
        var res = new List<Inst>();
        if (_cam == null) return res;
        var camPos = _cam.GlobalPosition; var camZ = _cam.GlobalTransform.Basis.Z; float far = _cam.Far;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !ins.Node.IsVisibleInTree()) continue;
            if (_hiddenByFilter.Contains(ins) || SelBlocked(ins)) continue;
            var wp = ins.Node.GlobalPosition;
            if ((wp - camPos).Dot(camZ) > -0.05f || (wp - camPos).Length() > far) continue;
            var sp = _cam.UnprojectPosition(wp);
            if (sp.X >= lo.X && sp.X <= hi.X && sp.Y >= lo.Y && sp.Y <= hi.Y) res.Add(ins);
        }
        foreach (var p in _npcProx.Concat(_vehProx))   // NPC spawners / vehicles (EntityProxies.cs: proxies, not in `instances`)
        {
            if (!EntProxyValid(p) || !p.Ins.Node.IsVisibleInTree() || SelBlocked(p.Ins)) continue;
            var wp = p.Ins.Node.GlobalPosition;
            if ((wp - camPos).Dot(camZ) > -0.05f || (wp - camPos).Length() > far) continue;
            var sp = _cam.UnprojectPosition(wp);
            if (sp.X >= lo.X && sp.X <= hi.X && sp.Y >= lo.Y && sp.Y <= hi.Y) res.Add(p.Ins);
        }
        return res;
    }

    void MarqueeSelect(Vector2 a, Vector2 b, bool additive) => MarqueeSelect(a, b, additive ? MqAdd : MqReplace);
    void MarqueeSelect(Vector2 a, Vector2 b, int mode)
    {
        var cands = MarqueeCandidates(a, b);
        if (mode == MqRemove)
        {
            // Ctrl + box: the boxed prefabs leave the selection, the rest stays
            var drop = new HashSet<Inst>(cands);
            var left = _selection.Where(i => InstAlive(i) && !drop.Contains(i)).ToList();
            int removed = _selection.Count(i => InstAlive(i) && drop.Contains(i));
            _selection.Clear(); _selection.AddRange(left);
            if (_selected != null && drop.Contains(_selected)) _selected = left.Count > 0 ? left[^1] : null;
            SetPrimaryBox(left.Count > 0 ? (_selected ?? left[^1]) : null);
            if (left.Count == 0) Select(null);
            RefreshSelCount();
            GD.Print($"[marquee] box remove: boxed={cands.Count} removed={removed} totalSel={_selection.Count}");
            if (_status != null) _status.Text = $"removed {removed} prefab(s) from the selection (total {_selection.Count})";
            return;
        }
        bool additive = mode == MqAdd;
        var keep = additive ? _selection.Where(InstAlive).ToList() : new List<Inst>();
        var set = new HashSet<Inst>(keep);
        _selection.Clear(); _selection.AddRange(keep);
        foreach (var c in cands) if (set.Add(c)) _selection.Add(c);
        SetPrimaryBox(_selection.Count > 0 ? _selection[_selection.Count - 1] : null);
        RefreshSelCount();
        GD.Print($"[marquee] box ({Mathf.Min(a.X, b.X):F0},{Mathf.Min(a.Y, b.Y):F0})-({Mathf.Max(a.X, b.X):F0},{Mathf.Max(a.Y, b.Y):F0}) boxed={cands.Count} additive={additive} totalSel={_selection.Count}");
        if (_status != null) _status.Text = $"box selected {cands.Count} prefab(s)" + (additive ? $" (total {_selection.Count})" : "");
        if (_mqFilterOn && cands.Count > 0) OpenMarqueeFilter(cands, keep, new Rect2(new Vector2(Mathf.Min(a.X, b.X), Mathf.Min(a.Y, b.Y)), (a - b).Abs()));
    }

    // Edit ▸ Select ▸ Filter Selection…
    void OpenSelectionFilter()
    {
        var cur = _selection.Where(InstAlive).ToList();
        if (cur.Count == 0) { if (_status != null) _status.Text = "nothing selected to filter"; return; }
        OpenMarqueeFilter(cur, new List<Inst>(), null);
    }

    void OpenMarqueeFilter(List<Inst> cands, List<Inst> baseSel, Rect2? box)
    {
        if (_mqPanel == null) BuildMarqueeFilter();
        _mqCands.Clear(); _mqCands.AddRange(cands);
        var candSet = new HashSet<Inst>(cands);
        _mqBase.Clear(); foreach (var i in baseSel) if (!candSet.Contains(i)) _mqBase.Add(i);
        _mqTypeChk.Clear();
        foreach (var ch in _mqRows.GetChildren()) { _mqRows.RemoveChild(ch); ch.QueueFree(); }
        foreach (var g in cands.GroupBy(i => PathOf(i) ?? "?").OrderByDescending(g => g.Count()).ThenBy(g => g.Key))
        {
            var cb = new CheckBox { ButtonPressed = true, TooltipText = g.Key, FocusMode = Control.FocusModeEnum.None };
            cb.Toggled += _ => MqRefreshInfo();
            _mqTypeChk[g.Key] = cb;
            _mqRows.AddChild(cb);
        }
        float far = 0f; foreach (var i in cands) far = Mathf.Max(far, MqDist(i));
        _mqMaxDist.SetValueNoSignal(0);
        _mqMaxDist.MaxValue = Mathf.Max(100f, Mathf.Ceil(far / 10f) * 10f + 10f);
        MqRefreshInfo();
        bool wasVisible = _mqPanel.Visible;
        _mqPanel.Visible = true;
        if (!wasVisible) _mqPanel.MoveToFront();
        if (box is Rect2 r) { MqPlaceBeside(r); Callable.From(() => MqPlaceBeside(r)).CallDeferred(); }   // again after layout / position restore
    }

    // Keep the window off the boxed area: right of it, else left, below, above (a position the user chose stays when it is clear).
    void MqPlaceBeside(Rect2 box)
    {
        if (_mqPanel == null || !GodotObject.IsInstanceValid(_mqPanel)) return;
        var vs = GetViewport().GetVisibleRect().Size;
        var min = _mqPanel.GetCombinedMinimumSize();
        var size = new Vector2(Mathf.Max(_mqPanel.Size.X, min.X), Mathf.Max(_mqPanel.Size.Y, min.Y));
        var area = box.Grow(12f);
        if (!new Rect2(_mqPanel.Position, size).Intersects(area)) return;
        float y = Mathf.Clamp(box.Position.Y, 40f, Mathf.Max(40f, vs.Y - size.Y - 8f)), x = Mathf.Clamp(box.Position.X, 8f, Mathf.Max(8f, vs.X - size.X - 8f));
        Vector2[] cands =
        {
            new(area.End.X, y), new(area.Position.X - size.X, y),
            new(x, area.End.Y), new(x, area.Position.Y - size.Y),
        };
        foreach (var c in cands)
            if (c.X >= 8f && c.Y >= 40f && c.X + size.X <= vs.X - 8f && c.Y + size.Y <= vs.Y - 8f) { _mqPanel.Position = c; return; }
    }

    float MqDist(Inst i) => _cam == null || !InstAlive(i) ? 0f : (i.Node.GlobalPosition - _cam.GlobalPosition).Length();

    bool MqPasses(Inst i)
    {
        if (!InstAlive(i) || !i.Node.IsInsideTree()) return false;
        if (!_mqTypeChk.TryGetValue(PathOf(i) ?? "?", out var cb) || !cb.ButtonPressed) return false;
        float md = (float)_mqMaxDist.Value;
        return md <= 0f || MqDist(i) <= md;
    }

    void MqRefreshInfo()
    {
        if (_mqPanel == null) return;
        float md = (float)_mqMaxDist.Value;
        var per = new Dictionary<string, (int all, int inRange)>();   // one pass over the boxed prefabs (was one per type: types × boxed)
        foreach (var i in _mqCands)
        {
            if (!InstAlive(i)) continue;
            string k = PathOf(i) ?? "?"; per.TryGetValue(k, out var c);
            c.all++; if (md <= 0f || MqDist(i) <= md) c.inRange++;
            per[k] = c;
        }
        foreach (var kv in _mqTypeChk)
        {
            per.TryGetValue(kv.Key, out var c);
            string name = System.IO.Path.GetFileNameWithoutExtension(kv.Key);
            kv.Value.Text = md > 0f ? $"{name}   {c.inRange} / {c.all}" : $"{name}   {c.all}";
        }
        int n = _mqCands.Count(MqPasses);
        float near = float.MaxValue, far = 0f;
        foreach (var i in _mqCands) if (InstAlive(i)) { float d = MqDist(i); near = Mathf.Min(near, d); far = Mathf.Max(far, d); }
        _mqInfo.Text = $"{_mqCands.Count} boxed prefab(s), {_mqTypeChk.Count} type(s) → Apply selects {n + _mqBase.Count}" + (_mqBase.Count > 0 ? $" (incl. {_mqBase.Count} kept)" : "");
        _mqRange.Text = near < float.MaxValue ? $"distance from camera now: {near:F0} – {far:F0} m" : "";
    }

    void ApplyMarqueeFilter()
    {
        var sel = new List<Inst>(_mqBase.Where(InstAlive));
        sel.AddRange(_mqCands.Where(MqPasses));
        _selection.Clear(); _selection.AddRange(sel);
        SetPrimaryBox(_selection.Count > 0 ? _selection[_selection.Count - 1] : null);
        RefreshSelCount();
        if (_status != null) _status.Text = $"filter applied: {_selection.Count} selected";
        GD.Print($"[marquee] filter applied: selected={_selection.Count} maxDist={_mqMaxDist.Value:F0} types={_mqTypeChk.Count(kv => kv.Value.ButtonPressed)}/{_mqTypeChk.Count}");
        MqRefreshInfo();
    }

    void BuildMarqueeFilter()
    {
        _mqPanel = new PanelContainer { Name = "BoxSelectFilter", Visible = false };
        _uiLayer.AddChild(_mqPanel);
        var vs = GetViewport().GetVisibleRect().Size;
        _mqPanel.Position = new Vector2(vs.X * 0.5f - 170f, 90f);
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 5);
        _mqPanel.AddChild(vb);
        _mqInfo = new Label { AutowrapMode = TextServer.AutowrapMode.Word, CustomMinimumSize = new Vector2(320, 0) };
        vb.AddChild(_mqInfo);
        var hd = new HBoxContainer();
        hd.AddChild(new Label { Text = "Max distance from camera", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "0 = no limit" });
        _mqMaxDist = new SpinBox { MinValue = 0, MaxValue = 20000, Step = 1, Suffix = "m", CustomMinimumSize = new Vector2(110, 0), TooltipText = "0 = no limit" };
        _mqMaxDist.ValueChanged += _ => MqRefreshInfo();
        hd.AddChild(_mqMaxDist);
        vb.AddChild(hd);
        _mqRange = new Label();
        _mqRange.AddThemeFontSizeOverride("font_size", 11);
        _mqRange.AddThemeColorOverride("font_color", new Color(0.7f, 0.75f, 0.8f));
        vb.AddChild(_mqRange);
        var hb = new HBoxContainer();
        hb.AddChild(new Label { Text = "Prefab types", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        var all = new Button { Text = "All", FocusMode = Control.FocusModeEnum.None }; all.Pressed += () => { foreach (var c in _mqTypeChk.Values) c.SetPressedNoSignal(true); MqRefreshInfo(); };
        var none = new Button { Text = "None", FocusMode = Control.FocusModeEnum.None }; none.Pressed += () => { foreach (var c in _mqTypeChk.Values) c.SetPressedNoSignal(false); MqRefreshInfo(); };
        hb.AddChild(all); hb.AddChild(none);
        vb.AddChild(hb);
        var sc = new ScrollContainer { CustomMinimumSize = new Vector2(320, 220), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _mqRows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        sc.AddChild(_mqRows);
        vb.AddChild(sc);
        var show = new CheckBox { Text = "Show this window after every box selection", ButtonPressed = _mqFilterOn, FocusMode = Control.FocusModeEnum.None };
        show.Toggled += on => { _mqFilterOn = on; SavePrefs(); };
        _mqPanel.VisibilityChanged += () => { if (_mqPanel.Visible) show.SetPressedNoSignal(_mqFilterOn); };
        vb.AddChild(show);
        var bb = new HBoxContainer();
        var apply = new Button { Text = "Apply", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Select the boxed prefabs that pass the filters" };
        apply.Pressed += ApplyMarqueeFilter;
        var close = new Button { Text = "Close", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
        close.Pressed += () => _mqPanel.Visible = false;
        bb.AddChild(apply); bb.AddChild(close);
        vb.AddChild(bb);
        MakeFloating(_mqPanel, "Box Selection Filter", 340, 0);
    }
}
