using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Tools ▸ Entities ▸ Animals (third tab of the NPC Spawners & Vehicles window).
// Map data, the same as the server extensions read it: a respawning animal is the game's animal prefab placed as an ordinary
// world prefab (category "Decor"). A server with a compatible extension or the Rust Build server plugin spawns it at server
// start and spawns it again AniRespawnMin after it died, once no player is within AniBlockRange (the plugin's config can
// change both). The horse is a vehicle (ridablehorse) and goes into the vehicle spawns. The game's own modding animal
// spawners (ai_spawner_*) work on every server without a plugin. Count / Radius scatter several animals around the click
// as one undo step; co-op and save are the normal prefab path. Labels over placed animals follow View ▸ NPC labels.
public partial class Main
{
    public const int AniRespawnMin = 5, AniBlockRange = 100;
    // (name, prefab, any server extension respawns it) — the five ids the other extension knows; the rest only the Rust Build plugin
    static readonly (string Name, string Path, bool AnyExt)[] AniList =
    {
        ("Bear", "assets/rust.ai/agents/bear/bear.prefab", true),
        ("Polar bear", "assets/rust.ai/agents/bear/polarbear.prefab", true),
        ("Wolf", "assets/rust.ai/agents/wolf/wolf2.prefab", false),
        ("Boar", "assets/rust.ai/agents/boar/boar.prefab", true),
        ("Stag (deer)", "assets/rust.ai/agents/stag/stag.prefab", true),
        ("Chicken", "assets/rust.ai/agents/chicken/chicken.prefab", true),
        ("Panther", "assets/rust.ai/agents/panther/panther.prefab", false),
        ("Tiger", "assets/rust.ai/agents/tiger/tiger.prefab", false),
        ("Crocodile", "assets/rust.ai/agents/crocodile/crocodile.prefab", false),
        ("Snake", "assets/rust.ai/agents/snake/snake.entity.prefab", false),
        ("Horse (vehicle spawn)", "assets/content/vehicles/horse/ridablehorse.prefab", true),
    };
    static readonly (string Name, string Path)[] AniGameSpawners =
    {
        ("Bears", "assets/bundled/prefabs/modding/ai/ai_spawner_bear.prefab"),
        ("Polar bears", "assets/bundled/prefabs/modding/ai/ai_spawner_polarbear.prefab"),
        ("Wolves", "assets/bundled/prefabs/modding/ai/ai_spawner_wolf.prefab"),
        ("Boars", "assets/bundled/prefabs/modding/ai/ai_spawner_boar.prefab"),
        ("Deer", "assets/bundled/prefabs/modding/ai/ai_spawner_deer.prefab"),
        ("Chickens", "assets/bundled/prefabs/modding/ai/ai_spawner_chicken.prefab"),
        ("Tigers", "assets/bundled/prefabs/modding/ai/ai_spawner_tiger.prefab"),
        ("Crocodiles", "assets/bundled/prefabs/modding/ai/ai_spawner_crocodile.prefab"),
        ("Horses", "assets/bundled/prefabs/modding/ai/ai_spawner_horse.prefab"),
    };
    static readonly HashSet<string> AniPathSet = new(AniList.Where(a => !a.Path.Contains("/vehicles/")).Select(a => a.Path));

    ItemList _aniList, _aniGameList; SpinBox _aniCount, _aniRadius; Label _aniInfo;
    readonly List<string> _aniShown = new(), _aniGameShown = new();
    int _aniCountV = 1; float _aniRadiusV = 10f;

    static string AniName(string path)
    {
        foreach (var a in AniList) if (a.Path == path) return a.Name;
        foreach (var a in AniGameSpawners) if (a.Path == path) return a.Name + " (game spawner)";
        return System.IO.Path.GetFileNameWithoutExtension(path ?? "?");
    }
    bool IsAniPath(string p) => p != null && AniPathSet.Contains(p);

