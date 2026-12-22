using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// NPC spawners and vehicles (ScientistSpawner / BaseVehicle + NPCToolPanel):
//   • Both are ordinary prefabs in the map editor's world: picked from the prefab list ("NPC Spawner" =
//     assets/prefabs/npc/scientist/scientistspawn.prefab, vehicles = the real vehicle prefabs), selected with a click,
//     moved / rotated with the gizmo, duplicated and deleted like any prefab — but saved into their own map blobs
//     (npcspawnpoints: npcType, respawnMin/Max, position, category "Decor"; vehiclespawnpoints: PrefabData id,
//     position, full euler rotation, scale 1) instead of the world prefab list.
//   • Selecting an NPC spawner shows the NPC panel (NPC Type, Respawn Min, Respawn Max in seconds; Health, Damage ×, Aim cone ×
//     and Corpse loot: the NPC's own combat settings and a map loot profile its corpse is filled from, blank = the game's).
// Here the entity records (_npc / _vehicle, the lists the blob writers, undo and co-op items use) stay the data; every
// record gets a proxy Inst that is NOT in `instances` (never written as a world prefab, never sent as a co-op prefab):
// NPC spawner = the usual placeholder sphere, vehicle = the actual vehicle prefab model. Proxies are picked, selected
// and moved by the normal selection / gizmo code; EntTick writes a moved proxy back into its record.
public partial class Main
{
    static readonly HashSet<Inst> EntProxySet = new();
    sealed class EntProxy { public Inst Ins; public GTransform Synced; public uint VehId; public Label3D Lbl; }
    readonly List<EntProxy> _npcProx = new(), _vehProx = new();
    bool _entSyncing;

    // Placeable vehicles: every client prefab whose root carries one of the standard BaseVehicle classes
    // (survey: DebugScanVehicles) minus bases / modules / deployables, plus the hot air balloon (on the standard vehicle list).
    static readonly string[] VehicleCatalog =
    {
        "assets/content/vehicles/minicopter/minicopter.entity.prefab",
        "assets/content/vehicles/scrap heli carrier/scraptransporthelicopter.prefab",
        "assets/content/vehicles/attackhelicopter/attackhelicopter.entity.prefab",
        "assets/prefabs/npc/ch47/ch47.entity.prefab",
        "assets/prefabs/deployable/hot air balloon/hotairballoon.prefab",
        "assets/content/vehicles/boats/rowboat/rowboat.prefab",
        "assets/content/vehicles/boats/rhib/rhib.prefab",
        "assets/content/vehicles/boats/rhib/rhib.deepsea.prefab",
        "assets/content/vehicles/boats/kayak/kayak.prefab",
        "assets/content/vehicles/boats/tugboat/tugboat.prefab",
        "assets/content/vehicles/submarine/submarinesolo.entity.prefab",
        "assets/content/vehicles/sedan_a/sedantest.entity.prefab",
        "assets/content/vehicles/modularcar/2module_car_spawned.entity.prefab",
        "assets/content/vehicles/modularcar/3module_car_spawned.entity.prefab",
        "assets/content/vehicles/modularcar/4module_car_spawned.entity.prefab",
        "assets/content/vehicles/modularcar/car_chassis_2module.entity.prefab",
        "assets/content/vehicles/modularcar/car_chassis_3module.entity.prefab",
        "assets/content/vehicles/modularcar/car_chassis_4module.entity.prefab",
        "assets/content/vehicles/snowmobiles/snowmobile.prefab",
        "assets/content/vehicles/snowmobiles/tomahasnowmobile.prefab",
        "assets/content/vehicles/bikes/motorbike.prefab",
        "assets/content/vehicles/bikes/motorbike_sidecar.prefab",
        "assets/content/vehicles/bikes/pedalbike.prefab",
        "assets/content/vehicles/bikes/pedaltrike.prefab",
        "assets/content/vehicles/crane_magnet/magnetcrane.entity.prefab",
        "assets/content/vehicles/trains/workcart/workcart.entity.prefab",
        "assets/content/vehicles/trains/workcart/workcart_aboveground.entity.prefab",
        "assets/content/vehicles/trains/workcart/workcart_aboveground2.entity.prefab",
        "assets/content/vehicles/trains/locomotive/locomotive.entity.prefab",
        "assets/content/vehicles/sedan_a/sedanrail.entity.prefab",
        "assets/content/vehicles/trains/wagons/trainwagona.entity.prefab",
        "assets/content/vehicles/trains/wagons/trainwagonb.entity.prefab",
        "assets/content/vehicles/trains/wagons/trainwagonc.entity.prefab",
        "assets/content/vehicles/trains/wagons/trainwagonunloadable.entity.prefab",
        "assets/content/vehicles/trains/wagons/trainwagonunloadablefuel.entity.prefab",
        "assets/content/vehicles/trains/caboose/traincaboose.entity.prefab",
        "assets/content/vehicles/horse/ridablehorse.prefab",   // Animals.cs: the horse is a vehicle spawn
    };
    static readonly HashSet<string> VehicleCatalogSet = new(VehicleCatalog);
    static bool IsVehiclePath(string p) => p != null && (VehicleCatalogSet.Contains(p) || p.Contains("/modularcar/admin_prefabs/"));

