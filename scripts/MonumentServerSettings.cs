using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// Server-side monument settings (plugin26), applied on the server by RustBuildHelper (features safezone / quarry / puzzle):
//  - "Remove safe zone" on monuments with a TriggerSafeZone (outpost, bandit camp, fishing villages, stables, apartments …):
//    <safezone id index x y z prefab><zone x y z r/>…</safezone>; with View ▸ Safe Zones on, the zone is drawn greyed and
//    crossed out in the editor (and the selected monument's zone green).
//  - static quarries / pump jacks (MiningQuarry in the prefab): fuel item, work per fuel, work per tick, output per fuel:
//    one <quarry x y z prefab fuel wpf work><out item amount/>…</quarry> per MiningQuarry (x y z = that entity).
//  - monuments with PuzzleReset components: reset time, player detection radius, population scaling: <puzzle x y z prefab
//    reset radius scale/>. -1 = the game's value everywhere.
// What a prefab has comes from its bundle (TriggerSafeZone colliders, MiningQuarry / PuzzleReset fields). One setting per
// placed monument, Inspector section "Server settings", undo; saved in the RustBuild data blob.
public partial class Main
{
    sealed class MonumentZone { public Godot.Mesh Mesh; public Transform3D Xf; public Vector3 Center; public float Reach; public bool Sphere; }
    sealed class MonumentQuarry { public Vector3 Local; public int Type; public bool Solid = true, Liquid; public float Wpf = 1000f, Work = 15f, Rate = 5f; }
    sealed class MonumentPuzzle { public float Reset = 30f, Radius; public bool Scale, Blocks, Aiz; }
    sealed class MonumentSettingsInfo
    {
        public readonly List<MonumentZone> Zones = new(); public readonly List<MonumentQuarry> Quarries = new(); public readonly List<MonumentPuzzle> Puzzles = new();
        public bool Any => Zones.Count > 0 || Quarries.Count > 0 || Puzzles.Count > 0;
    }
    sealed class MonumentSettings
    {
        public Inst I;
        public bool NoSafe;
        public bool Q; public string Fuel = "diesel_barrel"; public float Wpf = -1f, Work = -1f; public Dictionary<string, float> Out = new();
        public bool Pz; public float Reset = -1f, Radius = -1f; public int Scale = -1;
        public MonumentSettings Clone() { var c = (MonumentSettings)MemberwiseClone(); c.Out = new Dictionary<string, float>(Out); return c; }
        public bool Same(MonumentSettings o) => o != null && I == o.I && NoSafe == o.NoSafe && Q == o.Q && Fuel == o.Fuel && Wpf == o.Wpf && Work == o.Work
            && Out.Count == o.Out.Count && Out.All(kv => o.Out.TryGetValue(kv.Key, out var v) && v == kv.Value) && Pz == o.Pz && Reset == o.Reset && Radius == o.Radius && Scale == o.Scale;
        public bool Empty => !NoSafe && !Q && !Pz;
    }
    readonly List<MonumentSettings> _ssSets = new();
    readonly Dictionary<string, MonumentSettingsInfo> _ssInfo = new(StringComparer.OrdinalIgnoreCase);

    static readonly (string Id, string Name)[] MonumentServerSettingsFuels = { ("diesel_barrel", "Diesel fuel (game default)"), ("lowgradefuel", "Low grade fuel"), ("crude.oil", "Crude oil"), ("", "No fuel (runs free)") };
    static readonly Dictionary<string, string> MonumentServerSettingsItemNames = new() { ["stones"] = "Stones", ["metal.ore"] = "Metal ore", ["sulfur.ore"] = "Sulfur ore", ["hq.metal.ore"] = "High quality metal ore", ["crude.oil"] = "Crude oil", ["lowgradefuel"] = "Low grade fuel" };

    void MonumentServerSettingsMapReset() { _ssSets.Clear(); MonumentServerSettingsViewClear(); SpawnMonumentsMonReset(); }   // SpawnMonuments.cs

    // the game's resources of a static quarry (MiningQuarry.UpdateStaticDeposit): item, workNeeded, liquid
    static List<(string item, float work, bool liquid)> MonumentServerSettingsDeposit(int type)
    {
        var l = type switch
        {
            1 => new List<(string, float, bool)> { ("metal.ore", 1f, false), ("stones", 0.2f, false) },
            2 => new List<(string, float, bool)> { ("sulfur.ore", 1f, false) },
            3 => new List<(string, float, bool)> { ("hq.metal.ore", 20f, false) },
            _ => new List<(string, float, bool)> { ("stones", 0.3f, false), ("metal.ore", 5f, false), ("sulfur.ore", 7.5f, false), ("hq.metal.ore", 75f, false) },
        };
        l.Add(("crude.oil", 16.666666f, true)); l.Add(("lowgradefuel", 5.882353f, true));
        return l;
    }
    // what one fuel makes with the game's settings (per resource the quarry really extracts)
    static List<(string item, float amount)> MonumentServerSettingsDefaultOut(MonumentQuarry q) =>
        MonumentServerSettingsDeposit(q.Type).Where(d => d.liquid ? q.Liquid : q.Solid).Select(d => (d.item, Mathf.Round(q.Wpf / d.work))).ToList();