    // EntityPanel.cs BuildEntPanel hook: the Animals tab
    void AniBuildTab(TabContainer tabs)
    {
        var v = new VBoxContainer { Name = "Animals" };
        v.AddThemeConstantOverride("separation", 5);
        v.AddChild(new Label
        {
            Text = $"Pick an animal, then click the terrain. On the server it spawns at start and respawns {AniRespawnMin} min after it dies, once no player is within {AniBlockRange} m (needs the Rust Build server plugin).",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0)
        });
        var g = new GridContainer { Columns = 4 }; g.AddThemeConstantOverride("h_separation", 6);
        g.AddChild(new Label { Text = "Count", TooltipText = "How many animals one click places" });
        _aniCount = new SpinBox { MinValue = 1, MaxValue = 50, Step = 1, Value = _aniCountV, CustomMinimumSize = new Vector2(80, 0), TooltipText = "How many animals one click places (the horse is always one)" };
        _aniCount.ValueChanged += x => _aniCountV = (int)x;
        g.AddChild(_aniCount);
        g.AddChild(new Label { Text = "Radius (m)", TooltipText = "Animals are scattered within this distance of the click" });
        _aniRadius = new SpinBox { MinValue = 0, MaxValue = 200, Step = 1, Value = _aniRadiusV, CustomMinimumSize = new Vector2(80, 0), TooltipText = "Animals are scattered within this distance of the click" };
        _aniRadius.ValueChanged += x => _aniRadiusV = (float)x;
        g.AddChild(_aniRadius);
        v.AddChild(g);
        _aniList = new ItemList { CustomMinimumSize = new Vector2(320, 150), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _aniList.ItemSelected += ix => { if (ix >= 0 && ix < _aniShown.Count) AniArm(_aniShown[(int)ix]); };
        v.AddChild(_aniList);
        v.AddChild(new Label { Text = "Game animal spawners (work on every server, settings fixed by the game):", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) });
        _aniGameList = new ItemList { CustomMinimumSize = new Vector2(320, 90) };
        _aniGameList.ItemSelected += ix => { if (ix >= 0 && ix < _aniGameShown.Count) AniArm(_aniGameShown[(int)ix]); };
        v.AddChild(_aniGameList);
        _aniInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        v.AddChild(_aniInfo);
        tabs.AddChild(v);
        AniFillLists();
    }

    void AniFillLists()
    {
        if (_aniList == null) return;
        _aniList.Clear(); _aniShown.Clear(); _aniGameList.Clear(); _aniGameShown.Clear();
        foreach (var a in AniList)
        {
            if (pool != null && pool.TryGetId(a.Path) == null) continue;   // not in this client build
            _aniShown.Add(a.Path);
            int ix = _aniList.AddItem(a.Name);
            _aniList.SetItemTooltip(ix, a.Path + (a.AnyExt ? "" : "\nRespawns with the Rust Build server plugin only"));
        }
        foreach (var a in AniGameSpawners)
        {
            if (pool != null && pool.TryGetId(a.Path) == null) continue;
            _aniGameShown.Add(a.Path);
            int ix = _aniGameList.AddItem(a.Name);
            _aniGameList.SetItemTooltip(ix, a.Path);
        }
    }

    void AniArm(string path)
    {
        BeginPlace(path);
        if (_placePath == path && _status != null)
            _status.Text = IsAniPath(path) && _aniCountV > 1 ? $"Placing {_aniCountV} × {AniName(path)} within {_aniRadiusV:0} m — click terrain (Esc cancel)" : $"Placing {AniName(path)} — click terrain (Esc cancel)";
    }

    int AniOnMap() { int n = 0; foreach (var i in instances) if (!i.Deleted && i.Node != null && IsAniPath(AniInstPath(i))) n++; return n; }
    string AniInstPath(Inst i) => i.IsNew ? i.NewPath : pool?.TryGet(i.Id);

    void AniRefreshTab()
    {
        if (_aniInfo == null) return;
        var all = instances.Where(i => !i.Deleted && i.Node != null && IsAniPath(AniInstPath(i))).ToList();
        var by = all.GroupBy(i => AniName(AniInstPath(i))).Select(gr => $"{gr.Key} ×{gr.Count()}");
        _aniInfo.Text = all.Count == 0 ? "No respawning animals on this map." : $"{all.Count} respawning animal(s): " + string.Join(", ", by);
    }

    // EntityProxies.cs EntPlaceAt hook: Count > 1 scatters the armed animal around the click (one undo step)
    bool AniPlaceAt(GTransform xf)
    {
        if (!IsAniPath(_placePath) || _aniCountV <= 1) return false;
        return AniScatter(_placePath, xf.Origin, _aniCountV, _aniRadiusV, _rng) > 0;
    }

    public int AniScatter(string path, Vector3 centre, int count, float radius, System.Random rnd)
    {
        var go = ResolveDataGo(path);
        if (go == null || world == null) return 0;
        var placed = new List<Inst>();
        for (int k = 0; k < count; k++)
        {
            Vector3 p = centre;
            if (k > 0 && radius > 0f)   // the first one where the user clicked
            {
                double a = rnd.NextDouble() * Mathf.Tau, r = radius * System.Math.Sqrt(rnd.NextDouble());
                p = new Vector3(centre.X + (float)(System.Math.Cos(a) * r), 0f, centre.Z + (float)(System.Math.Sin(a) * r));
                p.Y = SampleTerrain(p.X, p.Z);
            }
            var node = PlacePrefab(go, path, p, (float)(rnd.NextDouble() * 360.0));
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
            instances.Add(ins); _newPlacements.Add(path);
            placed.Add(ins);
        }
        if (placed.Count > 0) Push(new ScatterOp(this, placed, world));
        if (_status != null) _status.Text = $"placed {placed.Count} × {AniName(path)} within {radius:0} m";
        GD.Print($"[animals] placed {placed.Count}x {path} around ({centre.X:F0},{centre.Z:F0}) r={radius}");
        AniRefreshTab();
        return placed.Count;
    }

    // ---------------------------------------------------------------- labels over placed animals
    Node3D _aniLblRoot; readonly Dictionary<Inst, Label3D> _aniLbls = new(); double _aniNextScan; int _aniSeenCount = -1;

    void AniTick()
    {
        if (world == null) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _aniNextScan && instances.Count == _aniSeenCount) { AniMoveLabels(); return; }
        _aniNextScan = now + 1.0; _aniSeenCount = instances.Count;
        if (_aniLblRoot == null || !GodotObject.IsInstanceValid(_aniLblRoot) || !_aniLblRoot.IsInsideTree())
        {
            _aniLbls.Clear();
            _aniLblRoot = new Node3D { Name = "AnimalLabels" };
            world.AddChild(_aniLblRoot);
        }
        var keep = new HashSet<Inst>();
        foreach (var i in instances)
        {
            if (i.Deleted || i.Node == null) continue;
            string p = AniInstPath(i);
            if (!IkIsAni(p)) continue;   // InstKinds.cs: IsAniPath kept per path; the node is asked only for animals
            if (!GodotObject.IsInstanceValid(i.Node) || !i.Node.IsInsideTree()) continue;
            keep.Add(i);
            if (!_aniLbls.TryGetValue(i, out var l) || !GodotObject.IsInstanceValid(l))
            {
                l = new Label3D { Name = "AnimalLabel", Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FixedSize = true, PixelSize = 0.0012f, FontSize = 22, OutlineSize = 6, Modulate = new Color(0.8f, 1f, 0.7f) };
                l.Text = AniName(p) + $"\nrespawns {AniRespawnMin} min";
                _aniLblRoot.AddChild(l);
                _aniLbls[i] = l;
            }
        }
        List<Inst> drop = null;
        foreach (var k in _aniLbls.Keys) if (!keep.Contains(k)) (drop ??= new List<Inst>()).Add(k);
        if (drop != null) foreach (var k in drop) { if (GodotObject.IsInstanceValid(_aniLbls[k])) _aniLbls[k].QueueFree(); _aniLbls.Remove(k); }
        AniMoveLabels();
        if (_entPanel != null && _entPanel.Visible && _entTabs.CurrentTab == 2) AniRefreshTab();
    }

    void AniMoveLabels()
    {
        foreach (var kv in _aniLbls)
        {
            var l = kv.Value; if (!GodotObject.IsInstanceValid(l)) continue;
            var n = kv.Key.Node;
            bool ok = n != null && GodotObject.IsInstanceValid(n) && n.IsInsideTree() && n.Visible;
            l.Visible = ok && _ovNpcLabels;
            if (ok) l.GlobalPosition = n.GlobalPosition + new Vector3(0, 2.4f, 0);
        }
    }

    public int AniLabelCount() => _aniLbls.Count(kv => GodotObject.IsInstanceValid(kv.Value));
}
