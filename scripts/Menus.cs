using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Menu bar organised like a standard map editor: File / Edit / View / Tools / Co-op / Help, the
// Tools menu split into category submenus (Terrain, Prefabs, Entities, Map, Generation, Utilities). Every entry is
// declared once in MenuSpec() with its action, optional check / enabled state and shortcut. Shortcuts are shown as
// accelerators only: the keys are still handled in _UnhandledInput and MenuBar shortcut processing is switched off,
// so nothing fires twice. Check marks and disabled state (co-op viewers) refresh each time a menu opens.
// Items that had an id keep it (OnMenuFile/Edit/View/Tools dispatch on those ids).
public partial class Main
{
    sealed class MenuEntry
    {
        public string Label; public Key Accel; public Action Run; public Func<bool> Checked;
        public bool EditOp;            // greyed out for co-op viewers
        public List<MenuEntry> Sub;    // submenu entries
        public PopupMenu SubNode;      // prebuilt submenu (Recent Files)
        public int Id = -1;
        public string Kb;              // keybinding id (Keybinds.cs) when the entry has no default shortcut
        public string Tip;             // hover tooltip
        public bool IsSep => Label == null;
    }
    static MenuEntry MSep => new();
    static MenuEntry MI(string label, Action run, Key accel = Key.None, int id = -1) => new() { Label = label, Run = run, Accel = accel, Id = id };
    static MenuEntry MC(string label, Func<bool> chk, Action run, Key accel = Key.None, int id = -1) => new() { Label = label, Run = run, Checked = chk, Accel = accel, Id = id };
    static MenuEntry ME(string label, Action run, Key accel = Key.None, int id = -1) => new() { Label = label, Run = run, Accel = accel, Id = id, EditOp = true };
    static MenuEntry MS(string label, params MenuEntry[] items) => new() { Label = label, Sub = items.ToList() };
    static MenuEntry WithKb(MenuEntry e, string kb) { e.Kb = kb; return e; }
    static MenuEntry WithTip(MenuEntry e, string tip) { e.Tip = tip; return e; }
    static Key Ctrl(Key k) => (Key)((long)KeyModifierMask.MaskCtrl | (long)k);
    static Key Shift(Key k) => (Key)((long)KeyModifierMask.MaskShift | (long)k);
    static Key Alt(Key k) => (Key)((long)KeyModifierMask.MaskAlt | (long)k);
    static Key CtrlShift(Key k) => (Key)((long)KeyModifierMask.MaskCtrl | (long)KeyModifierMask.MaskShift | (long)k);

    readonly Dictionary<PopupMenu, Dictionary<long, MenuEntry>> _menuMap = new();