    static string VehicleDisplayName(string path)
    {
        if (string.IsNullOrEmpty(path)) return "?";
        string f = System.IO.Path.GetFileNameWithoutExtension(path).Replace(".entity", "");
        return f;
    }

    // ---------------------------------------------------------------- proxies
    StandardMaterial3D _npcSphereMat;
    Node3D MakeNpcVisual()
    {
        _npcSphereMat ??= new StandardMaterial3D
        {
            AlbedoColor = new Color(0.95f, 0.25f, 0.2f, 0.55f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            EmissionEnabled = true, Emission = new Color(0.6f, 0.08f, 0.05f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        };
        var root = new Node3D { Name = "NpcSpawner" };
        root.AddChild(new MeshInstance3D { Name = "Sphere", Mesh = new SphereMesh { Radius = 0.75f, Height = 1.5f }, MaterialOverride = _npcSphereMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Position = new Vector3(0, 0.75f, 0) });
        return root;
    }

    Node3D MakeVehicleVisual(uint id, out string path)
    {
        path = pool?.TryGet(id);
        Node3D node = null;
        if (path != null && bundles != null)
        {
            try { var go = ResolveDataGo(path); if (go != null) node = PlacePrefab(go, path, Vector3.Zero, 0f); }
            catch (System.Exception ex) { GD.PrintErr($"[vehicle] model {path}: {ex.Message}"); }
            if (node != null && CountMeshes(node) == 0) { node.QueueFree(); node = null; }
        }
        if (node == null)
        {
            node = new Node3D { Name = "Vehicle" };
            node.AddChild(new MeshInstance3D { Name = "Box", Mesh = new BoxMesh { Size = new Vector3(2, 1.5f, 4) }, Position = new Vector3(0, 0.75f, 0), MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.2f, 0.45f, 1f) } });
        }
        return node;
    }

    bool EntProxyValid(EntProxy p) => p?.Ins?.Node != null && GodotObject.IsInstanceValid(p.Ins.Node) && p.Ins.Node.IsInsideTree();

