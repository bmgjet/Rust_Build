using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Prefab Library: filter by type check boxes and a search
// that matches every typed word in any order ("generator static"). Types come from the prefab path; IO / entity / sign /
// spawner / loot / vehicle / NPC also from the script classes on the prefab's root GameObject (Rust class families from
// the server assembly). Classes are read on idle frames only while such a box is ticked, then cached in user://.
// Ticked boxes combine as "any of"; none ticked = every prefab.
public partial class Main
{
    const int LtMonument = 0, LtIO = 1, LtEntity = 2, LtSign = 3, LtItem = 4, LtSpawner = 5, LtLoot = 6, LtRock = 7, LtVeg = 8,
        LtBuilding = 9, LtDeploy = 10, LtVehicle = 11, LtNpc = 12, LtFx = 13, LtVolume = 14, LtProp = 15, LtCustom = 16, LtModding = 17;
    static readonly (string name, string tip)[] LibTypes =
    {
        ("Monument", "Monuments (…/monument/…)"),
        ("IO", "IO / electric entities (IOEntity classes, …/io/…, player IO entities)"),
        ("Entity", "Anything that spawns as a game entity (root class derives from BaseEntity)"),
        ("Sign", "Signs, neon signs, photo frames, sign props"),
        ("Item", "Item world / view models: weapons, tools, clothing, ammo, food, resources"),
        ("Spawner", "Spawners and spawn points (NPC, animal, loot, vehicle)"),
        ("Loot", "Loot containers: crates, barrels, loot spawners"),
        ("Rock / Cliff", "Rocks, cliffs, rock formations, ice sheets"),
        ("Vegetation", "Trees, bushes, plants, grass, cactus"),
        ("Building", "Building blocks and building parts"),
        ("Deployable", "Player deployables (…/prefabs/deployable/…)"),
        ("Vehicle", "Vehicles and vehicle parts"),
        ("NPC / Animal", "NPCs, scientists, animals"),
        ("Effect / Sound", "Effects, particles, decals and sounds"),
        ("Volume", "Volumes and triggers"),
        ("Prop / Structure", "Props, structures, decor, junk piles"),
        ("Custom", "Your custom prefabs (Custom folder)"),
        ("Modding", "Modding prefabs (…/modding/…) and spawners"),
    };
    const int LtClassMask = (1 << LtIO) | (1 << LtEntity) | (1 << LtSign) | (1 << LtSpawner) | (1 << LtLoot) | (1 << LtVehicle) | (1 << LtNpc) | (1 << LtModding);