    List<(string title, List<MenuEntry> items)> MenuSpec()
    {
        MenuEntry PftSub(string label, bool all) => MS(label, PftLayerButtons.Select(b => MI(b.name == "All" ? "All layers" : b.name, () => GD.Print("[prefabterrain] " + (all ? ApplyPrefabTerrainAll(b.mask) : ApplyPrefabTerrainLayers(b.mask))))).ToArray());
        var coop = new List<MenuEntry>
        {
            MI("Host Session…", () => ShowCoopPanel(0), Key.None, 1),
            MI("Join Session…", () => ShowCoopPanel(1), Key.None, 2),
            MI("Session Panel…", () => ShowCoopPanel(2), Key.None, 3),
            MI("Private Messages…", () => CoopDmShow(-1)),   // CoopChat.cs
            MI("Zones…", CoopZonesShow),   // CoopZonesUi.cs
            MSep,
            MI("Leave / Stop Session", () => CoopStop(_coopHost ? "the host stopped hosting" : "left"), Key.None, 4),
            MSep,
            MI("Co-op Settings…", () => OpenSettings("Co-op")),
        };
        var file = new List<MenuEntry>
        {
            MI("New Map…", () => OnMenuFile(6), Key.None, 6),
            MI("Open Map…", () => OnMenuFile(1), Key.None, 1),
            new() { Label = "Recent Files", SubNode = _recentMenu, Id = 12 },
            MI("Open Demo (.dem)…", DemoOpenFile),   // DemoPlayer.cs
            MI("Relay Server (admin)…", RelayOpen),   // RelayUi.cs
            MI("Reload Map", () => OnMenuFile(11), Key.None, 11),
            MI("Start Screen…", () => OnMenuFile(18), Key.None, 18),
            WithTip(MI("Custom Prefab Editor…", CpeShowDialog), "Open a custom prefab or monument on a map of its own and change every part of it: prefabs, paths, height, splat, biome, alpha, topology and its anchor"),   // CustomPrefabEditor.cs
            WithTip(MI("CopyPaste Editor…", CbeShowDialog), "Open a CopyPaste / Raidable Bases base on a map of its own: grades, skins, locks, loot, turrets, traps and IO; or generate a random raidable base"),   // CopyPasteEditor.cs
            WithTip(MI("Skin Editor…", SkinStudioShow), "Every item and its skins like the game's skin screen, custom skins from your own pictures"),   // SkinStudio.cs
            MSep,
            MI("Save Map", () => OnMenuFile(2), Key.F5, 2),
            MI("Save Map As…", () => OnMenuFile(8), Key.None, 8),
            MI("Verify Map (save + reload check)", () => OnMenuFile(13), Key.None, 13),
            MI("Map Password…", OpenMapPasswordWindow),
            MSep,
            MS("Server Save",   // SaveEdit*.cs: a server's .sav over the open map
                MI("Open .sav…", SavOpenDialog),
                MI("Save .sav", () => SavSaveMenu(false)),
                MI("Save .sav As…", () => SavSaveMenu(true)),
                MI("Close .sav", SavCloseMenu),
                MSep,
                MI("Server Save Panel…", SavShowPanel),
                MI("Check Against Map…", SavCheckShow),
                MI("Wipe / Reset…", SavWipeShow),   // SaveWipeUi.cs
                MI("Regenerate World (Keep Players)…", SavRegenShow)),   // SaveRegen*.cs
            MSep,
            MS("Import",
                MI("Heightmap (PNG / JPG)…", () => OnMenuFile(10), Key.None, 10),
                MI("Terrain Layers (PNG)", () => OnMenuFile(17), Key.None, 17),
                MI("Terrain Data (.redata)…", () => OnMenuTools(6), Key.None, 6),
                MI("World Creator (XML)…", () => OnMenuFile(5), Key.None, 5),
                MI("Custom Prefab (.prefab)…", () => OnMenuFile(4), Key.None, 4),
                MI("CopyPaste Building (.json)…", OpenCopyPastePanel),
                MI("3D Model (OBJ, glTF, FBX, STL, PLY, Blender…)…", CmImportDialog)),   // CustomModelsImport.cs
            MS("Export",
                MI("Heightmap (PNG)…", () => OnMenuFile(9), Key.None, 9),
                MI("Terrain Layers (PNG)", () => OnMenuFile(16), Key.None, 16),
                MI("Terrain Data (.redata)…", () => OnMenuTools(6), Key.None, 6),
                MI("Map Image (PNG)…", () => OnMenuFile(19), Key.None, 19),
                MI("Render Map (options, grid, labels)…", () => OnMenuFile(41), Key.None, 41),
                WithTip(MI("Web View (3D HTML)…", OpenWebViewExport), "One .html file with a 3D view of the map (three.js) for a website: pan, turn, zoom, monument names, coordinates"),
                WithTip(MI("Web View of Selection (3D HTML)…", OpenWebPrefabExport), "The selected monument, custom prefab or prefabs as a textured 3D model in one .html file (1 to 20 MB) for a website: look around it or walk through it in first person"),
                WithTip(MI("Web View of Player Bases (3D HTML)…", OpenWebBaseExport), "Player bases from the server save (.sav) as 3D web pages you can walk through: grades, skins, wallpapers, doors that open, signs and everything inside"),
                WithTip(MI("Web View of Demo (3D HTML)…", OpenWebDemoExport), "The open demo as a 3D web page that plays it back around one player: third person, first person and free look"),
                WithTip(MI("3D Model of Selection (.obj)…", OpenObjExport), "The selected monument, custom prefab or prefabs as an .obj model for Blender (materials, textures, the ground round it) or for 3D printing (one solid mesh in millimetres on a base), at the detail you choose"),
                MI("Selection to CopyPaste (.json)…", OpenCopyPasteExportDialog)),
            MSep,
            MS("Co-op", coop.ToArray()),   // was a top-level menu
            MSep,
            MI("Quit", () => OnMenuFile(3), Key.None, 3),
        };
        var edit = new List<MenuEntry>
        {
            ME("Undo", () => OnMenuEdit(1), Ctrl(Key.Z), 1),
            ME("Redo", () => OnMenuEdit(2), Ctrl(Key.Y), 2),
            MI("Undo History…", () => OnMenuEdit(19), Key.None, 19),
            MSep,
            ME("Cut", () => OnMenuEdit(5), Ctrl(Key.X), 5),
            MI("Copy", () => OnMenuEdit(4), Ctrl(Key.C), 4),
            ME("Paste", () => OnMenuEdit(6), Ctrl(Key.V), 6),
            ME("Duplicate", () => OnMenuEdit(7), Ctrl(Key.D), 7),
            ME("Delete", () => OnMenuEdit(8), Key.Delete, 8),
            MSep,
            MS("Select",
                MI("Select All", () => OnMenuEdit(16), Ctrl(Key.A), 16),
                MI("Select All of Type", () => OnMenuEdit(3), Key.F3, 3),
                MI("Invert Selection", () => OnMenuEdit(15), Ctrl(Key.I), 15),
                MI("Clear Selection", () => OnMenuEdit(9), Key.Escape, 9),
                MI("Filter Selection…", OpenSelectionFilter),
                MSep,
                MI("Selection Tools…", () => OnMenuEdit(14), Key.None, 14)),
            MS("Transform",
                ME("Drop to Ground", () => OnMenuEdit(12), Shift(Key.G), 12),
                ME("Snap to Water Surface", () => SnapSelection(1)),
                ME("Align to Surface Normal", () => OnMenuEdit(17), Key.None, 17),
                ME("Snap to Grid", () => OnMenuEdit(18), Key.None, 18),
                ME("Randomize", () => OnMenuEdit(13), Key.None, 13),
                MSep,
                MI("Transform Selection…", () => OnMenuTools(20), Key.None, 20)),
            MS("Group",
                ME("Group Selection", () => OnMenuEdit(10), Ctrl(Key.G), 10),
                ME("Ungroup Selection", () => OnMenuEdit(11), CtrlShift(Key.G), 11),
                MSep,
                MI("Prefab Groups…", () => OnMenuTools(21), Key.None, 21)),
            MS("Hide / Lock",
                MI("Hide Selected", () => OnMenuEdit(140), Key.H, 140),
                MI("Unhide All", () => OnMenuEdit(141), Alt(Key.H), 141),
                MI("Lock Selected", () => OnMenuEdit(142), Key.None, 142),
                MI("Unlock All", () => OnMenuEdit(143), Key.None, 143)),
            MSep,
            WithKb(MI("Find…", ToggleFind, Ctrl(Key.F)), "view.find"),   // FindMenu.cs: search every menu item, button, window and setting
            MI("Preferences…", () => OpenSettings(null)),
        };
        var view = new List<MenuEntry>
        {
            MC("Show Prefabs", () => _prefabsVisible, () => OnMenuView(1), Key.None, 1),
            MC("Show Server Save Entities", () => _savShow, () => { SavSetShown(!_savShow); SavPanelRefresh(); }),   // SaveEdit.cs
            MC("Show Paths", () => _pathsVisible, () => OnMenuView(2), Key.V, 2),
            MC("Show Powerline Paths (yellow)", () => _powerPathsVisible, () => SetPowerPathsVisible(!_powerPathsVisible)),   // ViewOptions.cs
            WithKb(MC("Show Sockets", () => _socketsVisible, ToggleSocketsView), "view.sockets"),   // was the toolbar's Sockets button
            MS("Socket Options",   // PrefabSocketsView.cs: the editable socket file
                MI("Open Socket File", PfsOpenFile),
                MI("Reload Socket File", PfsReloadMenu),
                MI("Rebuild From Game Data", PfsRebuildMenu),
                MSep,
                MI("Socket Settings…", () => OpenSettings("Editing"))),
            MC("Show Water", () => _waterNode == null || _waterNode.Visible, () => OnMenuView(3), Key.None, 3),
            WithTip(MC("Show Volumes", () => _volumesVisible, () => OnMenuView(5), Key.None, 5), "Green boxes for colliders inside prefabs and monuments. " + InvisiblePrefabsLegend),   // InvisiblePrefabs.cs
            WithTip(MC("Show Gizmos (markers, handles, labels)", () => _gizmosShown, () => SetGizmosShown(!_gizmosShown)), InvisiblePrefabsLegend),   // FxHandles.cs, InvisiblePrefabs.cs
            WithTip(MC("Hide Trigger Prefabs", () => _hideTrig, () => SetHideTriggers(!_hideTrig)), "Hides the see-through shapes of terrain triggers, water triggers, other trigger volumes and prevent-building volumes. The prefabs stay on the map."),   // HideTriggers.cs
            WithTip(MC("Game View Distances", () => _gameDist, () => SetGameDistances(!_gameDist)), "Switch detail levels and hide prefabs at the same distances as the game at its highest graphics settings, to see what turns invisible in game. Off: the editor's own distances."),   // HideTriggers.cs
            MC("Selection Outlines", () => _selOutlines, () => OnMenuView(6), Key.None, 6),
            MC("Keep Gizmo Centered", () => _gzCentred, () => SetGizmoCentred(!_gzCentred)),   // ViewOptions.cs
            MSep,
            MS("Overlays",
                MC("IO Connections", () => _ioConnectionsVisible, () => OnMenuView(7), Key.None, 7),
                MC("Selected IO Connections Only", () => _ioSelectedOnly, () => OnMenuView(10), Key.None, 10),
                MSep,
                MC(VvNames[0], () => _vvOn[0], () => SetVolumeView(0, !_vvOn[0]), Key.None, VvMenuBase),
                MC(VvNames[1], () => _vvOn[1], () => SetVolumeView(1, !_vvOn[1]), Key.None, VvMenuBase + 1),
                MC(VvNames[2], () => _vvOn[2], () => SetVolumeView(2, !_vvOn[2]), Key.None, VvMenuBase + 2),
                MSep,
                MC("Map Grid", () => _gridOn, () => OnMenuView(14), Key.None, 14),
                MC("Zip Lines (check pylons)", () => _zipOn, () => OnMenuView(15), Key.None, 15),
                MC("Labels on Prefabs Without Models", () => _gizmoLabels, () => OnMenuView(18), Key.None, 18),
                MC("Monument Marker Names", () => _ovMarkerNames, () => SetMarkerNamesShown(!_ovMarkerNames)),   // TextOverlays.cs
                WithTip(MC("Beach Spawn Areas", () => _bsOn, () => SetBeachSpawnOverlay(!_bsOn)), "Tints the beaches where a vanilla server spawns new players (no sleeping bag or bed) and shows how much spawn area the map has."),   // BeachSpawnAreas.cs
                WithTip(MC("Water Map", () => _wmOn, () => _wmOn = !_wmOn), "Shows the water heights stored in the map: cyan inland, blue at sea level, red where they are raised over the sea. Terrain Painter ▸ Layer: Water Map edits them."),   // WaterMapEditor.cs
                MC("NPC Spawner Labels", () => _ovNpcLabels, () => SetNpcLabelsShown(!_ovNpcLabels)),
                MS("Relay / Demo Player Labels",   // DemoLabels.cs
                    MC("Players", () => _dlOn[DlPlayers], () => SetDemoLabelShown(DlPlayers, !_dlOn[DlPlayers])),
                    MC("NPCs", () => _dlOn[DlNpcs], () => SetDemoLabelShown(DlNpcs, !_dlOn[DlNpcs])),
                    MC("Animals", () => _dlOn[DlAnimals], () => SetDemoLabelShown(DlAnimals, !_dlOn[DlAnimals])),
                    MC("Ores", () => _dlOn[DlOres], () => SetDemoLabelShown(DlOres, !_dlOn[DlOres])),
                    MC("Loot", () => _dlOn[DlLoot], () => SetDemoLabelShown(DlLoot, !_dlOn[DlLoot])),
                    MC("Vehicles", () => _dlOn[DlVehicles], () => SetDemoLabelShown(DlVehicles, !_dlOn[DlVehicles])),
                    MC("Other", () => _dlOn[DlOther], () => SetDemoLabelShown(DlOther, !_dlOn[DlOther])),
                    MSep,
                    MI("Label Distances…", DemLabelOpenSettings)),
                MC("Effects (particles, sound when selected)", () => _fxEnabled, () => SetEffectsPref(!_fxEnabled), Key.None, 160),
                MC("Environment Volume Effects (dark tunnels / buildings)", () => _envVolFx, () => SetEnvVolumeFx(!_envVolFx)),   // EnvFx.cs
                MC("Underwater Effect", () => _underwaterFx, () => SetUnderwaterFx(!_underwaterFx)),
                MC("Monument Labels (click to focus)", () => _monLabelsOn, () => SetMonumentLabels(!_monLabelsOn)),
                MC("World Origin Marker (red sphere at 0,0,0)", () => _originMarkerOn, () => SetOriginMarker(!_originMarkerOn)),
                WithTip(MC("DeepSea Zone", () => _deepSeaOn, () => SetDeepSeaZone(!_deepSeaOn)), "The server's DeepSea bounds as a blue cube: 4000 m wide around (-5900, 0, 0), west of the map, with the radiation band around its edges."),   // DeepSeaZone.cs
                MI("Server Spawns (trees, ores, loot, animals)…", ShowServerSpawns),
                MI("Clear Server Spawns", () => SpClearAll()),
                MSep,
                MI("Terrain Layer View (cycle)", () => OnMenuView(11), Key.None, 11)),
            MS("Server Data",   // ServerOccNav.cs: the server's occlusion grid and AI nav mesh files
                MI("Load Occlusion File…", SdOpenOccDialog),
                MI("Load Nav Mesh File…", SdOpenNavDialog),
                MI("Load Ocean Patrol File…", SdOpenPatrolDialog),
                MSep,
                MI("Server Data Panel…", () => ShowServerDataPanel(-1)),
                MC("Show Occlusion", () => _occ != null && _sdOccShow, SdToggleOccShow),
                MC("Show Nav Mesh", () => _nav != null && _sdNavShow, SdToggleNavShow),
                MC("Show Ocean Patrol", () => _patrol != null && _sdPatShow, SdTogglePatrolShow),
                MI("Can A See B? (occlusion probe)", SdStartProbe),
                MSep,
                MI("Unload Server Data", SdUnloadAll)),
            MS("Windows",
                MC("Prefab Library", () => _browser?.Visible == true, ToggleBrowserWindow, Key.Tab),
                MC("Scene Hierarchy", () => _hier?.Visible == true, () => OnMenuView(4), Key.F1, 4),
                MC("Inspector", () => _insp?.Visible == true, () => { if (_insp != null) _insp.Visible = !_insp.Visible; }),
                MC("Brush Options (advanced)", () => _toolPanel?.Visible == true, () => { if (_toolPanel != null) _toolPanel.Visible = !_toolPanel.Visible; }),
                MSep,
                MI("Reset All Windows", ResetWindowPositions)),
            MI("Prefab Visibility Filter…", () => OnMenuView(12), Key.None, 12),
            MI("Time / Weather…", () => OnMenuView(8), Key.None, 8),
            MC("Flashlight", () => _flashlightOn, () => OnMenuView(13), Ctrl(Key.L), 13),
            MSep,
            MC("Info Text", () => !_hudHidden, () => OnMenuView(16), Key.None, 16),
            MC("Mini Map", () => !_minimapHidden, () => OnMenuView(17), Key.None, 17),
            MS("Window Mode",
                MC("Windowed", () => _winMode == WinWindowed, () => SetWindowMode(WinWindowed)),
                WithTip(MC("Borderless Windowed", () => _winMode == WinBorderless, () => SetWindowMode(WinBorderless)), "No system frame: Rust Build's own title bar (drag the empty part of the menu bar, double-click or □ to fill the screen, edges resize, ─ □ ✕ at the top right)"),
                MC("Fullscreen", () => _winMode == WinFullscreen, () => SetWindowMode(WinFullscreen))),
            MC("Fullscreen", () => GetWindow()?.Mode == Window.ModeEnum.Fullscreen, ToggleFullscreen, Alt(Key.Enter)),
            MSep,
            MI("Graphics Settings…", () => OpenSettings("Graphics"), Key.None, 190),
            MI("High-Quality Screenshot…", HqScreenshotMenu),
            WithKb(MC("Cinematic Mode…", () => _cinWin?.Visible == true, ToggleCinemaWindow), "view.cinema"),   // Cinema*.cs: camera paths, presets, MP4 recording
        };
        var tools = new List<MenuEntry>
        {
            MI("Select / Move", SetSelectMode, Key.Escape, 1),
            MC("Terrain Tool", () => _sculptMode, ToggleSculptMode, Key.T, 2),
            MC("Terrain Painter", () => _paintMode, TogglePaintMode, Key.G, 3),
            WithKb(MC("Terrain Sampler", () => _tsMode, ToggleTerrainSampler, Key.I), "tool.sampler"),   // TerrainSampler.cs
            WithTip(MC("Triggers And Colliders", () => _tcWin?.Visible == true, ToggleTriggersAndColliders), "Live list of the trigger volumes and colliders at the camera: water / terrain triggers, prefab and monument colliders, with layer and how deeply the camera is inside each shape."),   // TriggersAndColliders.cs
            MC("Prefab Brush", () => _brushMode, () => OnMenuTools(13), Key.F18, 13),
            WithKb(MC("Building Planner", () => _bpMode && !_bpBoatMode, ToggleBuildPlanner, Key.None, BpMenuId), "tool.planner"),   // was a toolbar button
            WithKb(MC("Boat Building Planner", () => _bpMode && _bpBoatMode, ToggleBoatPlanner), "tool.boatplanner"),   // BoatPlanner.cs
            WithKb(MC("Path Tools", () => _pathPanel?.Visible == true, () => OnMenuTools(11), Key.None, 11), "tool.paths"),
            MC("Train Tunnels", () => _tunnelMode, () => OnMenuTools(26), Key.None, 26),   // misc23: was Tools ▸ Paths
            MC("Play Mode (walk the map)", () => _playMode, () => OnMenuTools(25), Ctrl(Key.P), 25),
            MC("Skin Creator (sprays, wallpapers, icons)…", () => _skWin?.Visible == true, ToggleSkinEditor),   // SkinEditor.cs
            MC("Tattoo Editor (player head / body)…", () => _tatWin?.Visible == true, ToggleTattooEditor),   // TattooEditor.cs
            MSep,
            MS("Terrain",
                MI("Auto-Texture Terrain…", () => OnMenuTools(23), Key.None, 23),
                MC("Auto-Texture Brush", () => _autoTexMode, () => OnMenuTools(24), Key.F20, 24),
                MI("Custom Topology Layers…", () => OnMenuTools(22), Key.None, 22),
                MI("Fit Terrain to Selected Prefab", () => OnMenuTools(29), Key.None, 29),
                MSep,
                PftSub("Apply Prefab Terrain (selected)", false),
                PftSub("Apply Prefab Terrain (all prefabs)", true),
                MC("Apply Prefab Terrain on Placement", () => _pftOnPlace, TogglePrefabTerrainOnPlace, Key.None, PftMenuOnPlace),
                MC("Prefab Terrain Ghost", () => _pftGhostOn, () => { _pftGhostOn = !_pftGhostOn; PftSyncUi(); SavePrefs(); if (!_pftGhostOn) PftGhostClear(); })),
            MS("Prefabs",
                MI("Replace Prefabs…", () => OnMenuTools(17), Key.None, 17),
                MI("Replace All of Type with Clipboard", () => OnMenuTools(4), Key.None, 4),
                MI("Remove Duplicates…", () => OnMenuTools(14), Key.None, 14),
                MI("Break Prefab into Parts", () => OnMenuToolsMg(MgMenuBreak), Key.None, MgMenuBreak),
                MSep,
                MI("Generate Text Prefab…", () => OnMenuTools(16), Key.None, 16),
                MI("Create Prefabs from PNG…", () => OnMenuToolsMg(MgMenuPng), Key.None, MgMenuPng),
                MC("Wire / Stretch", () => _wireMode, () => OnMenuTools(15), Key.F19, 15),
                MI("Create Custom Prefab…", () => OnMenuTools(10), Key.None, 10),
                MI("Save Selection as Custom Prefab…", SaveSelectionAsCustomPrefab, Key.Insert),
                MC("Online Custom Prefabs…", () => _shWin?.Visible == true, OnlinePrefabsToggle),   // OnlinePrefabsUi.cs
                MSep,
                MI("Find Buried / Floating Prefabs…", () => OnMenuTools(30), Key.None, 30),
                WithTip(ME("Ground Floating Rocks", FloatingRocksMenuGround), "Rocks and cliffs whose underside or open bottom edge hangs in the air are lowered onto the ground (up to 2 m) or removed. On a map made in this session only rocks over ground changed after they were placed are touched. One undo step."),   // FloatingRocks.cs
                MI("Prefabs Near Camera…", ToggleNearbyPanel),
                MI("Prefab Test Grid (library search)…", () => OnMenuTools(31), Key.None, 31)),
            MS("Entities",
                MI("Entities Overview (NPC / vehicle / IO)…", () => OnMenuTools(12), Key.None, 12),
                MSep,
                MC("NPC Spawners…", () => EntPanelShown(0), ToggleNpcPlaceMode, Key.Z),
                MC("Vehicles…", () => EntPanelShown(1), ToggleVehiclePlaceMode, Key.Q),
                MC("Animals…", () => EntPanelShown(2), () => ToggleEntPanel(2)),   // Animals.cs
                MC("Place / Wire IO Entities", () => _ioMode, ToggleIoPlaceMode, Key.E),
                MC("Circuit Simulator…", () => _circPanel?.Visible == true, ToggleCircuitSim),   // CircuitSim.cs: step through IO circuits
                MSep,
                MI("Edit Loot Profiles…", ToggleLootPanel),
                MI("Edit Vending Profiles…", ToggleVendingPanel, Key.Quoteleft),
                MC("Dig Loot Areas…", () => _digWin?.Visible == true, ToggleDigWindow),   // DigLoot.cs
                MC("AI Zones…", () => _azWin?.Visible == true, ToggleAiZones),   // AiZones.cs
                MC("Mission Creator (Rust Royale)…", () => _misWin?.Visible == true, ToggleMissionCreator),   // MissionCreator.cs
                MC("Scene Creator (Rust Royale)…", () => _sceWin?.Visible == true, ToggleSceneCreator),   // SceneCreator.cs
                MI("Add Locks Automatically…", () => LocksAutoOpen(null)),   // AutoLocks.cs
                MC("Player Spawn Loadout…", () => _loWin?.Visible == true, ToggleLoadoutWindow),   // SpawnLoadout.cs
                MC("Spray Decals…", () => _sprWin?.Visible == true, ToggleSprayWindow),   // SprayDecals.cs
                MSep,
                WithKb(MI("Entity Data (sign image, skin, scale)…", OpenExtWindow), "ent.data")),
            MS("Map",
                MI("Resize Map…", () => OnMenuTools(7), Key.None, 7),
                MI("Crop Map…", OpenMapCropWindow),
                MI("Map Size (fix size value)…", ToggleMapSizePanel, Key.None, MenuIdMapSize),
                MI("Rotate Map CW (90°)", () => OnMenuFile(14), Key.None, 14),
                MI("Rotate Map CCW (90°)", () => OnMenuFile(15), Key.None, 15),
                WithTip(ME("Raise / Lower Whole Map…", OpenMapShiftWindow), "Shifts the heightmap and every prefab, model, boat, building block, path node, NPC / vehicle / IO spawn by the same metres so they stay on the shifted ground. The ocean surface stays at 0 m. One undo step."),   // MapShiftWindow.cs
                MI("Merge Map…", () => OnMenuTools(5), Key.None, 5),
                MSep,
                MI("Map Statistics…", () => OnMenuTools(18), Key.None, 18),
                MI("Map Data (stored data, images, profiles)…", OpenMapDataWindow),   // MapDataWin.cs
                WithTip(ME("Optimize 3D Model Data…", OpenCmOptimizeWindow), "Lists every imported 3D model stored in this map with its placements, triangles, textures and size. Reduce the selected model's geometry, texture size, format and quality, or clean model data no placement uses (both undoable)."),
                WithTip(MI("Fix Beach Spawn Areas", SpawnBeachesMenuFix), "Checks where new players can spawn and paints spawn beaches along the coast when the map has too few (one undo step)."),   // SpawnBeaches.cs
                WithTip(ME("Fix Rail Nodes…", FixRailNodesOpen), "Lists every rail path and how many aren't connected to another rail path or a prefab rail end, with the distance to the nearest rail node. Apply snaps the first and last node of every loose path (one undo step)."),   // FixRailNodes.cs
                new() { Label = "Tropical Map", Checked = () => _tropic, Run = () => TropicSet(!_tropic), EditOp = true, Tip = "White sand, clear blue shallows and brighter light, like the game's tropical islands. Saved with the map; the server plugin turns the tropical look on in game (one undo step)." },   // TropicalMap.cs
                MC("Spawn Populations and Trees…", () => _spWin?.Visible == true, ToggleSpawnPopWindow),   // SpawnPopulations.cs
                MI("Go To Coordinate…", () => OnMenuTools(19), Key.None, 19)),
            MS("Generation",
                MI("New Procedural Map…", () => OnMenuFile(20), Key.None, 20),
                MI("Rerun Generation Steps (open map)…", () => OnMenuFile(22), Key.None, 22),
                MC("Custom Prefabs (procedural placement)…", () => CpWinShown, ToggleCustomPrefabsWindow),   // CustomPrefabsProcWindow.cs
                MI("Double Check Work (flying prefabs, alpha)…", ShowDoubleCheck),
                MI("Double Check Rocks (delete + re-run rocks)…", DcRocksConfirm),
                WithTip(ME("Final Check (rivers, flying rails / roads)", FinalCheckMenu), "What the end of a procedural run does, on the open map: river water and banks (no river edge over lower ground, no water over the open sea), rails beside rails, ground filled back under rails / roads over air, ground in the train's way, rocks in the air, piers in a lane. Undoable."),   // FinalCheck.cs
                ME("Fix Moved Monument Origins…", ShowMovedOrigins),
                MC("Dungeon Generator…", () => _dgWin?.Visible == true, ToggleDungeonWindow),   // DungeonGenerator.cs
                MC("Cave Generator…", () => _cvWin?.Visible == true, ToggleCaveWindow),   // CaveGenerator.cs
                MC("Road Tunnel Generator…", () => _rtlWin?.Visible == true, ToggleRoadTunnelWindow),   // RoadTunnelsUi.cs
                MC("Island Link…", () => _nzWin?.Visible == true, ToggleIslandLinkWindow),   // IslandLinkUi.cs
                MC("Rebuild Underground Rail Network…", () => _undergroundRailRebuildWin?.Visible == true, () => UndergroundRailRebuildToggle(false)),   // UndergroundRailRebuild.cs
                MC("Underwater Lab Generator…", () => _uwWin?.Visible == true, ToggleUwLabWindow),   // UnderwaterLabsUi.cs
                MC("Iceberg Build Rooms…", () => _iceWin?.Visible == true, ToggleIceWindow),   // IcebergRoomsUi.cs
                MI("Procedural Terrain (noise)…", () => OnMenuTools(9), Key.None, 9)),
            MS("Simulations",
                MC("Cargo Ship Test…", () => _cargoUi != null && GodotObject.IsInstanceValid(_cargoUi.Panel) && _cargoUi.Panel.Visible, ToggleCargoSimWindow),
                MI("CH47 Assault (nearest oil rig)…", () => { Ch47ShowWindow(); Ch47StartNearest(); }),
                MI("CH47 Clearance Check (nearest oil rig)…", () => { Ch47ShowWindow(); Ch47ColCheckNearest(); }),
                MC("APC (Bradley) Test…", () => _apcUi != null && GodotObject.IsInstanceValid(_apcUi.Panel) && _apcUi.Panel.Visible, ToggleApcSimWindow),
                MI("APC (Bradley) Check Only…", () => { ApcShowWindow(); ApcCheckStart(_apcUiRoute?.Selected ?? 0, false); }),
                MC("Train Test…", () => _trUi != null && GodotObject.IsInstanceValid(_trUi.Panel) && _trUi.Panel.Visible, ToggleTrainSimWindow),   // TrainTest.cs
                MC("Road Bradley (road patrol)…", () => _brdUi != null && GodotObject.IsInstanceValid(_brdUi.Panel) && _brdUi.Panel.Visible, ToggleRoadBradleyWindow),   // SimRoadBradley.cs
                MC("Oil Rig Locked Crates", () => _rigCratesOn, ToggleRigCrates),
                MI("CH47 Route Run (crate drops)…", () => { RsShowWindow(0); RsStart(0, true); }),   // SimRouteRuns.cs
                MI("Crate Event Run (CH47 + heavy scientists)…", () => { RsShowWindow(1); RsStart(1, true); })),
            MS("Utilities",
                MI("Compare Bundles (main vs staging)…", ToggleComparePanel, Key.None, CmpMenuId),
                MC("Effects Tester (particles, sounds, lights)…", () => _ftWin?.Visible == true, ToggleFxTester),   // FxTester.cs
                MC("Bundle Explorer (browse / extract game files)…", () => _bxWin?.Visible == true, ToggleBundleExplorer),   // BundleExplorer.cs
                MC("OBJ Editor (add missing materials and textures)…", () => _oeWin?.Visible == true, ToggleObjEditor),   // ObjEditor.cs
                MI("Prefab ID History…", () => ShowPidList(PidHistoryReport(), "Prefab ID history"), Key.None, PidMenuId),
                MI("Job Editor (command-line jobs)…", OpenJobEditor),   // JobEditor.cs
                WithKb(MC("Server Plugin…", () => _pbWin?.Visible == true, TogglePluginBuildWindow), "ent.plugin"),   // ServerPluginWindow.cs
                MSep,
                MI("AI Assistant Settings…", () => OpenSettings("AI Assistant")),   // McpUi.cs
                MC("AI Assistant Activity Log", () => _mcpLogWin?.Visible == true, () => ToggleMcpLogWindow(false))),
        };
        var help = new List<MenuEntry>
        {
            WithKb(MI("How To…", OpenHowTo), "help.howto"),   // HowTo*.cs: the built-in how-to (works offline)
            MI("Keyboard Shortcuts", DebugKeys, Key.F16, 1),
            MC("Console", () => _conWin?.Visible == true, ToggleConsole),   // Console.cs: log of every message
            MI("Check for Updates…", UpdCheckManual),   // UpdateCheck.cs
            MI("Upload Map…", ToggleUploadWindow),   // MapUpload.cs
            MI("Clear All Data and Settings…", ConfirmDataReset),   // DataReset.cs
            MSep,
            MI("About RustBuild", ToggleAbout, Key.None, 2),
        };
        return new() { ("File", file), ("Edit", edit), ("View", view), ("Tools", tools), ("Help", help) };
    }

