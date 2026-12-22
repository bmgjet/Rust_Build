using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Co-op Zones window (coopadmin13): draw zones on the map (rectangle: drag or two clicks; circle: drag from the centre;
// polygon: click the corners, Enter / double-click finishes, Backspace removes the last corner, Esc cancels), then name
// them, pick edit / confine, colour and who they apply to. Every change goes to the host at once (admins' editors send
// it, the host applies it and shares the list).
public partial class Main
{
    int _zoneDrawShape = -1, _zoneDrawTarget; bool _zoneDrawDown; readonly List<Vector2> _zoneDrawPts = new(); Vector2? _zoneDrawHover; string _zoneDrawSig = "";
    static readonly Color[] ZonePalette = { new(0.3f, 0.8f, 1f), new(1f, 0.6f, 0.2f), new(0.5f, 1f, 0.4f), new(1f, 0.4f, 0.7f), new(1f, 0.95f, 0.3f), new(0.7f, 0.5f, 1f) };

    void CoopZoneDrawStart(int shape, int target)
    {
        if (!CoopAmAdmin && CoopActive) { CoopStatus("Only admins draw zones."); return; }
        _zoneDrawShape = shape; _zoneDrawTarget = target; _zoneDrawPts.Clear(); _zoneDrawDown = false; _zoneDrawHover = null;
        _zoneDrawSig = $"start{shape}{CoopNow}";
        SetSelectMode(); CancelPlace();
        CoopZonesPanelRefresh();
    }
    void CoopZoneDrawCancel() { _zoneDrawShape = -1; _zoneDrawPts.Clear(); _zoneDrawDown = false; _zoneDrawSig = ""; CoopZonesPanelRefresh(); }

    Vector2? CoopZoneGround(Vector2 mouse)
    {
        if (_cam == null || !RayTerrain(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), out var hit)) return null;
        return new Vector2(hit.X, hit.Z);
    }

    // The zone as drawn so far (preview walls / minimap outline), or null.
    CoopZone CoopZoneDrawPreview()
    {
        if (_zoneDrawShape < 0 || _zoneDrawPts.Count == 0) return null;
        var pts = _zoneDrawPts.ToList();
        if (_zoneDrawHover is Vector2 h) pts.Add(h);
        if (_zoneDrawShape == ZoneCircle) return pts.Count >= 2 ? new CoopZone { Shape = ZoneCircle, Pts = { pts[0] }, Radius = Mathf.Max(1f, pts[0].DistanceTo(pts[^1])) } : null;
        if (_zoneDrawShape == ZoneRect) return pts.Count >= 2 && pts[0].DistanceTo(pts[^1]) > 0.5f ? new CoopZone { Shape = ZoneRect, Pts = { pts[0], pts[^1] } } : null;
        return pts.Count >= 2 ? new CoopZone { Shape = ZonePoly, Pts = pts } : null;
    }

    void CoopZoneDrawFinish(List<Vector2> pts, float radius)
    {
        int shape = _zoneDrawShape, target = _zoneDrawTarget;
        CoopZoneDrawCancel();
        var old = _coopZones.FirstOrDefault(q => q.Id == target);
        var z = old != null ? old.Clone() : new CoopZone
        {
            Name = $"Zone {_coopZones.Count + 1}", Mode = (byte)(_zoneModeOpt != null ? _zoneModeOpt.Selected : 0), Col = ZonePalette[_coopZones.Count % ZonePalette.Length],
        };
        z.Shape = (byte)shape; z.Pts = pts; z.Radius = radius;
        if (!ZoneValid(z)) { CoopStatus("That zone is too small. Draw it again."); return; }
        int id = CoopZoneSubmit(z);
        if (id > 0) _zoneSel = id;
        CoopStatus($"Zone \"{z.Name}\" {(old != null ? "redrawn" : "added")} ({ZoneShapeNames[shape]}). Choose who it applies to in the Zones window.");
        CoopZonesPanelRefresh();
    }

    // Main.cs _UnhandledInput hook (via CoopAdminInput): clicks while drawing a zone.
    bool CoopZoneDrawInput(InputEvent e)
    {
        if (_zoneDrawShape < 0) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.Escape) { CoopZoneDrawCancel(); CoopStatus("Zone drawing cancelled."); return true; }
            if ((k.Keycode == Key.Enter || k.Keycode == Key.KpEnter) && _zoneDrawShape == ZonePoly) { if (_zoneDrawPts.Count >= 3) CoopZoneDrawFinish(_zoneDrawPts.ToList(), 0f); return true; }
            if (k.Keycode == Key.Backspace && _zoneDrawShape == ZonePoly && _zoneDrawPts.Count > 0) { _zoneDrawPts.RemoveAt(_zoneDrawPts.Count - 1); _zoneDrawSig = $"pts{_zoneDrawPts.Count}{CoopNow}"; return true; }
            return false;
        }
        if (e is InputEventMouseMotion mm)
        {
            if (_captured || _zoneDrawPts.Count == 0) return false;
            var g = CoopZoneGround(mm.Position);
            if (g != null && (_zoneDrawHover == null || _zoneDrawHover.Value.DistanceTo(g.Value) > 0.5f)) { _zoneDrawHover = g; _zoneDrawSig = $"hover{g.Value.X:F0},{g.Value.Y:F0}|{_zoneDrawPts.Count}"; }
            return false;
        }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && !_captured)
        {
            var g = CoopZoneGround(mb.Position);
            if (g == null) return true;
            var p = g.Value;
            if (_zoneDrawShape == ZonePoly)
            {
                if (!mb.Pressed) return true;
                if (mb.DoubleClick && _zoneDrawPts.Count >= 3) { CoopZoneDrawFinish(_zoneDrawPts.ToList(), 0f); return true; }
                if (_zoneDrawPts.Count == 0 || _zoneDrawPts[^1].DistanceTo(p) > 0.5f) _zoneDrawPts.Add(p);
                if (_zoneDrawPts.Count >= 512) { CoopZoneDrawFinish(_zoneDrawPts.ToList(), 0f); return true; }
                _zoneDrawSig = $"pts{_zoneDrawPts.Count}{CoopNow}";
                return true;
            }
            if (mb.Pressed)
            {
                if (_zoneDrawPts.Count == 1 && !_zoneDrawDown) { var a = _zoneDrawPts[0]; CoopZoneDrawFinish(_zoneDrawShape == ZoneCircle ? new List<Vector2> { a } : new List<Vector2> { a, p }, a.DistanceTo(p)); return true; }   // second click
                _zoneDrawPts.Clear(); _zoneDrawPts.Add(p); _zoneDrawDown = true; _zoneDrawSig = $"down{CoopNow}";
            }
            else if (_zoneDrawDown)
            {
                _zoneDrawDown = false;
                var a = _zoneDrawPts[0];
                if (a.DistanceTo(p) >= 2f) CoopZoneDrawFinish(_zoneDrawShape == ZoneCircle ? new List<Vector2> { a } : new List<Vector2> { a, p }, a.DistanceTo(p));
            }
            return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- the window
    PanelContainer _zonePanel; ItemList _zoneList; VBoxContainer _zoneEditBox, _zonePlayersBox; LineEdit _zoneNameEdit; OptionButton _zoneModeOpt;
    ColorPickerButton _zoneColBtn; CheckBox _zoneEditorsChk, _zoneViewersChk, _zoneShowChk, _zoneSaveChk; Label _zoneHint; int _zoneSel;

    void CoopZonesShow()
    {
        if (!CoopActive) { CoopStatus("Zones belong to a co-op session: host or join one first."); ShowCoopPanel(2); return; }
        if (_zonePanel == null || !GodotObject.IsInstanceValid(_zonePanel)) CoopZonesBuild();
        _zonePanel.Visible = true;
        CoopZonesPanelRefresh();
    }

    void CoopZonesBuild()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _zonePanel = new PanelContainer { Name = "CoopZonesPanel", Position = new Vector2(vs.X - 430, 90), Size = new Vector2(400, 620) };
        var box = new VBoxContainer();
        box.AddChild(new Label
        {
            Text = "Draw areas and give them to players.\nEdit zone: they can change the map only inside it (outside is view-only).\nConfine zone: they can't move outside it.\nThe host and admins are never limited.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0), Modulate = new Color(0.82f, 0.85f, 0.9f),
        });
        var draw = new HBoxContainer();
        draw.AddChild(new Label { Text = "Draw new:" });
        Button DB(string t, int shape, string tip) { var b = new Button { Text = t, TooltipText = tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; b.Pressed += () => CoopZoneDrawStart(shape, 0); draw.AddChild(b); return b; }
        DB("Rectangle", ZoneRect, "Drag on the map (or click two corners)");
        DB("Polygon", ZonePoly, "Click the corners; Enter or double-click finishes, Backspace removes the last corner");
        DB("Circle", ZoneCircle, "Drag from the centre (or click the centre, then the edge)");
        box.AddChild(draw);
        var modeRow = new HBoxContainer();
        modeRow.AddChild(new Label { Text = "Type", CustomMinimumSize = new Vector2(70, 0) });
        _zoneModeOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Type of the selected zone (and of new zones)" };
        _zoneModeOpt.AddItem("Edit zone (edit only inside)"); _zoneModeOpt.AddItem("Confine zone (can't leave)");
        _zoneModeOpt.ItemSelected += ix => CoopZoneEditSel(z => z.Mode = (byte)ix);
        modeRow.AddChild(_zoneModeOpt);
        box.AddChild(modeRow);
        _zoneHint = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0) };
        _zoneHint.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.35f));
        box.AddChild(_zoneHint);
        _zoneList = new ItemList { CustomMinimumSize = new Vector2(380, 110) };
        _zoneList.ItemSelected += ix => { _zoneSel = _zoneList.GetItemMetadata((int)ix).AsInt32(); CoopZonesPanelRefresh(); };
        box.AddChild(_zoneList);
        _zoneEditBox = new VBoxContainer();
        var nameRow = new HBoxContainer();
        nameRow.AddChild(new Label { Text = "Name", CustomMinimumSize = new Vector2(70, 0) });
        _zoneNameEdit = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MaxLength = 40 };
        _zoneNameEdit.TextSubmitted += t => CoopZoneEditSel(z => z.Name = t);
        _zoneNameEdit.FocusExited += () => { var z = _coopZones.FirstOrDefault(q => q.Id == _zoneSel); if (z != null && _zoneNameEdit.Text.Trim() != z.Name && _zoneNameEdit.Text.Trim().Length > 0) CoopZoneEditSel(q => q.Name = _zoneNameEdit.Text); };
        nameRow.AddChild(_zoneNameEdit);
        _zoneColBtn = new ColorPickerButton { CustomMinimumSize = new Vector2(48, 0), EditAlpha = false, TooltipText = "Colour of the zone on the map and the minimap" };
        _zoneColBtn.PopupClosed += () => CoopZoneEditSel(z => z.Col = _zoneColBtn.Color);
        nameRow.AddChild(_zoneColBtn);
        _zoneEditBox.AddChild(nameRow);
        var actRow = new HBoxContainer();
        var redraw = new Button { Text = "Redraw", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Draw the selected zone again with its current shape" };
        redraw.Pressed += () => { var z = _coopZones.FirstOrDefault(q => q.Id == _zoneSel); if (z != null) CoopZoneDrawStart(z.Shape, z.Id); };
        actRow.AddChild(redraw);
        var del = new Button { Text = "Delete", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Remove the selected zone (its players are no longer limited by it)" };
        del.Pressed += () => { if (_zoneSel > 0) { CoopZoneRemove(_zoneSel); CoopStatus("Zone removed."); _zoneSel = 0; } };
        actRow.AddChild(del);
        _zoneEditBox.AddChild(actRow);
        _zoneEditBox.AddChild(new Label { Text = "Applies to:" });
        var roleRow = new HBoxContainer();
        _zoneEditorsChk = new CheckBox { Text = "All editors" }; _zoneEditorsChk.Toggled += on => CoopZoneEditSel(z => z.Editors = on);
        _zoneViewersChk = new CheckBox { Text = "All viewers" }; _zoneViewersChk.Toggled += on => CoopZoneEditSel(z => z.Viewers = on);
        roleRow.AddChild(_zoneEditorsChk); roleRow.AddChild(_zoneViewersChk);
        _zoneEditBox.AddChild(roleRow);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(380, 120), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _zonePlayersBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(_zonePlayersBox);
        _zoneEditBox.AddChild(scroll);
        box.AddChild(_zoneEditBox);
        box.AddChild(new HSeparator());
        _zoneShowChk = new CheckBox { Text = "Show zones on the map", ButtonPressed = _coopZonesShow };
        _zoneShowChk.Toggled += on => { _coopZonesShow = on; _zoneVizSig = null; _mmOverlay?.QueueRedraw(); };
        box.AddChild(_zoneShowChk);
        _zoneSaveChk = new CheckBox { Text = "Save zones with the map", ButtonPressed = _coopZonesSave, TooltipText = "Stored in the map file's Rust Build data; the next session on this map starts with them" };
        _zoneSaveChk.Toggled += on => { if (_coopHost) { _coopZonesSave = on; CoopHostZonesChanged(); } };
        box.AddChild(_zoneSaveChk);
        _zonePanel.AddChild(box);
        _uiLayer.AddChild(_zonePanel);
        MakeFloating(_zonePanel, "Co-op Zones", 400, 620);
        _zonePanel.Visible = false;
    }

    // Change the selected zone and send it (host applies; admins' editors send it to the host).
    void CoopZoneEditSel(System.Action<CoopZone> change)
    {
        if (_zoneRefreshing) return;
        var z = _coopZones.FirstOrDefault(q => q.Id == _zoneSel);
        if (z == null) return;
        var c = z.Clone(); change(c);
        CoopZoneSubmit(c);
    }

    bool _zoneRefreshing;
    void CoopZonesPanelRefresh()
    {
        if (_zonePanel == null || !GodotObject.IsInstanceValid(_zonePanel) || !_zonePanel.Visible) return;
        _zoneRefreshing = true;
        try
        {
            bool admin = CoopAmAdmin || !CoopActive;
            _zoneHint.Text = _zoneDrawShape < 0 ? (admin ? "" : "Only the host and admins can change zones.")
                : _zoneDrawShape == ZonePoly ? "Click the corners on the map. Enter or double-click finishes, Backspace removes the last corner, Esc cancels."
                : _zoneDrawShape == ZoneCircle ? "Drag from the centre on the map (or click the centre, then the edge). Esc cancels." : "Drag a rectangle on the map (or click two corners). Esc cancels.";
            _zoneList.Clear();
            foreach (var z in _coopZones)
            {
                var who = new List<string>(); if (z.Editors) who.Add("all editors"); if (z.Viewers) who.Add("all viewers"); who.AddRange(z.Names);
                int ix = _zoneList.AddItem($"{z.Name} — {(z.Mode == ZoneConfine ? "confine" : "edit")} {ZoneShapeNames[z.Shape]} — {(who.Count == 0 ? "nobody yet" : string.Join(", ", who))}");
                _zoneList.SetItemMetadata(ix, z.Id); _zoneList.SetItemCustomFgColor(ix, z.Col.Lightened(0.3f));
                if (z.Id == _zoneSel) _zoneList.Select(ix);
            }
            var sel = _coopZones.FirstOrDefault(q => q.Id == _zoneSel);
            _zoneEditBox.Visible = sel != null;
            foreach (var c in _zonePlayersBox.GetChildren()) c.QueueFree();
            if (sel != null)
            {
                if (!_zoneNameEdit.HasFocus()) _zoneNameEdit.Text = sel.Name;
                _zoneModeOpt.Select(sel.Mode);
                _zoneColBtn.Color = sel.Col;
                _zoneEditorsChk.SetPressedNoSignal(sel.Editors); _zoneViewersChk.SetPressedNoSignal(sel.Viewers);
                var names = _coopNames.Where(kv => kv.Key != 0).Select(kv => kv.Value.Trim().ToLowerInvariant()).Concat(sel.Names).Distinct().OrderBy(n => n).ToList();
                if (names.Count == 0) _zonePlayersBox.AddChild(new Label { Text = "(no players in the session yet)", Modulate = new Color(0.7f, 0.72f, 0.76f) });
                foreach (var n in names)
                {
                    var id = _coopNames.FirstOrDefault(kv => kv.Key != 0 && kv.Value.Trim().ToLowerInvariant() == n).Key;
                    string disp = id > 0 ? $"{_coopNames[id]}  ({CoopRoleName(CoopRoleOf(id))})" : $"{n}  (not in the session)";
                    var chk = new CheckBox { Text = disp, ButtonPressed = sel.Names.Contains(n), Disabled = !admin, TooltipText = id > 0 && CoopRoleOf(id) == CoopRole.Admin ? "Admins are never limited by zones" : "" };
                    string nn = n;
                    chk.Toggled += on => CoopZoneEditSel(z => { if (on) z.Names.Add(nn); else z.Names.Remove(nn); });
                    _zonePlayersBox.AddChild(chk);
                }
            }
            foreach (var c in new Control[] { _zoneNameEdit, _zoneModeOpt, _zoneEditorsChk, _zoneViewersChk }) { if (c is BaseButton bb) bb.Disabled = !admin; }
            _zoneNameEdit.Editable = admin;
            _zoneSaveChk.Disabled = !_coopHost; _zoneSaveChk.SetPressedNoSignal(_coopZonesSave);
        }
        finally { _zoneRefreshing = false; }
    }
}