    static readonly HashSet<string> IoClassNames = new(("ANDSwitch AirfieldAirdropTerminal AirfieldCallChinookTerminal AppIOEntity AudioAlarm AudioVisualisationEntity AudioVisualisationEntityLight AutoTurret BaseDetector BigWheelGame BiofuelGenerator CCTV_RC CableTunnel CardReader CeilingLight Chandelier ChargeUpIOEntity ChristmasLights CoalingTower CommandBlock ComputerStationIO ConnectedSpeaker ContainerIOEntity CustomDoorManipulator CustomTimerSwitch DeployableBoomBox DigitalClock DiscoFloor DoorManipulator DummySwitch ElectricBattery ElectricFurnaceIO ElectricGenerator ElectricSwitch ElectricWaterWheel ElectricWindmill ElectricalBlocker ElectricalBranch ElectricalCombiner ElectricalDFlipFlop ElectricalHeater Elevator ElevatorStatic FlasherLight FluidSwitch FogMachine Fridge FuelElectricGenerator FuelGenerator FuseBox GasStationCarGarage HBHFSensor Hopper IOEntity Igniter IndustrialConveyor IndustrialCrafter IndustrialEntity IndustrialStorageAdaptor InvisibleVendingMachine ItemBasedFlowRestrictor ItemRestrictedWheelSwitch LaserDetector LaserLight LiquidContainer LiquidContainerCrude MicrophoneStandIOEntity ModularCarGarage NPCAutoTurret NPCVendingMachine NeonSign ORSwitch OilSwitchBroadcast OrientableLight PaddlingPool PaintableReactiveTarget PanelLight PowerCounter PoweredRemoteControlEntity PoweredWaterPurifier PowergridIOAccessPoint PressButton PressButton_TrainTunnel PressurePad ProgressDoor RANDSwitch RFBroadcaster RFReceiver ReactiveTarget RentableShopVendingMachine RespawnableLootFridge SamSite SearchLight SeismicSensor Signage SimpleLight SirenLight SlidingProgressDoor SmartAlarm SmartSwitch SnowMachine SolarPanel SpinnerWheel Splitter SpookySpeaker Sprinkler StorageMonitor StringLights StrobeLight Telephone TeslaCoil TimerSwitch VendingMachine WaterCatcher WaterPump WaterPurifier WaterTreatmentWaterCatcher WaterTreatmentWaterTank WaterWell WheelSwitch XORSwitch").Split(' '));
    static readonly HashSet<string> SignClassNames = new("BigWheelGame FlagTogglePhotoFrame NeonSign OrnateFrame PaintableReactiveTarget PhotoFrame ShutterFrame Signage SpinnerWheel".Split(' '));
    static readonly HashSet<string> SpawnClassNames = new("AiLocationSpawner BaseSpawnPoint GameModeSpawnGroup GenericSpawnPoint JunkPileWaterSpawner JunkpileNPCSpawner NPCSpawner RadialSpawnPoint ScientistSpawner SingleSpawn SpaceCheckingSpawnPoint SpawnGroup VehicleSpawnPoint IndividualSpawner".Split(' '));
    static readonly HashSet<string> NpcClassNames = new("ApartmentVendor BanditGuard BaseAnimalNPC BaseFishNPC BaseNpc BasePet BasePlayer FrankensteinPet GingerbreadNPC HumanNPC LivestockVendor NPCApartmentSecurity NPCFarmAccess NPCMissionProvider NPCPlayer NPCShopKeeper NPCSimpleMissionProvider NPCTalking ScarecrowNPC ScientistNPC TunnelDweller TutorialNPC UnderwaterDweller VehicleVendor Zombie".Split(' '));
    static readonly System.Text.RegularExpressions.Regex SignRx = new(@"(^|[/_. -])signs?([/_. -]|$)|neon|photoframe|picture_frame", System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex RockRx = new(@"^rocks?[_\-. 0-9]|boulder|cliff|formation|ice_sheet", System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly string[] ItemDirs = { "assets/prefabs/weapons/", "assets/prefabs/tools/", "assets/prefabs/clothes/", "assets/prefabs/ammo/", "assets/prefabs/food/", "assets/prefabs/weapon mods/", "assets/prefabs/componentitems/", "assets/prefabs/resource/", "assets/prefabs/instruments/", "assets/prefabs/tea/" };

    int _libTypeMask;                                         // ticked boxes
    bool LibTypesActive => _libTypeMask != 0;
    readonly Dictionary<string, int> _libPathTypes = new(StringComparer.OrdinalIgnoreCase);   // path-derived bits
    readonly Dictionary<string, int> _libClsTypes = new(StringComparer.OrdinalIgnoreCase);    // class-derived bits (| 1<<30 = read)
    const int LtRead = 1 << 30;
    Button _ltToggle; HFlowContainer _ltFlow; Label _ltInfo; readonly List<CheckBox> _ltBoxes = new();
    float _ltGrow; int _ltScanIx; ServerSpawnsTicker _ltScanTicker; bool _ltCacheLoaded;
    string[] _libTokens = Array.Empty<string>(); string _libTokensFor;

    void BuildLibraryTypeFilter(VBoxContainer box)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);
        _ltToggle = new Button { Text = "Filter by type ▸", Flat = true, FocusMode = Control.FocusModeEnum.None, Alignment = HorizontalAlignment.Left, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Show only prefabs of the ticked types" };
        var clear = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Clear the search text and untick every type" };
        clear.Pressed += () =>
        {
            if (_search != null) _search.Text = "";
            foreach (var c in _ltBoxes) c.SetPressedNoSignal(false);
            LibTypesChanged();
        };
        row.AddChild(_ltToggle); row.AddChild(clear);
        box.AddChild(row);
        _ltFlow = new HFlowContainer { Visible = false };
        _ltFlow.AddThemeConstantOverride("h_separation", 2);
        _ltFlow.AddThemeConstantOverride("v_separation", 0);
        for (int i = 0; i < LibTypes.Length; i++)
        {
            var cb = new CheckBox { Text = LibTypes[i].name, TooltipText = LibTypes[i].tip, FocusMode = Control.FocusModeEnum.None };
            cb.AddThemeFontSizeOverride("font_size", 12);
            cb.Toggled += _ => LibTypesChanged();
            _ltBoxes.Add(cb); _ltFlow.AddChild(cb);
        }
        box.AddChild(_ltFlow);
        _ltInfo = new Label { Visible = false, Modulate = new Color(1, 1, 1, 0.7f) };
        _ltInfo.AddThemeFontSizeOverride("font_size", 12);
        box.AddChild(_ltInfo);
        _ltToggle.Pressed += () => { _ltFlow.Visible = !_ltFlow.Visible; LtToggleText(); _ = LtFitWindow(); };
    }

    // The boxes take room from the tree: once laid out, grow the window by what the tree lost (within the screen and
    // the window caps); closing them gives that height back.
    async System.Threading.Tasks.Task LtFitWindow()
    {
        float tree0 = _tree.Size.Y;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        float vh = GetViewport().GetVisibleRect().Size.Y;
        float add = _ltFlow.Visible ? Mathf.Max(0f, tree0 - _tree.Size.Y) : -_ltGrow;
        float target = Mathf.Clamp(_browser.Size.Y + add, 0f, Mathf.Min(vh - _browser.Position.Y - 8f, MaxWinH()));
        _ltGrow = _ltFlow.Visible ? Mathf.Max(0f, target - _browser.Size.Y) : 0f;
        _browser.Size = new Vector2(_browser.Size.X, target);
        if (_winSize != null && _winSize.ContainsKey(_browser.Name)) _winSize[_browser.Name] = _browser.Size;   // WindowResize.cs keeps it
    }

    void LtToggleText()
    {
        int n = 0; for (int i = 0; i < 31; i++) if ((_libTypeMask & (1 << i)) != 0) n++;
        if (_ltToggle != null) _ltToggle.Text = $"Filter by type {(_ltFlow.Visible ? "▾" : "▸")}{(n > 0 ? $"  ({n} on)" : "")}";
    }

    void LibTypesChanged()
    {
        _libTypeMask = 0;
        for (int i = 0; i < _ltBoxes.Count; i++) if (_ltBoxes[i].ButtonPressed) _libTypeMask |= 1 << i;
        LtToggleText();
        if ((_libTypeMask & LtClassMask) != 0) LtStartScan();
        RebuildPrefabTree(_search?.Text ?? "");
    }

    bool LibMatch(string path, string filter)
    {
        if (_libTokensFor != filter) { _libTokensFor = filter; _libTokens = SearchTokens(filter); }
        if (!SearchMatch(path, _libTokens)) return false;
        if (_cbe != null && (LibTypeBits(path) & (1 << LtEntity)) == 0 && !(path.StartsWith("assets/prefabs/", StringComparison.OrdinalIgnoreCase) && CbeSpawnable(path))) return false;   // CopyPaste Editor: only prefabs the game spawns as entities
        return _libTypeMask == 0 || (LibTypeBits(path) & _libTypeMask) != 0;
    }
    bool LibMatchCustom(string name, string filter)
    {
        if (_libTokensFor != filter) { _libTokensFor = filter; _libTokens = SearchTokens(filter); }
        return SearchMatch(name, _libTokens) && (_libTypeMask == 0 || (_libTypeMask & (1 << LtCustom)) != 0);
    }

    int LibTypeBits(string path)
    {
        if (!_libPathTypes.TryGetValue(path, out int bits)) { bits = LibPathTypes(path); _libPathTypes[path] = bits; }
        if (_libClsTypes.TryGetValue(path, out int cb)) bits |= cb & ~LtRead;
        else if (path.StartsWith("assets/prefabs/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("assets/rust.ai/", StringComparison.OrdinalIgnoreCase)) bits |= 1 << LtEntity;   // until the classes are read
        if ((bits & (1 << LtSpawner)) != 0) bits |= 1 << LtModding;
        return bits;
    }

    static int LibPathTypes(string path)
    {
        string p = path.ToLowerInvariant();
        string f = System.IO.Path.GetFileName(p);
        int b = 0;
        void T(int t, bool on) { if (on) b |= 1 << t; }
        T(LtMonument, p.Contains("/monument/") || p.Contains("/monuments/"));
        T(LtIO, p.Contains("/io/") || p.Contains("playerioents") || p.Contains("/electric"));
        T(LtSign, SignRx.IsMatch(p));
        T(LtItem, ItemDirs.Any(d => p.StartsWith(d)) || f.Contains(".worldmodel") || f.Contains(".viewmodel") || f.EndsWith(".item.prefab"));
        bool sp = f.Contains("spawner") || f.Contains("spawnpoint") || f.Contains("spawn_point") || (f.Contains("spawn") && !p.Contains("/autospawn/"));
        T(LtSpawner, sp);
        T(LtModding, p.Contains("/modding/") || sp);
        T(LtLoot, p.Contains("/lootables/") || p.Contains("/dmloot/") || f.Contains("loot") || f.StartsWith("crate") || f.Contains("_crate") || (f.Contains("barrel") && !p.Contains("/weapon")));
        T(LtRock, (p.Contains("/nature/rock") || RockRx.IsMatch(f) || p.Contains("rock_formation") || p.Contains("/cliff")) && !p.StartsWith("assets/prefabs/"));
        T(LtVeg, p.Contains("/nature/tree") || p.Contains("treessource") || p.Contains("/plants/") || p.Contains("/overgrowth/") || p.Contains("bush") || p.Contains("grass") || p.Contains("cactus")
                 || p.Contains("sapling") || p.Contains("/autospawn/clutter/") || (p.Contains("/autospawn/resource/") && !p.Contains("ore")));
        T(LtBuilding, p.StartsWith("assets/prefabs/building core/") || p.StartsWith("assets/prefabs/building/") || p.StartsWith("assets/content/building/"));
        T(LtDeploy, p.StartsWith("assets/prefabs/deployable/"));
        T(LtVehicle, p.Contains("/vehicles/") || p.StartsWith("assets/prefabs/vehicle"));
        T(LtNpc, p.StartsWith("assets/prefabs/npc/") || p.StartsWith("assets/rust.ai/") || p.Contains("/modding/ai/"));
        T(LtFx, p.Contains("/fx/") || p.Contains("/effects/") || p.Contains("/content/sound") || p.Contains("kriptofx") || p.Contains("/decals/") || p.Contains("mesh decals"));
        T(LtVolume, p.Contains("volumes_and_triggers") || f.Contains("trigger") || f.Contains("volume"));
        T(LtProp, p.StartsWith("assets/content/props/") || p.StartsWith("assets/content/structures/") || p.Contains("/autospawn/decor/") || p.Contains("junkpile") || p.StartsWith("assets/prefabs/misc/") || p.StartsWith("assets/bundled/prefabs/modding/cubes/"));
        return b;
    }

    static int LibClassTypes(List<string> cls, bool rb)
    {
        int b = LtRead;
        foreach (var c in cls)
        {
            if (EntityClassNames.Contains(c)) b |= 1 << LtEntity;
            if (IoClassNames.Contains(c)) b |= 1 << LtIO;
            if (SignClassNames.Contains(c)) b |= 1 << LtSign;
            if (SpawnClassNames.Contains(c)) b |= 1 << LtSpawner;
            if (LootClasses.Contains(c)) b |= 1 << LtLoot;
            if (VehicleClasses.Contains(c) && rb) b |= 1 << LtVehicle;
            if (NpcClassNames.Contains(c)) b |= 1 << LtNpc;
        }
        return b;
    }

    // ---- class read: idle frames (≤5 ms each), only while a class-based box is ticked; cached per client build ----
    string LtCachePath => UserFile("library_types.txt");
    string LtSig => $"v2|{(FerriteReady ? "ferrite" : "unity")}|{bundles?.FileCount}|{bundles?.AssetCount}|{pool?.Count}";

    void LtStartScan()
    {
        if (_allPaths == null || bundles == null) return;
        if (!_ltCacheLoaded) { _ltCacheLoaded = true; LtLoadCache(); }
        if (_libClsTypes.Count >= _allPaths.Count || _ltScanTicker != null) { LtInfo(); return; }
        _ltScanTicker = new ServerSpawnsTicker { Name = "LibTypeScan", OnTick = LtScanTick };
        AddChild(_ltScanTicker);
        LtInfo();
    }

    void LtScanTick(double delta)
    {
        if (((_libTypeMask & LtClassMask) == 0 && _cbe == null) || _busyExclusive || MapLoading) return;   // the CopyPaste Editor's entity filter needs the classes too   // paused: nothing needs it / the map is busy
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int done = 0;
        while (_ltScanIx < _allPaths.Count && sw.Elapsed.TotalMilliseconds < 5.0)
        {
            string p = _allPaths[_ltScanIx++];
            if (_libClsTypes.ContainsKey(p)) continue;
            int b = LtRead;
            try { var cls = RootScriptClasses(ResolveDataGo(p), out bool rb); b = LibClassTypes(cls, rb); } catch { }
            _libClsTypes[p] = b; done++;
        }
        if (_ltScanIx >= _allPaths.Count)
        {
            _ltScanTicker.QueueFree(); _ltScanTicker = null;
            LtSaveCache();
            GD.Print($"[library] prefab classes read: {_libClsTypes.Count}");
            RebuildPrefabTree(_search?.Text ?? "");
        }
        else if (Engine.GetProcessFrames() % 30 == 0) RebuildPrefabTree(_search?.Text ?? "");   // results fill in as they are read
        LtInfo();
    }

    void LtInfo()
    {
        if (_ltInfo == null) return;
        bool scanning = _ltScanTicker != null && _allPaths != null && _allPaths.Count > 0;
        _ltInfo.Visible = scanning;
        if (scanning) _ltInfo.Text = $"Reading prefab types… {100 * _libClsTypes.Count / Math.Max(1, _allPaths.Count)}%";
    }

    void LtLoadCache()
    {
        try
        {
            if (!System.IO.File.Exists(LtCachePath)) return;
            var lines = System.IO.File.ReadAllLines(LtCachePath);
            if (lines.Length == 0 || lines[0] != LtSig) return;
            for (int i = 1; i < lines.Length; i++)
            {
                int tab = lines[i].LastIndexOf('\t');
                if (tab > 0 && int.TryParse(lines[i].AsSpan(tab + 1), out int b)) _libClsTypes[lines[i][..tab]] = b;
            }
        }
        catch (Exception ex) { GD.Print("[library] type cache unreadable: " + ex.Message); }
    }

    void LtSaveCache()
    {
        try
        {
            var sb = new System.Text.StringBuilder(LtSig).Append('\n');
            foreach (var kv in _libClsTypes) sb.Append(kv.Key).Append('\t').Append(kv.Value).Append('\n');
            System.IO.File.WriteAllText(LtCachePath, sb.ToString());
        }
        catch (Exception ex) { GD.Print("[library] type cache not saved: " + ex.Message); }
    }

    // ---- verifier: search words in any order, type boxes (one at a time), library leaf counts ----
    int LibLeafCount()
    {
        int n = 0;
        void Walk(TreeItem it) { for (var c = it.GetFirstChild(); c != null; c = c.GetNext()) { if (c.GetMetadata(0).VariantType != Variant.Type.Nil) n++; Walk(c); } }
        var r = _tree?.GetRoot(); if (r != null) Walk(r);
        return n;
    }
    bool LibHasLeaf(string pathPart)
    {
        bool hit = false;
        void Walk(TreeItem it) { for (var c = it.GetFirstChild(); c != null && !hit; c = c.GetNext()) { var md = c.GetMetadata(0); if (md.VariantType != Variant.Type.Nil && md.AsString().Contains(pathPart)) hit = true; Walk(c); } }
        var r = _tree?.GetRoot(); if (r != null) Walk(r);
        return hit;
    }

}