    void BuildMenuBar()
    {
        var layer = new CanvasLayer { Name = "MenuLayer", Layer = 2 };
        AddChild(layer);
        _menuLayer = layer;
        _menuBar = new MenuBar { Name = "MenuBar" };
        layer.AddChild(_menuBar);
        _menuBar.Size = new Vector2(GetViewport().GetVisibleRect().Size.X, 0); // full-width top bar
        _recentMenu = new PopupMenu { Name = "RecentFiles" };
        _recentMenu.IdPressed += OnMenuRecent;
        _menuMap.Clear();
        foreach (var (title, items) in CoopMarkViewerMenus(MenuSpec()))   // CoopRoles.cs: map-changing items greyed out for co-op viewers
        {
            var pm = new PopupMenu { Name = title };
            _menuBar.AddChild(pm);
            FillMenu(pm, items);
        }
        RebuildRecentMenu();
        RefreshMenuAccels();   // Keybinds.cs: accelerators show the current bindings
        _menuBar.SetProcessShortcutInput(false);   // accelerators are labels only; _UnhandledInput owns the keys
        HowToHookMenus();   // HowTo.cs: F1 on a menu item opens its how-to
    }

    void FillMenu(PopupMenu pm, List<MenuEntry> items)
    {
        var map = new Dictionary<long, MenuEntry>();
        _menuMap[pm] = map;
        var taken = new HashSet<int>();
        foreach (var it in items) if (it.Id >= 0 && !taken.Add(it.Id)) it.Id = -1;   // keep legacy ids unique per popup
        int next = 1000;
        foreach (var it in items)
        {
            if (it.IsSep) { pm.AddSeparator(); continue; }
            int id = it.Id >= 0 ? it.Id : next++;
            while (it.Id < 0 && taken.Contains(id)) id = next++;
            taken.Add(id);
            if (it.Sub != null || it.SubNode != null)
            {
                var sub = it.SubNode ?? new PopupMenu { Name = "Sub_" + new string(it.Label.Where(char.IsLetterOrDigit).ToArray()) };
                if (it.Sub != null) FillMenu(sub, it.Sub);
                pm.AddSubmenuNodeItem(it.Label, sub, id);
            }
            else if (it.Checked != null) pm.AddCheckItem(it.Label, id, it.Accel);
            else pm.AddItem(it.Label, id, it.Accel);
            if (it.Tip != null) pm.SetItemTooltip(pm.GetItemIndex(id), it.Tip);
            map[id] = it;
        }
        pm.AboutToPopup += () => RefreshMenu(pm);
        pm.IdPressed += id =>
        {
            if (!map.TryGetValue(id, out var e) || e.Run == null || CoopMenuRefused(e)) return;
            try { e.Run(); }
            catch (Exception ex) { GD.PrintErr($"[menu] '{e.Label}' failed: {ex.Message}"); }
        };
    }

