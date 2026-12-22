using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Tools ▸ Entities ▸ NPC Spawners / Vehicles: map editors place both from the prefab list; this window is the short list
// of exactly those prefabs. Picking one arms normal prefab placement (the vehicle's real model follows the cursor as
// the placement ghost); a click on the terrain adds the record + proxy (EntityProxies.cs).
public partial class Main
{
    PanelContainer _entPanel; TabContainer _entTabs; ItemList _entVehList; LineEdit _entVehSearch; Label _entNpcInfo, _entVehInfo;
    OptionButton _entNpcType; LineEdit _entNpcMin, _entNpcMax;
    readonly List<string> _entVehShown = new();

    bool EntPanelShown(int tab) => _entPanel != null && _entPanel.Visible && _entTabs.CurrentTab == tab;

    void ToggleEntPanel(int tab)
    {
        if (_entPanel == null) BuildEntPanel();
        if (EntPanelShown(tab)) { _entPanel.Visible = false; if (_placePath == NpcSpawnerPath || IsVehiclePath(_placePath) || IsAniPath(_placePath)) CancelPlace(); return; }
        _npcMode = false; _vehicleMode = false;
        _entPanel.Visible = true; _entTabs.CurrentTab = tab;
        EntRefreshPanel();
        GD.Print($"[ent] panel tab={tab}");
    }

    void BuildEntPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _entPanel = new PanelContainer { Name = "EntitySpawnPanel", Position = new Vector2(vs.X - 380, 90), CustomMinimumSize = new Vector2(350, 430), Visible = false };
        _entTabs = new TabContainer { CustomMinimumSize = new Vector2(340, 420) };
        // NPC tab
        var npc = new VBoxContainer { Name = "NPC Spawners" };
        npc.AddThemeConstantOverride("separation", 6);
        npc.AddChild(new Label { Text = "Defaults for new spawners (select a placed spawner to edit it):", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) });
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 10);
        g.AddChild(new Label { Text = "NPC Type" });
        _entNpcType = new OptionButton { CustomMinimumSize = new Vector2(180, 0) };
        foreach (var n in NpcTypeNames) _entNpcType.AddItem(n);
        _entNpcType.ItemSelected += ix => _npcType = (int)ix;
        g.AddChild(_entNpcType);
        g.AddChild(new Label { Text = "Respawn Min", TooltipText = "seconds" });
        _entNpcMin = new LineEdit { Text = _npcRespawnMin.ToString(), CustomMinimumSize = new Vector2(180, 0), TooltipText = "The minimum amount of time in seconds from when the NPC is killed until it respawns" };
        _entNpcMin.TextChanged += t => { if (int.TryParse(t, out var x) && x >= 0) _npcRespawnMin = x; };
        g.AddChild(_entNpcMin);
        g.AddChild(new Label { Text = "Respawn Max", TooltipText = "seconds" });
        _entNpcMax = new LineEdit { Text = _npcRespawnMax.ToString(), CustomMinimumSize = new Vector2(180, 0), TooltipText = "The maximum amount of time in seconds from when the NPC is killed until it respawns" };
        _entNpcMax.TextChanged += t => { if (int.TryParse(t, out var x) && x >= 0) _npcRespawnMax = x; };
        g.AddChild(_entNpcMax);
        npc.AddChild(g);
        var place = new Button { Text = "Place NPC Spawner (click terrain)" };
        place.Pressed += () => { BeginPlace(NpcSpawnerPath); if (_status != null) _status.Text = "Placing NPC Spawner — click terrain (Esc cancel)"; };
        npc.AddChild(place);
        _entNpcInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        npc.AddChild(_entNpcInfo);
        _entTabs.AddChild(npc);
        // Vehicle tab
        var veh = new VBoxContainer { Name = "Vehicles" };
        veh.AddThemeConstantOverride("separation", 6);
        veh.AddChild(new Label { Text = "Pick a vehicle, then click the terrain to place it. Saved as a vehicle spawn (vehiclespawnpoints).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) });
        _entVehSearch = new LineEdit { PlaceholderText = "Search..." };
        _entVehSearch.TextChanged += _ => EntFillVehList();
        veh.AddChild(_entVehSearch);
        _entVehList = new ItemList { CustomMinimumSize = new Vector2(320, 230), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _entVehList.ItemSelected += ix => { if (ix >= 0 && ix < _entVehShown.Count) { BeginPlace(_entVehShown[(int)ix]); } };
        veh.AddChild(_entVehList);
        _entVehInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        veh.AddChild(_entVehInfo);
        _entTabs.AddChild(veh);
        AniBuildTab(_entTabs);   // Animals.cs
        _entPanel.AddChild(_entTabs);
        MakeFloating(_entPanel, "NPC Spawners & Vehicles", 350, 470);
        EntFillVehList();
    }

    void EntFillVehList()
    {
        if (_entVehList == null) return;
        string f = (_entVehSearch?.Text ?? "").Trim().ToLowerInvariant();
        _entVehList.Clear(); _entVehShown.Clear();
        foreach (var p in VehicleCatalog)
        {
            string nm = VehicleDisplayName(p);
            if (f.Length > 0 && !nm.ToLowerInvariant().Contains(f) && !p.Contains(f)) continue;
            if (pool != null && pool.TryGetId(p) == null) continue;   // not in this client build
            _entVehShown.Add(p);
            int ix = _entVehList.AddItem(nm);
            _entVehList.SetItemTooltip(ix, p);
        }
    }

    void EntRefreshPanel()
    {
        if (_entPanel == null) return;
        _entNpcType.Selected = Mathf.Clamp(_npcType, 0, NpcTypeNames.Length - 1);
        _entNpcInfo.Text = $"{_npc.Count} NPC spawner(s) on this map.";
        var byType = _vehicle.GroupBy(v => VehicleDisplayName(pool?.TryGet(v.id))).Select(gr => $"{gr.Key} ×{gr.Count()}");
        _entVehInfo.Text = $"{_vehicle.Count} vehicle(s) on this map" + (_vehicle.Count > 0 ? ": " + string.Join(", ", byType) : ".");
        AniRefreshTab();   // Animals.cs
    }
}