    void EntDropProxy(EntProxy p)
    {
        EntProxySet.Remove(p.Ins);
        _selection.Remove(p.Ins);
        if (_selected == p.Ins) SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null);
        if (p.Ins.Node != null && GodotObject.IsInstanceValid(p.Ins.Node)) p.Ins.Node.QueueFree();
    }

    void EntClearProxies(List<EntProxy> l) { foreach (var p in l) EntDropProxy(p); l.Clear(); }

    // Make the proxies match the record list (index i ↔ record i). Inst objects are reused so undo steps that hold them stay valid.
    void EntSyncNpc()
    {
        if (world == null) return;
        if (_npcProx.Any(p => !EntProxyValid(p))) EntClearProxies(_npcProx);   // map reload freed the nodes
        EnsureNpcMarkerRoot();
        _entSyncing = true;
        while (_npcProx.Count > _npc.Count) { EntDropProxy(_npcProx[^1]); _npcProx.RemoveAt(_npcProx.Count - 1); }
        for (int i = 0; i < _npc.Count; i++)
        {
            var r = _npc[i];
            if (i >= _npcProx.Count)
            {
                var node = MakeNpcVisual();
                _npcMarkerRoot.AddChild(node);
                var ins = new Inst { Node = node, Id = pool?.TryGetId(NpcSpawnerPath) ?? 2359528520u, MapIndex = -1, IsNew = true, NewPath = NpcSpawnerPath };
                var lbl = new Label3D { Name = "NpcLabel", Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FixedSize = true, PixelSize = 0.0012f, FontSize = 22, OutlineSize = 6, Position = new Vector3(0, 2.1f, 0), Modulate = new Color(1f, 0.75f, 0.7f) };
                node.AddChild(lbl);
                EntProxySet.Add(ins);
                _npcProx.Add(new EntProxy { Ins = ins, Lbl = lbl });
            }
            var p = _npcProx[i];
            var xf = new GTransform(Basis.Identity, new Vector3(r.ux, r.uy, -r.uz));
            if (!p.Ins.Node.GlobalTransform.IsEqualApprox(xf)) p.Ins.Node.GlobalTransform = xf;
            p.Synced = p.Ins.Node.GlobalTransform;
            p.Lbl.Text = "NPC Spawner\n" + NpcTypeNames[Mathf.Clamp(r.npcType, 0, NpcTypeNames.Length - 1)];
            p.Lbl.Visible = _ovNpcLabels;   // TextOverlays.cs
        }
        _entSyncing = false;
        if (_selected != null && EntProxySet.Contains(_selected)) { SetPrimaryBox(_selected); EntRefreshNpcInsp(); }
    }

    void EntSyncVehicles()
    {
        if (world == null) return;
        if (_vehProx.Any(p => !EntProxyValid(p))) EntClearProxies(_vehProx);
        EnsureVehicleMarkerRoot();
        _entSyncing = true;
        while (_vehProx.Count > _vehicle.Count) { EntDropProxy(_vehProx[^1]); _vehProx.RemoveAt(_vehProx.Count - 1); }
        for (int i = 0; i < _vehicle.Count; i++)
        {
            var r = _vehicle[i];
            if (i < _vehProx.Count && _vehProx[i].VehId != r.id)
            {   // different vehicle at this index: swap the model, keep the Inst
                var old = _vehProx[i];
                var nn = MakeVehicleVisual(r.id, out var np);
                var parent = old.Ins.Node.GetParent();
                parent.AddChild(nn); parent.MoveChild(nn, old.Ins.Node.GetIndex());
                old.Ins.Node.QueueFree();
                old.Ins.Node = nn; old.Ins.NewPath = np ?? old.Ins.NewPath; old.Ins.Id = r.id; old.VehId = r.id;
            }
            if (i >= _vehProx.Count)
            {
                var node = MakeVehicleVisual(r.id, out var path);
                _vehicleMarkerRoot.AddChild(node);
                var ins = new Inst { Node = node, Id = r.id, MapIndex = -1, IsNew = true, NewPath = path ?? $"vehicle#{r.id}" };
                EntProxySet.Add(ins);
                _vehProx.Add(new EntProxy { Ins = ins, VehId = r.id });
            }
            var p = _vehProx[i];
            var xf = new GTransform(new Basis(UnityEulerToGodot(r.rotX, r.rotY, r.rotZ)), new Vector3(r.ux, r.uy, -r.uz));
            if (!p.Ins.Node.GlobalTransform.IsEqualApprox(xf)) p.Ins.Node.GlobalTransform = xf;
            p.Synced = p.Ins.Node.GlobalTransform;
        }
        _entSyncing = false;
        if (_selected != null && EntProxySet.Contains(_selected)) SetPrimaryBox(_selected);
    }

    // Per frame: a proxy the user moved (gizmo, drag, inspector, undo of a move) writes its record.
    void EntTick()
    {
        if (_entSyncing || world == null) return;
        bool busy = _gzDrag != GzPart.None || _dragging;
        for (int i = 0; i < _npcProx.Count && i < _npc.Count; i++)
        {
            var p = _npcProx[i]; if (!EntProxyValid(p)) continue;
            var xf = p.Ins.Node.GlobalTransform;
            if (xf.IsEqualApprox(p.Synced)) continue;
            var o = xf.Origin; var r = _npc[i];
            r.ux = o.X; r.uy = o.Y; r.uz = -o.Z; _npcDirty = true;
            if (!busy && !xf.Basis.IsEqualApprox(Basis.Identity)) p.Ins.Node.GlobalTransform = xf = new GTransform(Basis.Identity, o);   // spawners have no rotation / scale
            p.Synced = xf;
        }
        for (int i = 0; i < _vehProx.Count && i < _vehicle.Count; i++)
        {
            var p = _vehProx[i]; if (!EntProxyValid(p)) continue;
            var xf = p.Ins.Node.GlobalTransform;
            if (xf.IsEqualApprox(p.Synced)) continue;
            var r = _vehicle[i]; var o = xf.Origin;
            var q = xf.Basis.Orthonormalized().GetRotationQuaternion();
            var e = GodotQuatToUnityEuler(q);
            r.ux = o.X; r.uy = o.Y; r.uz = -o.Z; r.rotX = e.X; r.rotY = e.Y; r.rotZ = e.Z; _vehicleDirty = true;
            if (!busy && !xf.Basis.Scale.IsEqualApprox(Vector3.One)) p.Ins.Node.GlobalTransform = xf = new GTransform(new Basis(q), o);   // vehicles are always written with scale 1
            p.Synced = xf;
        }
    }

    // Click picking: proxies join the normal pick list (AABB test).
    void EntAddPickHits(Vector3 from, Vector3 dir, List<(Inst ins, float t)> hits)
    {
        foreach (var p in _npcProx.Concat(_vehProx))
        {
            if (!EntProxyValid(p) || _selHidden.Contains(p.Ins)) continue;
            if (!InstanceAabb(p.Ins, out var bb)) continue;
            if (RayAabb(from, dir, bb, out float t)) hits.Add((p.Ins, Mathf.Max(t, 0f)));
        }
    }

    int NpcIndexOf(Inst ins) => _npcProx.FindIndex(p => p.Ins == ins);
    int VehIndexOf(Inst ins) => _vehProx.FindIndex(p => p.Ins == ins);

    List<Inst> EntSelectedProxies()
    {
        var l = _selection.Where(i => i != null && EntProxySet.Contains(i) && !SavProxySet.Contains(i)).ToList();
        if (_selected != null && EntProxySet.Contains(_selected) && !SavProxySet.Contains(_selected) && !l.Contains(_selected)) l.Add(_selected);
        return l;
    }

    IUndoable NpcOp(string label, List<NpcSpawner> before) => new EntityOp<NpcSpawner>(label, _npc, before, _npc.Select(x => x.Clone()).ToList(), () => { _npcDirty = true; RebuildNpcMarkers(); RefreshNpcPanel(); EntRefreshPanel(); });
    IUndoable VehOp(string label, List<VehicleSpawn> before) => new EntityOp<VehicleSpawn>(label, _vehicle, before, _vehicle.Select(x => x.Clone()).ToList(), () => { _vehicleDirty = true; RebuildVehicleMarkers(); RefreshVehiclePanel(); EntRefreshPanel(); });

    // Delete key: proxies are removed from their record lists (one undo step); the rest of the selection goes on as usual.
    void EntDeleteSelected()
    {
        var px = EntSelectedProxies();
        if (px.Count == 0) return;
        var ni = px.Select(NpcIndexOf).Where(i => i >= 0).OrderByDescending(i => i).ToList();
        var vi = px.Select(VehIndexOf).Where(i => i >= 0).OrderByDescending(i => i).ToList();
        var ops = new List<IUndoable>();
        _selection.RemoveAll(EntProxySet.Contains);
        if (_selected != null && EntProxySet.Contains(_selected)) SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null);
        if (ni.Count > 0) { var b = _npc.Select(x => x.Clone()).ToList(); foreach (int i in ni) _npc.RemoveAt(i); _npcDirty = true; ops.Add(NpcOp("delete npc spawner", b)); EntSyncNpc(); RefreshNpcPanel(); }
        if (vi.Count > 0) { var b = _vehicle.Select(x => x.Clone()).ToList(); foreach (int i in vi) _vehicle.RemoveAt(i); _vehicleDirty = true; ops.Add(VehOp("delete vehicle", b)); EntSyncVehicles(); RefreshVehiclePanel(); }
        if (ops.Count > 0) Push(ops.Count == 1 ? ops[0] : new CompositeOp("delete", ops));
        EntRefreshPanel();
        GD.Print($"[ent] deleted {ni.Count} npc spawner(s), {vi.Count} vehicle(s)");
    }

    // Ctrl+D: copies beside the source (+5 m like prefabs), selected afterwards.
    void EntDuplicateSelected()
    {
        var px = EntSelectedProxies();
        if (px.Count == 0) return;
        var ops = new List<IUndoable>(); var made = new List<int>(); var madeV = new List<int>();
        var ni = px.Select(NpcIndexOf).Where(i => i >= 0).ToList();
        var vi = px.Select(VehIndexOf).Where(i => i >= 0).ToList();
        if (ni.Count > 0)
        {
            var b = _npc.Select(x => x.Clone()).ToList();
            foreach (int i in ni) { var c = _npc[i].Clone(); c.ux += 5f; c.uz -= 5f; _npc.Add(c); made.Add(_npc.Count - 1); }
            _npcDirty = true; ops.Add(NpcOp("duplicate npc spawner", b)); EntSyncNpc();
        }
        if (vi.Count > 0)
        {
            var b = _vehicle.Select(x => x.Clone()).ToList();
            foreach (int i in vi) { var c = _vehicle[i].Clone(); c.ux += 5f; c.uz -= 5f; _vehicle.Add(c); madeV.Add(_vehicle.Count - 1); }
            _vehicleDirty = true; ops.Add(VehOp("duplicate vehicle", b)); EntSyncVehicles();
        }
        _selection.RemoveAll(EntProxySet.Contains);
        foreach (int i in made) _selection.Add(_npcProx[i].Ins);
        foreach (int i in madeV) _selection.Add(_vehProx[i].Ins);
        SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null);
        if (ops.Count > 0) Push(ops.Count == 1 ? ops[0] : new CompositeOp("duplicate", ops));
        GD.Print($"[ent] duplicated {made.Count} npc spawner(s), {madeV.Count} vehicle(s)");
    }

    // PlaceAt hook: the armed prefab is the NPC spawner or a vehicle → a record + proxy instead of a world prefab.
    bool EntPlaceAt(GTransform xf)
    {
        if (_placePath == NpcSpawnerPath) { EntAddNpc(xf.Origin); return true; }
        if (AniPlaceAt(xf)) return true;   // Animals.cs: Count > 1 scatters animals
        if (IsVehiclePath(_placePath)) { EntAddVehicle(_placePath, xf); return true; }
        return false;
    }

    public int EntAddNpc(Vector3 g)
    {
        var b = _npc.Select(x => x.Clone()).ToList();
        _npc.Add(new NpcSpawner { npcType = _npcType, respawnMin = _npcRespawnMin, respawnMax = _npcRespawnMax, ux = g.X, uy = g.Y, uz = -g.Z, category = "Decor" });
        _npcDirty = true;
        EntSyncNpc();
        Push(NpcOp("place npc spawner", b));
        RefreshNpcPanel(); EntRefreshPanel();
        DeselectPath(); Select(_npcProx[^1].Ins);
        if (_status != null) _status.Text = $"placed NPC Spawner ({NpcTypeNames[_npcType]}) — total {_npc.Count}";
        GD.Print($"[npc] placed {NpcTypeNames[_npcType]} at Unity ({g.X:F1},{g.Y:F1},{-g.Z:F1}) total={_npc.Count}");
        return _npc.Count - 1;
    }

    public int EntAddVehicle(string path, GTransform xf)
    {
        uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool?.TryGetId(path) ?? 0u);
        if (id == 0) { GD.Print($"[vehicle] no prefab id for {path}"); return -1; }
        var e = GodotQuatToUnityEuler(xf.Basis.Orthonormalized().GetRotationQuaternion());
        var b = _vehicle.Select(x => x.Clone()).ToList();
        _vehicle.Add(new VehicleSpawn { id = id, category = "Decor", ux = xf.Origin.X, uy = xf.Origin.Y, uz = -xf.Origin.Z, rotX = e.X, rotY = e.Y, rotZ = e.Z });
        _vehicleDirty = true;
        EntSyncVehicles();
        Push(VehOp("place vehicle", b));
        RefreshVehiclePanel(); EntRefreshPanel();
        DeselectPath(); Select(_vehProx[^1].Ins);
        if (_status != null) _status.Text = $"placed {VehicleDisplayName(path)} — {_vehicle.Count} vehicle(s)";
        GD.Print($"[vehicle] placed {path} id={id} at Unity ({xf.Origin.X:F1},{xf.Origin.Y:F1},{-xf.Origin.Z:F1}) rot=({e.X:F0},{e.Y:F0},{e.Z:F0}) total={_vehicle.Count}");
        return _vehicle.Count - 1;
    }

    // ---------------------------------------------------------------- NPC panel (shown while a spawner is selected)
    PanelContainer _npcInsp; OptionButton _npcInspType; LineEdit _npcInspMin, _npcInspMax; Label _npcInspTitle;
    LineEdit _npcInspHealth, _npcInspDamage, _npcInspAim; OptionButton _npcInspCorpse; List<string> _npcCorpseNames = new(); bool _npcInspFilling;

    void EntOnPrimarySelect(Inst ins)
    {
        bool npc = ins != null && NpcIndexOf(ins) >= 0;
        if (npc) { if (_npcInsp == null) BuildNpcInsp(); _npcInsp.Visible = true; EntRefreshNpcInsp(); }
        else if (_npcInsp != null) _npcInsp.Visible = false;
        LvOnSelect(ins);   // loot container / vending machine profile (LootVending.cs)
        SavOnPrimarySelect(ins);   // server save entity inspector (SaveEditUi.cs)
    }

    void BuildNpcInsp()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _npcInsp = new PanelContainer { Name = "NpcSpawnerPanel", Position = new Vector2(vs.X - 330, 420), CustomMinimumSize = new Vector2(300, 0), Visible = false };
        var g = new GridContainer { Columns = 2 };
        g.AddThemeConstantOverride("h_separation", 10);
        _npcInspTitle = new Label { Text = "" };
        var v = new VBoxContainer(); v.AddChild(_npcInspTitle); v.AddChild(g);
        g.AddChild(new Label { Text = "NPC Type" });
        _npcInspType = new OptionButton { CustomMinimumSize = new Vector2(170, 0) };
        foreach (var n in NpcTypeNames) _npcInspType.AddItem(n);
        _npcInspType.ItemSelected += ix => EntEditNpcs(s => s.npcType = (int)ix, "npc type");
        g.AddChild(_npcInspType);
        LineEdit Num(string label, string tip, System.Action<NpcSpawner, int> set)
        {
            g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            var le = new LineEdit { CustomMinimumSize = new Vector2(170, 0), TooltipText = tip };
            void Commit() { if (int.TryParse(le.Text, out var v2) && v2 >= 0) EntEditNpcs(s => set(s, v2), "npc respawn"); else EntRefreshNpcInsp(); }
            le.TextSubmitted += _ => Commit(); le.FocusExited += Commit;
            g.AddChild(le); return le;
        }
        _npcInspMin = Num("Respawn Min", "The minimum amount of time in seconds from when the NPC is killed until it respawns", (s, x) => s.respawnMin = x);
        _npcInspMax = Num("Respawn Max", "The maximum amount of time in seconds from when the NPC is killed until it respawns", (s, x) => s.respawnMax = x);
        // NPC settings: blank (or 0) = the game's own value
        LineEdit Flt(string label, string tip, string hint, System.Action<NpcSpawner, float> set)
        {
            g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            var le = new LineEdit { CustomMinimumSize = new Vector2(170, 0), TooltipText = tip, PlaceholderText = hint };
            void Commit()
            {
                string t = le.Text.Trim();
                if (t.Length == 0) { EntEditNpcs(s => set(s, 0f), "npc settings"); return; }
                if (float.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) && f >= 0f && f < 100000f) EntEditNpcs(s => set(s, f), "npc settings");
                else EntRefreshNpcInsp();
            }
            le.TextSubmitted += _ => Commit(); le.FocusExited += Commit;
            g.AddChild(le); return le;
        }
        _npcInspHealth = Flt("Health", "The health the NPC spawns with (a scientist has 150). Blank = the game's own health.", "game default", (s, x) => s.health = x);
        _npcInspDamage = Flt("Damage ×", "Multiplies all damage the NPC deals: 2 = twice as hard, 0.5 = half. Blank or 1 = the game's own damage.", "1", (s, x) => s.damageScale = x == 1f ? 0f : x);
        _npcInspAim = Flt("Aim cone ×", "Scales how wide the NPC's shots spread: below 1 aims better, above 1 worse. Blank = the game's own aim.", "game default", (s, x) => s.aimCone = x);
        g.AddChild(new Label { Text = "Corpse loot", TooltipText = "A loot profile of the map the NPC's corpse is filled with instead of the game's own loot.", MouseFilter = Control.MouseFilterEnum.Pass });
        _npcInspCorpse = new OptionButton { CustomMinimumSize = new Vector2(170, 0), TooltipText = "A loot profile of the map the NPC's corpse is filled with instead of the game's own loot. Profiles are made in the Loot Profile Manager." };
        _npcInspCorpse.ItemSelected += ix =>
        {
            if (_npcInspFilling) return;
            string prof = ix > 0 && ix - 1 < _npcCorpseNames.Count ? _npcCorpseNames[(int)ix - 1] : "";
            // the map must carry the profile a corpse names: a preset file is copied in
            if (prof.Length > 0 && (_loot == null || !_loot.Any(x => x.filename == prof))) { var c = LootFolderPresets().FirstOrDefault(x => x.filename == prof); if (c != null) LootPutInMap(c, "add loot profile"); }
            EntEditNpcs(s => s.corpseLoot = prof, "npc corpse loot");
        };
        g.AddChild(_npcInspCorpse);
        _npcInsp.AddChild(v);
        MakeFloating(_npcInsp, "NPC Spawner", 300, 0);
    }

    void EntRefreshNpcInsp()
    {
        if (_npcInsp == null || !_npcInsp.Visible || _selected == null) return;
        int i = NpcIndexOf(_selected); if (i < 0 || i >= _npc.Count) return;
        var s = _npc[i];
        int n = EntSelectedProxies().Count(p => NpcIndexOf(p) >= 0);
        _npcInspTitle.Text = n > 1 ? $"{n} NPC spawners selected" : $"NPC spawner #{i + 1} of {_npc.Count}";
        _npcInspType.Selected = Mathf.Clamp(s.npcType, 0, NpcTypeNames.Length - 1);
        if (!_npcInspMin.HasFocus()) _npcInspMin.Text = s.respawnMin.ToString();
        if (!_npcInspMax.HasFocus()) _npcInspMax.Text = s.respawnMax.ToString();
        string F(float x) => x > 0f ? x.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        if (!_npcInspHealth.HasFocus()) _npcInspHealth.Text = F(s.health);
        if (!_npcInspDamage.HasFocus()) _npcInspDamage.Text = F(s.damageScale);
        if (!_npcInspAim.HasFocus()) _npcInspAim.Text = F(s.aimCone);
        _npcInspFilling = true;
        _npcCorpseNames = LootLibrary().Select(x => x.filename).Where(f2 => !string.IsNullOrEmpty(f2)).ToList();
        string cur = s.corpseLoot ?? "";
        if (cur.Length > 0 && !_npcCorpseNames.Contains(cur)) _npcCorpseNames.Add(cur);
        var inMap = new HashSet<string>((_loot ?? new()).Select(x => x.filename));
        _npcInspCorpse.Clear();
        _npcInspCorpse.AddItem("Game's own loot");
        foreach (var nm in _npcCorpseNames) _npcInspCorpse.AddItem(inMap.Contains(nm) ? nm : (nm == cur ? nm + "  (missing!)" : nm + "  (preset file)"));
        _npcInspCorpse.Selected = cur.Length > 0 ? _npcCorpseNames.IndexOf(cur) + 1 : 0;
        _npcInspFilling = false;
    }

    // Applies to every selected spawner (map editors edit the selected one; a multi-selection gets the same value).
    void EntEditNpcs(System.Action<NpcSpawner> set, string label)
    {
        var idx = EntSelectedProxies().Select(NpcIndexOf).Where(i => i >= 0 && i < _npc.Count).ToList();
        if (idx.Count == 0) return;
        var b = _npc.Select(x => x.Clone()).ToList();
        foreach (int i in idx) set(_npc[i]);
        if (Enumerable.Range(0, _npc.Count).All(i => _npc[i].Same(b[i]))) { EntRefreshNpcInsp(); return; }
        _npcDirty = true;
        Push(NpcOp(label, b));
        EntSyncNpc(); RefreshNpcPanel();
        var f = _npc[idx[0]];
        GD.Print($"[npc] edited {idx.Count} spawner(s): type={NpcTypeNames[f.npcType]} respawn={f.respawnMin}-{f.respawnMax} health={f.health} damage={f.damageScale} aim={f.aimCone} corpse='{f.corpseLoot}'");
        EntRefreshNpcInsp();
    }
}
