using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Boat Building Planner panel: blocks + parts, rules toggle, status, and the map's boats (state by the game's finish rules,
// select / go to / delete, floating preview).
public partial class Main
{
    PanelContainer _boatPanel; Label _boatStatus; ItemList _boatList; CheckBox _boatFloatChk, _boatFreeChk;
    readonly List<Button> _boatBtns = new();
    readonly List<int> _boatListGids = new();
    int _boatUiStamp = -1; float _boatUiT;

    void BuildBoatPanel()
    {
        var vsz = GetViewport().GetVisibleRect().Size;
        _boatPanel = new PanelContainer { Name = "BoatPlannerPanel", Position = new Vector2(Mathf.Max(260f, vsz.X - 660f), 64), Size = new Vector2(340, 760) };
        var box = new VBoxContainer();
        box.AddChild(new Label { Text = "LMB place · R rotate · [ ] part · X remove part · Esc exit\nStart a boat with a hull on the sea, add blocks to its\nsockets, put the steering wheel, sails and engines on\nits decks. Green = valid, red = blocked.", Modulate = new Color(0.8f, 0.85f, 0.9f) });
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(320, 210), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var inner = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _boatBtns.Clear();
        GridContainer grid = null; bool? partsSection = null;
        for (int i = 0; i < _bpCatalog.Count; i++)
        {
            bool part = IsBoatDeploy(_bpCatalog[i]);
            if (partsSection != part)
            {
                partsSection = part;
                inner.AddChild(new Label { Text = part ? "Parts" : "Blocks (wood)", Modulate = new Color(1f, 0.85f, 0.5f) });
                grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                inner.AddChild(grid);
            }
            int k = i;
            var b = new Button { Text = _bpCatalog[i].Name, ToggleMode = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = _bpCatalog[i].Path, ClipText = true };
            b.Pressed += () => BoatSelect(k);
            grid.AddChild(b); _boatBtns.Add(b);
        }
        scroll.AddChild(inner);
        box.AddChild(scroll);
        var row = new HBoxContainer();
        var rot = new Button { Text = "Rotate (R)" };
        rot.Pressed += () => { if (IsBoatDeploy(BpCurrent)) BoatRotatePart(1f); else BpRotate(1f); };
        row.AddChild(rot);
        box.AddChild(row);
        _boatFreeChk = new CheckBox { Text = "Ignore placement rules (snap only)", ButtonPressed = _bpFree };
        _boatFreeChk.Toggled += on => _bpFree = on;
        box.AddChild(_boatFreeChk);
        _boatStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 60) };
        box.AddChild(_boatStatus);
        box.AddChild(new HSeparator());
        box.AddChild(new Label { Text = "Boats on this map (saved with the map; the server plugin launches them on the first start)", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0), Modulate = new Color(0.8f, 0.85f, 0.9f) });
        _boatList = new ItemList { CustomMinimumSize = new Vector2(320, 84), SelectMode = ItemList.SelectModeEnum.Single };
        box.AddChild(_boatList);
        var brow = new HBoxContainer();
        var sel = new Button { Text = "Select", TooltipText = "Select every part of the boat (move it with the gizmo, Delete removes it)" };
        sel.Pressed += () => { if (BoatListGid() is int g) { if (_bpMode) ToggleBuildPlanner(); var p = BoatParts(g).FirstOrDefault(); if (p != null) Select(p); } };
        var go = new Button { Text = "Go to" };
        go.Pressed += () => { if (BoatListGid() is int g) BoatFocus(g); };
        var del = new Button { Text = "Delete", TooltipText = "Delete the whole boat (Ctrl+Z to undo)" };
        del.Pressed += () => { if (BoatListGid() is int g) BoatDelete(g); };
        brow.AddChild(sel); brow.AddChild(go); brow.AddChild(del);
        box.AddChild(brow);
        _boatFloatChk = new CheckBox { Text = "Preview floating (leaves the planner)", TooltipText = "The boats bob on the sea; any edit ends the preview" };
        _boatFloatChk.Toggled += on => { if (on && _bpMode) ToggleBuildPlanner(); BoatSetFloat(on); };
        box.AddChild(_boatFloatChk);
        var close = new Button { Text = "Close" }; close.Pressed += () => { if (_bpMode && _bpBoatMode) ToggleBuildPlanner(); };
        box.AddChild(close);
        _boatPanel.AddChild(box);
        _uiLayer.AddChild(_boatPanel);
        MakeFloating(_boatPanel, "Boat Building Planner", 340, 760);
        _boatPanel.VisibilityChanged += () => { if (!_boatPanel.Visible && _bpMode && _bpBoatMode) ToggleBuildPlanner(); };
    }

    int? BoatListGid()
    {
        if (_boatList == null) return null;
        var s = _boatList.GetSelectedItems();
        return s.Length > 0 && s[0] < _boatListGids.Count ? _boatListGids[s[0]] : (_boatListGids.Count == 1 ? _boatListGids[0] : null);
    }

    void BoatFocus(int gid)
    {
        var parts = BoatParts(gid).ToList();
        if (parts.Count == 0) return;
        var c = parts.Aggregate(Vector3.Zero, (a, p) => a + p.Node.GlobalPosition) / parts.Count;
        float r = parts.Max(p => p.Node.GlobalPosition.DistanceTo(c));
        float dist = Mathf.Max(10f, r * 2.6f);   // FocusEntity stays 45 m away: too far for a boat
        var eye = c + new Vector3(dist * 0.6f, dist * 0.45f, dist * 0.6f);
        var fwd = (c - eye).Normalized();
        _yaw = Mathf.Atan2(-fwd.X, -fwd.Z); _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
        _cam.GlobalPosition = eye;
        _moveSpeed = Mathf.Clamp(dist * 0.5f, 10f, 400f);
    }

    void BoatUiTick()
    {
        _boatUiT += (float)GetProcessDeltaTime();
        if (_boatUiT < 0.5f && _boatUiStamp != -1) return;
        _boatUiT = 0f;
        int stamp = instances.Count * 7919 + _undoTop + _boats.Count * 31;
        if (stamp == _boatUiStamp) return;
        _boatUiStamp = stamp;
        BoatUiRefresh();
    }

    void BoatUiRefresh()
    {
        if (_boatList == null) return;
        int? keep = BoatListGid();
        _boatList.Clear(); _boatListGids.Clear();
        foreach (var (gid, rec) in _boats.OrderBy(k => k.Key))
        {
            var probs = BoatProblems(gid, out int blocks, out int parts);
            if (blocks + parts == 0) continue;
            int ix = _boatList.AddItem($"{rec.Name}: {blocks} blocks, {parts} parts — {(probs.Count == 0 ? "ready" : string.Join(", ", probs))}");
            _boatList.SetItemCustomFgColor(ix, probs.Count == 0 ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.8f, 0.45f));
            _boatList.SetItemTooltip(ix, probs.Count == 0 ? "Has blocks, a steering wheel and a sail or engine — launches like a finished boat" : "The plugin still launches it, but in the game this boat could not be finished: " + string.Join(", ", probs));
            _boatListGids.Add(gid);
            if (keep == gid) _boatList.Select(ix);
        }
        if (_boatListGids.Count == 0) _boatList.AddItem("(no boats yet — aim at the sea with a hull)");
        if (_boatFreeChk != null) _boatFreeChk.SetPressedNoSignal(_bpFree);
    }
}