    void RefreshMenu(PopupMenu pm)
    {
        if (!_menuMap.TryGetValue(pm, out var map)) return;
        foreach (var (id, e) in map)
        {
            int ix = pm.GetItemIndex((int)id);
            if (ix < 0) continue;
            try
            {
                if (e.Checked != null) pm.SetItemChecked(ix, e.Checked());
                bool on = !(e.EditOp && CoopViewOnly);
                if (pm.IsItemDisabled(ix) == on) pm.SetItemDisabled(ix, !on);
            }
            catch (Exception ex) { GD.PrintErr($"[menu] refresh '{e.Label}': {ex.Message}"); }
        }
    }

    // ---------------- actions that only existed as inline key code ----------------
    void ToggleBrowserWindow() { if (_browser != null) _browser.Visible = !_browser.Visible; }
    void ToggleSocketsView() { _socketsVisible = !_socketsVisible; _socketedInst = null; ShowSockets(_selected); }
    void ToggleSculptMode() { _sculptMode = !_sculptMode; if (_sculptMode) _paintMode = false; _sculpting = false; _painting = false; }
    void TogglePaintMode() { _paintMode = !_paintMode; if (_paintMode) _sculptMode = false; _painting = false; _sculpting = false; }
    void ToggleNpcPlaceMode() => ToggleEntPanel(0);       // EntityPanel.cs (NPC Spawner prefab + NPC panel)
    void ToggleVehiclePlaceMode() => ToggleEntPanel(1);   // EntityPanel.cs (real vehicle prefabs)
    void ToggleIoPlaceMode()
    {
        IOSetMode(!_ioMode);   // IOEdit.cs: panel, checkbox and status follow the mode
    }
    void ToggleVendingPanel() => ToggleProfileEditor(true);   // LootVending.cs (Vending Profile Manager)
    void ToggleLootPanel() => ToggleProfileEditor(false);     // LootVending.cs (Loot Profile Manager)
    // Insert with an empty selection is a headless round-trip test; from the menu it needs a selection.
    void SaveSelectionAsCustomPrefab()
    {
        if (_selected == null && _selection.Count == 0) { if (_status != null) _status.Text = "Select the prefabs to save as a custom prefab first."; GD.Print("[custom] nothing selected"); return; }
        InsertCustomPrefab();
    }

}