    // ---------------------------------------------------------------- what a prefab has (bundle scan, cached per path)
    MonumentSettingsInfo MonumentServerSettingsInfoOf(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return null;
        if (_ssInfo.TryGetValue(path, out var info)) return info;
        info = new MonumentSettingsInfo();
        try
        {
            var root = ResolveDataGo(path);
            var seen = new HashSet<long>();
            void Walk(GameObject g, Transform3D acc, int depth)
            {
                if (g == null || depth > 40) return;
                g.EnsureLinks();
                if (g.m_Transform == null || !seen.Add(g.m_Transform.m_PathID) || (depth > 0 && !g.m_IsActive)) return;
                foreach (var cp in g.m_Components)
                {
                    if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                    System.Collections.IDictionary t = null;
                    if (ms.m_ClassName is "MiningQuarry" or "PuzzleReset") { try { t = mb.ToType() as System.Collections.IDictionary; } catch { } }
                    if (ms.m_ClassName == "TriggerSafeZone")
                    {
                        foreach (var s in ReadColliderTemplates(g))
                        {
                            if (s.Kind != 0 && s.Kind != 1) continue;
                            var (mesh, xf) = SpecShape(s, acc);
                            float sc = Mathf.Max(acc.Basis.X.Length(), Mathf.Max(acc.Basis.Y.Length(), acc.Basis.Z.Length()));
                            float reach = s.Kind == 1 ? s.Radius * sc : (s.Size * sc).Length() * 0.5f;
                            info.Zones.Add(new MonumentZone { Mesh = mesh, Xf = xf, Center = acc * s.Center, Reach = Mathf.Max(5f, reach), Sphere = s.Kind == 1 });
                        }
                    }
                    else if (ms.m_ClassName == "MiningQuarry")
                    {
                        var q = new MonumentQuarry { Local = acc.Origin };
                        if (t != null)
                        {
                            if (!IOB(t, "isStatic")) continue;   // a player quarry deployable
                            q.Type = (int)IOF(t, "staticType", 0); q.Wpf = IOF(t, "workPerFuel", 1000f); q.Work = IOF(t, "workToAdd", 15f); q.Rate = IOF(t, "processRate", 5f);
                            q.Liquid = IOB(t, "canExtractLiquid"); q.Solid = !t.Contains("canExtractSolid") || IOB(t, "canExtractSolid");
                        }
                        else MonumentServerSettingsGuessQuarry(path, q);
                        info.Quarries.Add(q);
                    }
                    else if (ms.m_ClassName == "PuzzleReset")
                    {
                        var p = new MonumentPuzzle();
                        if (t != null) { p.Reset = IOF(t, "timeBetweenResets", 30f); p.Radius = IOF(t, "playerDetectionRadius", 0f); p.Scale = IOB(t, "scaleWithServerPopulation"); p.Blocks = IOB(t, "playersBlockReset"); p.Aiz = IOB(t, "CheckSleepingAIZForPlayers"); }
                        info.Puzzles.Add(p);
                    }
                }
                foreach (var cr in g.m_Transform.m_Children)
                    if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, acc * LocalTransform(ct), depth + 1);
            }
            if (root != null) Walk(root, Transform3D.Identity, 0);
        }
        catch (Exception ex) { GD.PrintErr($"[serverset] {path}: {ex.Message}"); }
        // the static quarry prefabs themselves when the bundle gave nothing readable
        if (info.Quarries.Count == 0 && (path.Contains("/static/miningquarry_static") || path.Contains("/static/pumpjack-static") || path.Contains("/monument/small/mining_quarry_")))
        { var q = new MonumentQuarry(); MonumentServerSettingsGuessQuarry(path, q); info.Quarries.Add(q); }   // at the prefab origin: the server takes the nearest static quarry
        MonumentServerSettingsKnownPuzzles(path, info);
        return _ssInfo[path] = info;
    }

    // The puzzle resets of the game's monuments as the server has them (the client's bundles leave most of them out):
    // count x reset seconds / player radius, b = players nearby hold it back, a = waits until its area is empty.
    static readonly Dictionary<string, string> MonumentServerPuzzles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["arctic_bases/arctic_research_base_a"] = "1x1800/0ba",
        ["fishing_village/fishing_village_a"] = "1x1800/5",
        ["fishing_village/fishing_village_b"] = "1x1800/5",
        ["fishing_village/fishing_village_c"] = "1x1800/5",
        ["harbor/ferry_terminal_1"] = "3x1800/5 1x1800/5b",
        ["harbor/harbor_1"] = "4x1800/5 1x1800/30 1x1800/7b",
        ["harbor/harbor_2"] = "5x1800/5 1x1800/7b",
        ["large/airfield_1"] = "1x1800/30b 1x1800/27.6b 2x1800/5",
        ["large/excavator_1"] = "1x1800/150b 1x1800/5",
        ["large/military_tunnel_1"] = "1x1800/150b 2x1800/5",
        ["large/powerplant_1"] = "1x1800/40b 3x1800/5 2x1800/30b",
        ["large/trainyard_1"] = "2x1800/20b 3x1800/5 1x1800/30 1x1800/130b",
        ["large/water_treatment_plant_1"] = "1x1800/15b 1x1800/12b 2x1800/5",
        ["lighthouse/lighthouse"] = "1x1800/30b",
        ["medium/apartments_complex_1"] = "2x1800/5",
        ["medium/bandit_town"] = "1x1800/5",
        ["medium/junkyard_1"] = "1x1800/30b 2x1800/5",
        ["medium/nuclear_missile_silo"] = "1x30/5b 1x1800/80b 2x1800/5",
        ["medium/radtown_small_3"] = "1x1800/60b 3x1800/5",
        ["offshore/oilrig_1"] = "1x3900/200b",
        ["offshore/oilrig_2"] = "1x3900/150b",
        ["roadside/gas_station_1"] = "1x1800/30b",
        ["roadside/radtown_1"] = "3x1800/5 1x1800/20b",
        ["roadside/supermarket_1"] = "1x1800/30b 1x1800/5",
        ["roadside/warehouse"] = "1x1800/30",
        ["small/satellite_dish"] = "1x1800/5b",
        ["small/sphere_tank"] = "1x1800/6b",
        ["small/stables_a"] = "1x1800/5",
        ["small/stables_b"] = "1x1800/5",
        ["swamp/swamp_c"] = "1x1800/20b",
        ["underwater_lab/underwater_lab_a"] = "1x1800/73.1ba",
        ["underwater_lab/underwater_lab_b"] = "1x1800/73.1ba",
        ["underwater_lab/underwater_lab_c"] = "1x1800/73.1ba",
        ["underwater_lab/underwater_lab_d"] = "1x1800/73.1ba",
        ["xlarge/launch_site_1"] = "3x1800/20b 2x1800/10b 1x1800/70b 1x1800/30 4x1800/5",
    };
    static void MonumentServerSettingsKnownPuzzles(string path, MonumentSettingsInfo info)
    {
        int at = path.IndexOf("/autospawn/monument/", StringComparison.OrdinalIgnoreCase);
        if (at < 0 || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || !MonumentServerPuzzles.TryGetValue(path[(at + 20)..^7], out var known)) return;
        var all = new List<MonumentPuzzle>();
        foreach (var part in known.Split(' '))
        {
            int x = part.IndexOf('x'), s = part.IndexOf('/');
            for (int i = int.Parse(part[..x], InvCulture); i > 0; i--)
                all.Add(new MonumentPuzzle { Reset = float.Parse(part[(x + 1)..s], InvCulture), Radius = float.Parse(part[(s + 1)..].TrimEnd('a', 'b'), InvCulture), Blocks = part.Contains('b'), Aiz = part.Contains('a') });
        }
        if (all.Count <= info.Puzzles.Count) return;   // the bundle has them
        info.Puzzles.Clear(); info.Puzzles.AddRange(all);
    }

    static void MonumentServerSettingsGuessQuarry(string path, MonumentQuarry q)
    {
        q.Type = path.Contains("mining_quarry_a") ? 1 : path.Contains("mining_quarry_b") ? 2 : path.Contains("mining_quarry_c") ? 3 : 0;
        if (path.Contains("pumpjack")) { q.Liquid = true; q.Solid = false; }
    }

    MonumentSettingsInfo MonumentServerSettingsOf(Inst ins) => InstAlive(ins) ? MonumentServerSettingsInfoOf(InstPath(ins)) : null;
    MonumentSettings MonumentServerSettingsSetOf(Inst ins) => _ssSets.FirstOrDefault(s => s.I == ins);

    // ---------------------------------------------------------------- editing (undoable)
    sealed class MonumentSettingsOp : IUndoable
    {
        readonly Main m; readonly List<MonumentSettings> before, after; readonly string label;
        public string Label => label;
        public MonumentSettingsOp(Main m, List<MonumentSettings> b, List<MonumentSettings> a, string label) { this.m = m; before = b; after = a; this.label = label; }
        public void DoUndo() => m.MonumentServerSettingsSetAll(before);
        public void DoRedo() => m.MonumentServerSettingsSetAll(after);
    }
    void MonumentServerSettingsSetAll(List<MonumentSettings> l) { _ssSets.Clear(); _ssSets.AddRange(l.Select(x => x.Clone())); if (_ssUi != null) _ssUi.Sig = null; _ssViewSig = null; }

    // changes one monument's settings (created when missing, removed when back to the game's)
    string MonumentServerSettingsChange(Inst ins, string label, Action<MonumentSettings> change)
    {
        var info = MonumentServerSettingsOf(ins);
        if (info == null || !info.Any) return "fail no server settings for this prefab";
        var before = _ssSets.Select(x => x.Clone()).ToList();
        var after = _ssSets.Select(x => x.Clone()).ToList();
        var cur = after.FirstOrDefault(s => s.I == ins);
        var set = cur ?? new MonumentSettings { I = ins };
        change(set);
        if (info.Zones.Count == 0) set.NoSafe = false;
        if (info.Quarries.Count == 0) set.Q = false;
        if (info.Puzzles.Count == 0) set.Pz = false;
        if (cur == null && !set.Empty) after.Add(set);
        else if (cur != null && set.Empty) after.Remove(cur);
        if (before.Count == after.Count && before.Zip(after).All(p => p.First.Same(p.Second))) return "ok";
        MonumentServerSettingsSetAll(after);
        Push(new MonumentSettingsOp(this, before, after.Select(x => x.Clone()).ToList(), label));
        return "ok";
    }
    string MonumentServerSettingsSetNoSafe(Inst ins, bool on) => MonumentServerSettingsChange(ins, on ? "Remove safe zone" : "Keep safe zone", s => s.NoSafe = on);
    string MonumentServerSettingsSetQuarry(Inst ins, string fuel, float wpf, float work, Dictionary<string, float> outp) => MonumentServerSettingsChange(ins, "Quarry settings", s =>
    {
        s.Q = true; s.Fuel = fuel ?? "diesel_barrel"; s.Wpf = wpf; s.Work = work; s.Out = outp != null ? new Dictionary<string, float>(outp) : new();
    });
    string MonumentServerSettingsClearQuarry(Inst ins) => MonumentServerSettingsChange(ins, "Quarry: game settings", s => { s.Q = false; s.Fuel = "diesel_barrel"; s.Wpf = s.Work = -1f; s.Out.Clear(); });
    string MonumentServerSettingsSetPuzzle(Inst ins, float reset, float radius, int scale) => MonumentServerSettingsChange(ins, "Puzzle reset settings", s => { s.Pz = reset > 0 || radius > 0 || scale >= 0; s.Reset = reset; s.Radius = radius; s.Scale = scale; });

    // ---------------------------------------------------------------- Inspector section
    sealed class MonumentSettingsUi
    {
        public VBoxContainer Box, SafeBox, QBox, PzBox, OutBox; public Label Head, SafeInfo, QHead, QInfo, PzHead, PzInfo; public CheckBox NoSafe;
        public OptionButton Fuel, Scale; public SpinBox Wpf, Work, Reset, Radius; public readonly Dictionary<string, SpinBox> Out = new();
        public string Sig; public Inst For;
    }
    MonumentSettingsUi _ssUi;
    bool _ssUiSetting, _ssBuilt;

    // Hook (UiStartAndCamera.cs, Inspector content box)
    void BuildServerSetRow(VBoxContainer vb)
    {
        var u = new MonumentSettingsUi { Box = new VBoxContainer { Name = "ServerSettings26", Visible = false } };
        u.Box.AddThemeConstantOverride("separation", 4);
        vb.AddChild(u.Box);
        u.Head = new Label { Text = "Server settings (Server Plugin)", TooltipText = "Applied on your server by the RustBuildHelper plugin (Tools ▸ Utilities ▸ Server Plugin…)" };
        u.Head.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1f));
        u.Box.AddChild(u.Head);
        float w = InspW - 24;
        Label Small(VBoxContainer parent)
        {
            var l = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(w, 0), Modulate = new Color(1, 1, 1, 0.75f) };
            l.AddThemeFontSizeOverride("font_size", 12); parent.AddChild(l); return l;
        }
        SpinBox Spin(VBoxContainer parent, string label, double min, double max, double step, string tip, Action<double> changed)
        {
            var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6); parent.AddChild(r);
            r.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(170, 0), TooltipText = tip });
            var sp = new SpinBox { MinValue = min, MaxValue = max, Step = step, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip, SelectAllOnFocus = true };
            sp.ValueChanged += v => { if (!_ssUiSetting && u.For != null) changed(v); };
            r.AddChild(sp);
            return sp;
        }
        // safe zone
        u.SafeBox = new VBoxContainer(); u.Box.AddChild(u.SafeBox);
        u.NoSafe = new CheckBox { Text = "Remove safe zone", FocusMode = Control.FocusModeEnum.None, TooltipText = "The server switches this monument's safe zone off and removes its auto turrets / sentries. Removing the plugin (or this tick) brings them back." };
        u.NoSafe.Toggled += on => { if (!_ssUiSetting && u.For != null) MonumentServerSettingsSetNoSafe(u.For, on); };
        u.SafeBox.AddChild(u.NoSafe);
        u.SafeInfo = Small(u.SafeBox);
        // quarry / pump jack
        u.QBox = new VBoxContainer(); u.QBox.AddThemeConstantOverride("separation", 3); u.Box.AddChild(u.QBox);
        u.QHead = new Label(); u.QHead.AddThemeColorOverride("font_color", new Color(0.85f, 0.8f, 0.55f)); u.QBox.AddChild(u.QHead);
        var fr = new HBoxContainer(); fr.AddThemeConstantOverride("separation", 6); u.QBox.AddChild(fr);
        fr.AddChild(new Label { Text = "Fuel", CustomMinimumSize = new Vector2(170, 0) });
        u.Fuel = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "The item it burns. No fuel: it runs whenever it is switched on." };
        foreach (var (_, n) in MonumentServerSettingsFuels) u.Fuel.AddItem(n);
        u.Fuel.ItemSelected += _ => { if (!_ssUiSetting && u.For != null) MonumentServerSettingsQuarryFromUi(u); };
        fr.AddChild(u.Fuel);
        u.Wpf = Spin(u.QBox, "Work per fuel", 1, 1000000, 1, "How much work one fuel gives (the game: 1000). With the outputs below per fuel, more work = one fuel lasts longer.", _ => MonumentServerSettingsQuarryFromUi(u));
        u.Work = Spin(u.QBox, "Work per tick", 0.1, 100000, 0.1, "Work done every tick (the game: 15, a tick every 5 s). More = faster.", _ => MonumentServerSettingsQuarryFromUi(u));
        u.OutBox = new VBoxContainer(); u.OutBox.AddThemeConstantOverride("separation", 3); u.QBox.AddChild(u.OutBox);
        u.QInfo = Small(u.QBox);
        var qr = new Button { Text = "Game settings", FocusMode = Control.FocusModeEnum.None, TooltipText = "Remove this quarry's settings: the server keeps the game's" };
        qr.Pressed += () => { if (u.For != null) MonumentServerSettingsClearQuarry(u.For); };
        u.QBox.AddChild(qr);
        // puzzle resets
        u.PzBox = new VBoxContainer(); u.PzBox.AddThemeConstantOverride("separation", 3); u.Box.AddChild(u.PzBox);
        u.PzHead = new Label(); u.PzHead.AddThemeColorOverride("font_color", new Color(0.85f, 0.7f, 1f)); u.PzBox.AddChild(u.PzHead);
        u.Reset = Spin(u.PzBox, "Reset time (minutes)", 1, 10080, 0.5, "Time between monument resets (loot, doors, fuses and card readers come back)", _ => MonumentServerSettingsPuzzleFromUi(u));
        u.Radius = Spin(u.PzBox, "Player detection radius (m)", 1, 1000, 1, "A reset waits while a player is this close", _ => MonumentServerSettingsPuzzleFromUi(u));
        var sr = new HBoxContainer(); sr.AddThemeConstantOverride("separation", 6); u.PzBox.AddChild(sr);
        sr.AddChild(new Label { Text = "Scale with population", CustomMinimumSize = new Vector2(170, 0) });
        u.Scale = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "On: the more players are online, the shorter the reset time (the server's spawn.min_rate / spawn.max_rate decide how much)" };
        u.Scale.AddItem("Game default", 0); u.Scale.AddItem("On", 1); u.Scale.AddItem("Off", 2);
        u.Scale.ItemSelected += _ => { if (!_ssUiSetting && u.For != null) MonumentServerSettingsPuzzleFromUi(u); };
        sr.AddChild(u.Scale);
        u.PzInfo = Small(u.PzBox);
        var pr = new Button { Text = "Game settings", FocusMode = Control.FocusModeEnum.None, TooltipText = "Remove the puzzle reset settings: the server keeps the game's" };
        pr.Pressed += () => { if (u.For != null) MonumentServerSettingsSetPuzzle(u.For, -1, -1, -1); };
        u.PzBox.AddChild(pr);
        SpawnMonumentsMonRow(u.Box);   // SpawnMonuments.cs: Players can spawn here
        _ssUi = u;
        if (!_ssBuilt) { _ssBuilt = true; GetTree().ProcessFrame += MonumentServerSettingsTick; }
    }

    void MonumentServerSettingsQuarryFromUi(MonumentSettingsUi u)
    {
        var info = MonumentServerSettingsOf(u.For); if (info == null || info.Quarries.Count == 0) return;
        var outp = new Dictionary<string, float>();
        foreach (var kv in u.Out) outp[kv.Key] = (float)kv.Value.Value;
        int fi = Mathf.Clamp(u.Fuel.Selected, 0, MonumentServerSettingsFuels.Length - 1);
        MonumentServerSettingsSetQuarry(u.For, MonumentServerSettingsFuels[fi].Id, (float)u.Wpf.Value, (float)u.Work.Value, outp);
    }
    void MonumentServerSettingsPuzzleFromUi(MonumentSettingsUi u)
    {
        int sc = u.Scale.Selected == 1 ? 1 : u.Scale.Selected == 2 ? 0 : -1;
        MonumentServerSettingsSetPuzzle(u.For, (float)u.Reset.Value * 60f, (float)u.Radius.Value, sc);
    }

    void MonumentServerSettingsUiRefresh(MonumentSettingsUi u, Inst ins)
    {
        var info = MonumentServerSettingsOf(ins);
        u.Box.Visible = info != null && info.Any;
        u.For = u.Box.Visible ? ins : null;
        if (u.For == null) { u.Sig = null; return; }
        var s = MonumentServerSettingsSetOf(ins);
        string sig = $"{ins.GetHashCode()}|{s?.NoSafe}|{s?.Q}|{s?.Fuel}|{s?.Wpf}|{s?.Work}|{(s == null ? "" : string.Join(",", s.Out.Select(kv => kv.Key + kv.Value)))}|{s?.Pz}|{s?.Reset}|{s?.Radius}|{s?.Scale}";
        if (sig == u.Sig) return;
        u.Sig = sig;
        _ssUiSetting = true;
        u.SafeBox.Visible = info.Zones.Count > 0;
        u.NoSafe.ButtonPressed = s?.NoSafe ?? false;
        u.SafeInfo.Text = (s?.NoSafe ?? false)
            ? $"The server switches {(info.Zones.Count == 1 ? "the safe zone" : $"its {info.Zones.Count} safe zones")} off and removes the auto turrets / sentries inside (drawn crossed out here)."
            : $"This monument has {(info.Zones.Count == 1 ? "a safe zone" : $"{info.Zones.Count} safe zones")}. Tick to make it a normal (PvP) area on the server.";
        u.QBox.Visible = info.Quarries.Count > 0;
        if (info.Quarries.Count > 0)
        {
            var q = info.Quarries[0];
            bool pump = q.Liquid && !q.Solid;
            u.QHead.Text = (pump ? "Pump jack" : "Quarry") + (info.Quarries.Count > 1 ? $" ({info.Quarries.Count} in this prefab, same settings)" : "");
            bool own = s?.Q ?? false;
            string fuel = own ? s.Fuel : "diesel_barrel";
            u.Fuel.Selected = Math.Max(0, Array.FindIndex(MonumentServerSettingsFuels, f => f.Id == fuel));
            float wpf = own && s.Wpf > 0 ? s.Wpf : q.Wpf, work = own && s.Work > 0 ? s.Work : q.Work;
            u.Wpf.Value = wpf; u.Work.Value = work;
            var defs = MonumentServerSettingsDefaultOut(q);
            string outSig = string.Join(",", defs.Select(d => d.item));
            if ((string)u.OutBox.GetMeta("sig", "") != outSig)
            {
                foreach (var c in u.OutBox.GetChildren()) { u.OutBox.RemoveChild(c); c.QueueFree(); }
                u.Out.Clear();
                foreach (var (item, _) in defs)
                {
                    var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6); u.OutBox.AddChild(r);
                    string nm = MonumentServerSettingsItemNames.TryGetValue(item, out var n) ? n : item;
                    string tip = $"{nm} made from one fuel (0 = none)";
                    r.AddChild(new Label { Text = nm + " per fuel", CustomMinimumSize = new Vector2(170, 0), TooltipText = tip });
                    var sp = new SpinBox { MinValue = 0, MaxValue = 1000000, Step = 1, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip, SelectAllOnFocus = true };
                    sp.ValueChanged += _ => { if (!_ssUiSetting && u.For != null) MonumentServerSettingsQuarryFromUi(u); };
                    r.AddChild(sp);
                    u.Out[item] = sp;
                }
                u.OutBox.SetMeta("sig", outSig);
            }
            foreach (var (item, amount) in defs) if (u.Out.TryGetValue(item, out var sp)) sp.Value = own && s.Out.TryGetValue(item, out var v) ? v : amount;
            float secs = work > 0 ? wpf / work * q.Rate : 0;
            u.QInfo.Text = (own ? "" : "Game settings. Change any value to give this " + (pump ? "pump jack" : "quarry") + " its own. ")
                + (fuel == "" ? "Runs without fuel whenever it is switched on." : $"One {MonumentServerSettingsFuels.First(f => f.Id == fuel).Name.Replace(" (game default)", "").ToLowerInvariant()} lasts {MonumentServerSettingsTime(secs)}.");
        }
        u.PzBox.Visible = info.Puzzles.Count > 0;
        if (info.Puzzles.Count > 0)
        {
            var p = info.Puzzles.OrderBy(x => float.IsInfinity(x.Reset) ? 1 : 0).First();
            var fin = info.Puzzles.Where(x => !float.IsInfinity(x.Reset)).Select(x => x.Reset).ToList();
            string range = fin.Count == 0 ? "never" : fin.Min() == fin.Max() ? MonumentServerSettingsTime(fin[0]) : $"{MonumentServerSettingsTime(fin.Min())}–{MonumentServerSettingsTime(fin.Max())}";
            u.PzHead.Text = $"Puzzle reset ({info.Puzzles.Count} in this monument, game: every {range})";
            bool own = s?.Pz ?? false;
            u.Reset.Value = (own && s.Reset > 0 ? s.Reset : float.IsInfinity(p.Reset) ? 1800f : p.Reset) / 60f;
            u.Radius.Value = own && s.Radius > 0 ? s.Radius : Mathf.Max(1f, p.Radius);
            u.Scale.Selected = !own || s.Scale < 0 ? 0 : s.Scale == 1 ? 1 : 2;
            bool scale = own && s.Scale >= 0 ? s.Scale == 1 : p.Scale;
            u.PzInfo.Text = (own ? "Applied to every puzzle reset of this monument. " : "Game settings. Change any value to apply it to every puzzle reset of this monument. ")
                + (scale ? "Scaling on: with more players online the time gets shorter (down to almost nothing at the server's spawn.max_rate population). " : "Scaling off: the time is always the same. ")
                + (p.Aiz ? "This monument waits until no player is inside its area, so the radius has little effect." : p.Blocks ? "" : "Players nearby do not hold the reset back here.");
        }
        _ssUiSetting = false;
    }
    static string MonumentServerSettingsTime(float s) => s >= 3600f ? $"{s / 3600f:0.#} h" : s >= 60f ? $"{s / 60f:0.#} min" : $"{s:0} s";

    void MonumentServerSettingsTick()
    {
        if (!IsInsideTree() || _ssUi == null) return;
        var sel = !_playMode && InstAlive(_selected) && _selection.Count <= 1 ? _selected : null;
        MonumentServerSettingsUiRefresh(_ssUi, sel);
        MonumentServerSettingsViewTick(sel);
        SpawnMonumentsMonTick(sel);   // SpawnMonuments.cs
    }

    // ---------------------------------------------------------------- map data
    // Hook (WriteMapExtBlob)
    int MonumentServerSettingsWriteXml(XElement root, Func<PrefabData, int> indexOf)
    {
        int n = 0;
        foreach (var s in _ssSets)
        {
            var info = MonumentServerSettingsOf(s.I);
            if (info == null || s.Empty) continue;
            var pd = ExtSavedPd(s.I); int idx = indexOf(pd);
            if (idx < 0) continue;
            string path = InstPath(s.I) ?? "";
            var xf = s.I.Node.GlobalTransform;
            Vector3 W(Vector3 local) { var g = xf * local; return new Vector3(g.X, g.Y, -g.Z); }
            XAttribute[] Head() => new[] { new XAttribute("id", pd.id), new XAttribute("index", idx), new XAttribute("x", F(pd.position.x)), new XAttribute("y", F(pd.position.y)), new XAttribute("z", F(pd.position.z)), new XAttribute("prefab", path) };
            if (s.NoSafe && info.Zones.Count > 0)
            {
                var e = new XElement("safezone", Head());
                foreach (var z in info.Zones) { var c = W(z.Center); e.Add(new XElement("zone", new XAttribute("x", F(c.X)), new XAttribute("y", F(c.Y)), new XAttribute("z", F(c.Z)), new XAttribute("r", F(z.Reach * xf.Basis.Scale.X)))); }
                root.Add(e); n++;
            }
            if (s.Q)
                foreach (var q in info.Quarries)
                {
                    var c = W(q.Local);
                    var e = new XElement("quarry", new XAttribute("id", pd.id), new XAttribute("index", idx), new XAttribute("x", F(c.X)), new XAttribute("y", F(c.Y)), new XAttribute("z", F(c.Z)), new XAttribute("prefab", path),
                        new XAttribute("fuel", s.Fuel ?? "diesel_barrel"), new XAttribute("wpf", F(s.Wpf)), new XAttribute("work", F(s.Work)));
                    foreach (var kv in s.Out) e.Add(new XElement("out", new XAttribute("item", kv.Key), new XAttribute("amount", F(kv.Value))));
                    root.Add(e); n++;
                }
            if (s.Pz && info.Puzzles.Count > 0)
            {
                root.Add(new XElement("puzzle", Head(), new XAttribute("reset", F(s.Reset)), new XAttribute("radius", F(s.Radius)), new XAttribute("scale", s.Scale)));
                n++;
            }
        }
        if (n > 0) GD.Print($"[serverset] wrote {n} server setting record(s)");
        return n;
    }

    // Hook (LoadMapExt; byIndex = map index → placed instance)
    void MonumentServerSettingsLoadXml(XElement root, Dictionary<int, Inst> byIndex)
    {
        _ssSets.Clear(); _ssViewSig = null;
        if (root == null) return;
        int lost = 0;
        Inst Find(XElement e)
        {
            uint id = uint.TryParse((string)e.Attribute("id"), out var u) ? u : 0;
            int index = (int)PF(e.Attribute("index"), -1);
            if (byIndex.TryGetValue(index, out var hi) && hi.Id == id) return hi;
            return null;
        }
        MonumentSettings Get(Inst i) { var s = _ssSets.FirstOrDefault(x => x.I == i); if (s == null) _ssSets.Add(s = new MonumentSettings { I = i }); return s; }
        foreach (var e in root.Elements())
        {
            if (e.Name != "safezone" && e.Name != "quarry" && e.Name != "puzzle") continue;
            var hit = Find(e);
            if (hit == null) { lost++; continue; }
            var s = Get(hit);
            if (e.Name == "safezone") s.NoSafe = true;
            else if (e.Name == "quarry")
            {
                s.Q = true; s.Fuel = (string)e.Attribute("fuel") ?? "diesel_barrel"; s.Wpf = PF(e.Attribute("wpf"), -1); s.Work = PF(e.Attribute("work"), -1);
                s.Out.Clear(); foreach (var o in e.Elements("out")) if (!string.IsNullOrEmpty((string)o.Attribute("item"))) s.Out[(string)o.Attribute("item")] = PF(o.Attribute("amount"));
            }
            else { s.Pz = true; s.Reset = PF(e.Attribute("reset"), -1); s.Radius = PF(e.Attribute("radius"), -1); s.Scale = (int)PF(e.Attribute("scale"), -1); }
        }
        if (_ssSets.Count > 0 || lost > 0) GD.Print($"[serverset] loaded {_ssSets.Count} monument setting(s){(lost > 0 ? $", {lost} record(s) lost (prefab not in the map)" : "")}");
    }

    // Server Plugin window counts (PluginBuild23.PbScan)
    int MonumentServerSettingsCount(string what) => _ssSets.Count(s => InstAlive(s.I) && (what == "safezone" ? s.NoSafe : what == "quarry" ? s.Q : s.Pz));

    // ---------------------------------------------------------------- safe zone view: removed = grey + crossed out, selected = green
    readonly List<Node3D> _ssViewNodes = new();
    string _ssViewSig;
    StandardMaterial3D _ssMatOff, _ssMatOn, _ssMatLine;

    void MonumentServerSettingsViewClear() { foreach (var n in _ssViewNodes) if (GodotObject.IsInstanceValid(n)) { n.GetParent()?.RemoveChild(n); n.QueueFree(); } _ssViewNodes.Clear(); _ssViewSig = null; }

    void MonumentServerSettingsViewTick(Inst sel)
    {
        // only with View ▸ Safe Zones on (VolumeViews.cs _vvOn[1]): selecting a monument with a big safe zone (apartments
        // complex) filled the whole view with green otherwise
        bool viewOn = _vvOn[1];
        string sig = (_playMode ? "p" : "e") + (viewOn ? "v" : "-") + "|" + (sel?.GetHashCode() ?? 0) + "|" + string.Join(",", _ssSets.Where(s => s.NoSafe && InstAlive(s.I)).Select(s => s.I.GetHashCode()));
        if (sig == _ssViewSig) return;
        MonumentServerSettingsViewClear();
        _ssViewSig = sig;
        if (_playMode || !viewOn) return;
        _ssMatOff ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(0.45f, 0.45f, 0.45f, 0.22f), CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 90 };
        _ssMatOn ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(0.15f, 1f, 0.35f, 0.16f), CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 90 };
        _ssMatLine ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.25f, 0.2f), NoDepthTest = true, RenderPriority = 91 };
        var shown = new HashSet<Inst>();
        foreach (var s in _ssSets) if (s.NoSafe && InstAlive(s.I)) { MonumentServerSettingsViewAdd(s.I, true); shown.Add(s.I); }
        if (sel != null && !shown.Contains(sel) && MonumentServerSettingsOf(sel)?.Zones.Count > 0) MonumentServerSettingsViewAdd(sel, false);
    }

    void MonumentServerSettingsViewAdd(Inst ins, bool removed)
    {
        var info = MonumentServerSettingsOf(ins);
        if (info == null || info.Zones.Count == 0) return;
        var root = new Node3D { Name = "SafeZone26" };
        foreach (var z in info.Zones)
        {
            root.AddChild(new MeshInstance3D { Mesh = z.Mesh, Transform = z.Xf, MaterialOverride = removed ? _ssMatOff : _ssMatOn, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            if (!removed) continue;
            // a cross over the zone: the four diagonals of its box (corner to corner) and an X on the ground plane
            var im = new ImmediateMesh();
            im.SurfaceBegin(Godot.Mesh.PrimitiveType.Lines, _ssMatLine);
            var c = new[] { new Vector3(-.5f, -.5f, -.5f), new Vector3(.5f, .5f, .5f), new Vector3(.5f, -.5f, -.5f), new Vector3(-.5f, .5f, .5f), new Vector3(-.5f, -.5f, .5f), new Vector3(.5f, .5f, -.5f), new Vector3(.5f, -.5f, .5f), new Vector3(-.5f, .5f, -.5f),
                            new Vector3(-.5f, 0, -.5f), new Vector3(.5f, 0, .5f), new Vector3(.5f, 0, -.5f), new Vector3(-.5f, 0, .5f) };
            float k = z.Sphere ? 0.7071f : 1f;   // inside the sphere
            foreach (var p in c) im.SurfaceAddVertex(p * k);
            im.SurfaceEnd();
            root.AddChild(new MeshInstance3D { Mesh = im, Transform = z.Xf, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
        ins.Node.AddChild(root);
        _ssViewNodes.Add(root);
    }
}
