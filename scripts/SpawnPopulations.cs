using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Tools ▸ Map ▸ Spawn Populations and Trees… (plug36): settings for the server's spawn populations (trees, bushes, ores,
// collectables, logs… spawned by the game's SpawnHandler from assets/bundled/prefabs/autospawn/<folder>), saved with the map
// and applied by RustBuildHelper (feature "spawnpop", Harmony):
//   • Full-grown trees: saplings, dead and small trees become the full-grown tree of the same biome (prefab swaps; the table
//     below, from bmgjet's GrowTrees examples plus the rest of each biome; rows the current game lacks are left out).
//   • Resource folder swaps: a population spawns from another folder (e.g. arctic saplings → arctic forest).
//   • Density: TargetDensity multipliers for trees and bushes / ores / collectables / other resources.
// Saved as <spawnpop trees dtrees dores dcollect dother><folder from to/><prefab from to/><off from/></spawnpop>
// (<prefab> = the swaps in effect, <off> = table rows switched off); one undo step per change, co-op item kind "spawnpop".
public partial class Main
{
    public const string SpAuto = "assets/bundled/prefabs/autospawn/";
    // biome, from, to (resource/<folder>/<name>, without .prefab), on by default
    public static readonly (string Biome, string From, string To, bool On)[] SpTreeTable = SpBuildTable();
    static (string, string, string, bool)[] SpBuildTable()
    {
        var l = new List<(string, string, string, bool)>();
        void R(string b, string from, string to, bool on = true) => l.Add((b, "resource/" + from, "resource/" + to, on));
        void Cycle(string b, string fromFolder, string[] froms, string toFolder, string[] tos, bool on = true) { for (int i = 0; i < froms.Length; i++) R(b, fromFolder + "/" + froms[i], toFolder + "/" + tos[i % tos.Length], on); }
        // Arctic
        string[] arcticTall = { "pine_a_snow", "pine_c_snow", "douglas_fir_a_snow", "douglas_fir_b_snow", "douglas_fir_c_snow" };
        Cycle("Arctic", "v3_arctic_forest", new[] { "pine_dead_snow_a", "pine_dead_snow_b", "pine_dead_snow_c", "pine_dead_snow_d", "pine_dead_snow_e", "pine_dead_snow_f" }, "v3_arctic_forest", arcticTall);
        Cycle("Arctic", "v3_arctic_forest_saplings", new[] { "pine_sapling_a_snow", "pine_sapling_b_snow", "pine_sapling_c_snow", "pine_sapling_d_snow", "pine_sapling_e_snow" }, "v3_arctic_forest", arcticTall);
        Cycle("Arctic", "v3_arctic_forestside", new[] { "pine_dead_snow_e", "pine_dead_snow_f", "pine_sapling_d_snow", "pine_sapling_e_snow" }, "v3_arctic_forestside", new[] { "pine_a_snow", "pine_d_snow" });
        // Tundra
        string[] tundraTall = { "pine_a", "pine_c", "douglas_fir_a", "douglas_fir_b", "douglas_fir_c", "douglas_fir_d" };
        string[] deadAF = { "pine_dead_a", "pine_dead_b", "pine_dead_c", "pine_dead_d", "pine_dead_e", "pine_dead_f" };
        string[] saplings = { "pine_sapling_a", "pine_sapling_b", "pine_sapling_c", "pine_sapling_d", "pine_sapling_e" };
        Cycle("Tundra", "v3_tundra_forest", deadAF, "v3_tundra_forest", tundraTall);
        Cycle("Tundra", "v3_tundra_forest_dead", deadAF, "v3_tundra_forest", tundraTall);
        Cycle("Tundra", "v3_tundra_forest_saplings", saplings, "v3_tundra_forest", tundraTall);
        Cycle("Tundra", "v3_tundra_field_pines", saplings, "v3_tundra_field_pines", new[] { "pine_a", "pine_b", "pine_d" });
        Cycle("Tundra", "v3_tundra_field", new[] { "pine_dead_d", "pine_dead_e", "pine_dead_f" }, "v3_tundra_field_pines", new[] { "pine_a", "pine_b", "pine_d" });
        Cycle("Tundra", "v3_tundra_field", new[] { "birch_tiny_tundra", "birch_small_tundra", "birch_medium_tundra" }, "v3_tundra_field", new[] { "birch_big_tundra", "birch_large_tundra" });
        Cycle("Tundra", "v3_tundra_forestside", new[] { "birch_tiny_tundra", "birch_small_tundra", "birch_medium_tundra" }, "v3_tundra_field", new[] { "birch_big_tundra", "birch_large_tundra" });
        R("Tundra", "v3_tundra_forestside/douglas_fir_d_small", "v3_tundra_forest/douglas_fir_d");
        // Temperate (GrowTrees: dead beech → beech c, small birches → beech a, oak f → oak e)
        R("Temperate", "v3_temp_forest/american_beech_a_dead", "v3_temp_forest/american_beech_c");
        R("Temperate", "v3_temp_forest/birch_medium_temp", "v3_temp_forest/american_beech_a");
        R("Temperate", "v3_temp_forestside/american_beech_e_dead", "v3_temp_forestside/american_beech_e");
        Cycle("Temperate", "v3_temp_forestside", new[] { "birch_tiny_temp", "birch_small_temp", "birch_medium_temp" }, "v3_temp_forest", new[] { "american_beech_a" });
        R("Temperate", "v3_temp_field/oak_f", "v3_temp_field/oak_e");
        Cycle("Temperate", "v3_temp_field", new[] { "birch_tiny_temp", "birch_small_temp" }, "v3_temp_forest", new[] { "american_beech_a" });
        Cycle("Temperate", "v3_temp_beachside", new[] { "birch_tiny_temp", "birch_small_temp" }, "v3_temp_forest", new[] { "american_beech_a" }, false);   // beaches would become forest
        // Arid (GrowTrees: short palms → tall palm b)
        foreach (var f in new[] { "v3_arid_beachside", "v3_arid_field", "v3_arid_forest", "v3_arid_forestside" })
            Cycle("Arid", f, new[] { "palm_tree_short_a_entity", "palm_tree_short_b_entity", "palm_tree_short_c_entity" }, "v3_arid_forest", new[] { "palm_tree_tall_b_entity" });
        Cycle("Arid", "v3_arid_beachside", new[] { "palm_tree_small_a_entity", "palm_tree_small_b_entity", "palm_tree_small_c_entity" }, "v3_arid_forest", new[] { "palm_tree_tall_a_entity" });
        Cycle("Arid", "v3_arid_field", new[] { "palm_tree_small_b_entity", "palm_tree_small_c_entity" }, "v3_arid_forest", new[] { "palm_tree_tall_a_entity" });
        R("Arid", "v3_arid_forest/palm_tree_med_a_entity", "v3_arid_forest/palm_tree_tall_a_entity");
        // Jungle (GrowTrees: mauritia xs → s, trumpet sapling a → b, d → e)
        R("Jungle", "v3_jungle_forest/mauritia_flexuosa_xs", "v3_jungle_forest/mauritia_flexuosa_s");
        Cycle("Jungle", "v3_jungle_forest_saplings", new[] { "hura_crepitans_sapling_a", "hura_crepitans_sapling_b", "hura_crepitans_sapling_c", "hura_crepitans_sapling_d" }, "v3_jungle_forest", new[] { "hura_crepitans_a", "hura_crepitans_b", "hura_crepitans_c", "hura_crepitans_d" });
        R("Jungle", "v3_jungle_forest_saplings/mauritia_flexuosa_sapling", "v3_jungle_forest/mauritia_flexuosa_m");
        R("Jungle", "v3_jungle_forest_saplings/schizolobium_sapling_a", "v3_jungle_forest/schizolobium_a");
        R("Jungle", "v3_jungle_forest_saplings/trumpet_tree_sapling_a", "v3_jungle_forest_saplings/trumpet_tree_sapling_b");
        R("Jungle", "v3_jungle_forest_saplings/trumpet_tree_sapling_d", "v3_jungle_forest_saplings/trumpet_tree_sapling_e");
        Cycle("Jungle", "v3_jungle_forest_saplings", new[] { "trumpet_tree_sapling_b", "trumpet_tree_sapling_c", "trumpet_tree_sapling_e" }, "v3_jungle_forest", new[] { "trumpet_tree_b", "trumpet_tree_c", "trumpet_tree_d" }, false);
        // Tropical
        Cycle("Tropical", "v3_tropical_forest", new[] { "palm_tree_tropical_short_a_entity", "palm_tree_tropical_short_b_entity", "palm_tree_tropical_short_c_entity", "palm_tree_tropical_short_d_entity", "palm_tree_tropical_short_e_entity", "palm_tree_tropical_small_a_entity", "palm_tree_tropical_small_b_entity", "palm_tree_tropical_small_c_entity", "palm_tree_tropical_med_a_entity", "palm_tree_tropical_med_b_entity" },
            "v3_tropical_forest", new[] { "palm_tree_tropical_tall_a_entity", "palm_tree_tropical_tall_b_entity" });
        return l.ToArray();
    }
    // GrowTrees' folder swaps ("Add the example swaps")
    public static readonly (string From, string To)[] SpExampleFolders = { ("resource/v3_arctic_forest_saplings", "resource/v3_arctic_forest"), ("resource/v3_bushes_arctic", "resource/v3_arctic_forest") };
    public static string SpPath(string rel) => SpAuto + rel + ".prefab";

    public sealed class SpSet
    {
        public bool Trees; public float DTrees = 1, DOres = 1, DCollect = 1, DOther = 1;
        public List<(string From, string To)> Folders = new();
        public Dictionary<string, string> TreeTo = new();   // table row (from path) → chosen target path, when not the default
        public HashSet<string> TreeOff = new(), TreeOn = new();   // rows switched off / on against their default
        public SpSet Clone() => new() { Trees = Trees, DTrees = DTrees, DOres = DOres, DCollect = DCollect, DOther = DOther, Folders = Folders.ToList(), TreeTo = new(TreeTo), TreeOff = new(TreeOff), TreeOn = new(TreeOn) };
        public bool Any => Trees || Folders.Count > 0 || DTrees != 1 || DOres != 1 || DCollect != 1 || DOther != 1;
    }
    SpSet _sp = new();
    readonly object CoopSpKey = new();
    int _spVer;
    HashSet<string> _spKnown;   // prefab paths of the current game (null = game files not loaded: every row kept)

    void SpMapReset() { _sp = new SpSet(); _spVer++; _spUiDirty = true; }

    HashSet<string> SpKnown()
    {
        if (_spKnown != null || pool == null) return _spKnown;
        _spKnown = new HashSet<string>(pool.Paths.Where(p => p.StartsWith(SpAuto, StringComparison.OrdinalIgnoreCase)).Select(p => p.ToLowerInvariant()));
        return _spKnown;
    }
    bool SpExists(string path) { var k = SpKnown(); return k == null || k.Contains(path.ToLowerInvariant()); }
    // autospawn folders (resource/…, collectable/…) of the current game
    public List<string> SpFolders()
    {
        var k = SpKnown();
        if (k == null) return SpTreeTable.Select(r => r.From[..r.From.LastIndexOf('/')]).Distinct().OrderBy(x => x).ToList();
        return k.Select(p => p.Substring(SpAuto.Length)).Where(p => p.IndexOf('/') > 0).Select(p => p[..p.LastIndexOf('/')]).Where(f => f.StartsWith("resource/") || f.StartsWith("collectable/")).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    // rows of the table the current game has; missing = rows left out
    public List<(string Biome, string From, string To, bool On)> SpRows(out int missing)
    {
        var res = new List<(string, string, string, bool)>(); missing = 0;
        foreach (var r in SpTreeTable)
        {
            string from = SpPath(r.From), to = _sp.TreeTo.TryGetValue(from, out var t) ? t : SpPath(r.To);
            if (!SpExists(from) || !SpExists(to)) { missing++; continue; }
            bool on = r.On ? !_sp.TreeOff.Contains(from) : _sp.TreeOn.Contains(from);
            res.Add((r.Biome, from, to, on));
        }
        return res;
    }
    // the prefab swaps written to the map
    public List<(string From, string To)> SpSwaps() => _sp.Trees ? SpRows(out _).Where(r => r.On).Select(r => (r.From, r.To)).ToList() : new();

    // full-grown targets offered for a row: the trees of the target's folder and of the row's own folder that are not swapped away
    List<string> SpTargets(string from, string to)
    {
        var swapped = new HashSet<string>(SpTreeTable.Select(r => SpPath(r.From)));
        var folders = new[] { to[..to.LastIndexOf('/')], from[..from.LastIndexOf('/')] }.Distinct();
        var l = new List<string> { to };
        var k = SpKnown();
        if (k != null) foreach (var f in folders) l.AddRange(k.Where(p => p.StartsWith(f + "/") && p.LastIndexOf('/') == f.Length && !swapped.Contains(p)).OrderBy(p => p));
        return l.Distinct().ToList();
    }

    sealed class SpOp : IUndoable
    {
        readonly Main m; public SpSet Before, After; readonly string label; public string Key; public ulong At;
        public string Label => label;
        public SpOp(Main m, SpSet b, SpSet a, string label) { this.m = m; Before = b; After = a; this.label = label; }
        public void DoUndo() => m.SpSetAll(Before);
        public void DoRedo() => m.SpSetAll(After);
    }
    void SpSetAll(SpSet s) { _sp = s.Clone(); _spVer++; _spUiDirty = true; }
    void SpEdit(string label, Action<SpSet> change, string key = null, bool rebuild = true)
    {
        var before = _sp.Clone();
        change(_sp);
        if (SpXml(before).ToString() == SpXml(_sp).ToString()) return;
        var after = _sp.Clone();
        _spVer++;
        if (rebuild) _spUiDirty = true;
        ulong now = Time.GetTicksMsec();
        if (key != null && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] is SpOp last && last.Key == key && now - last.At < 2000)
        { last.After = after; last.At = now; CoopMarkDirty(); return; }
        Push(new SpOp(this, before, after, label) { Key = key, At = now });
    }
    public string SpSetTrees(bool on) { if (_world == null) return "fail no map"; SpEdit(on ? "Full-grown trees on" : "Full-grown trees off", s => s.Trees = on); return "ok"; }

    // ---------------------------------------------------------------- map data (MapExt.cs hooks)
    static string F2(float v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    XElement SpXml(SpSet s)
    {
        var e = new XElement("spawnpop", new XAttribute("trees", s.Trees ? 1 : 0), new XAttribute("dtrees", F2(s.DTrees)), new XAttribute("dores", F2(s.DOres)), new XAttribute("dcollect", F2(s.DCollect)), new XAttribute("dother", F2(s.DOther)));
        foreach (var (f, t) in s.Folders) e.Add(new XElement("folder", new XAttribute("from", f), new XAttribute("to", t)));
        var keep = _sp; _sp = s;
        try { foreach (var (f, t) in SpSwaps()) e.Add(new XElement("prefab", new XAttribute("from", f), new XAttribute("to", t))); } finally { _sp = keep; }
        foreach (var f in s.TreeOff.OrderBy(x => x)) e.Add(new XElement("off", new XAttribute("from", f)));
        foreach (var f in s.TreeOn.OrderBy(x => x)) e.Add(new XElement("on", new XAttribute("from", f)));
        foreach (var kv in s.TreeTo.OrderBy(x => x.Key)) e.Add(new XElement("target", new XAttribute("from", kv.Key), new XAttribute("to", kv.Value)));
        return e;
    }
    SpSet SpFrom(XElement e)
    {
        var s = new SpSet();
        if (e == null) return s;
        float D(string n) { float v = PF(e.Attribute(n), 1f); return v >= 0f && v <= 20f ? v : 1f; }
        s.Trees = PF(e.Attribute("trees"), 0) != 0; s.DTrees = D("dtrees"); s.DOres = D("dores"); s.DCollect = D("dcollect"); s.DOther = D("dother");
        foreach (var x in e.Elements("folder")) { string f = (string)x.Attribute("from"), t = (string)x.Attribute("to"); if (!string.IsNullOrEmpty(f) && !string.IsNullOrEmpty(t)) s.Folders.Add((f, t)); }
        foreach (var x in e.Elements("off")) if ((string)x.Attribute("from") is string f) s.TreeOff.Add(f);
        foreach (var x in e.Elements("on")) if ((string)x.Attribute("from") is string f) s.TreeOn.Add(f);
        foreach (var x in e.Elements("target")) if ((string)x.Attribute("from") is string f && (string)x.Attribute("to") is string t) s.TreeTo[f] = t;
        return s;
    }
    int SpWriteXml(XElement root)
    {
        if (!_sp.Any) return 0;
        var e = SpXml(_sp);
        root.Add(e);
        GD.Print($"[spawnpop] wrote {e.Elements("prefab").Count()} prefab swap(s), {_sp.Folders.Count} folder swap(s), density {F2(_sp.DTrees)}/{F2(_sp.DOres)}/{F2(_sp.DCollect)}/{F2(_sp.DOther)}");
        return 1;
    }
    void SpLoadXml(XElement root)
    {
        _sp = SpFrom(root?.Element("spawnpop")); _spVer++; _spUiDirty = true;
        if (_sp.Any) GD.Print($"[spawnpop] loaded: trees={_sp.Trees}, {_sp.Folders.Count} folder swap(s)");
    }

    // ---------------------------------------------------------------- co-op (item kind "spawnpop", one item)
    byte[] CoopSpBytes() => _sp.Any || _sp.TreeOff.Count > 0 || _sp.TreeOn.Count > 0 || _sp.TreeTo.Count > 0 ? Utf8(SpXml(_sp).ToString(SaveOptions.DisableFormatting)) : null;
    void CoopRebuildSp(List<CoopMerge> merged)
    {
        var m = merged.FirstOrDefault();
        _sp = SpFrom(m == null ? null : XElement.Parse(Utf8s(m.D))); _spVer++; _spUiDirty = true;
    }

    // placed prefabs of the map that the swaps change too (the game swaps every tree made from those prefabs)
    public int SpPlacedHits()
    {
        var from = new HashSet<string>(SpSwaps().Select(s => s.From));
        if (from.Count == 0) return 0;
        int n = 0;
        foreach (var ins in instances) if (InstAlive(ins) && from.Contains((InstPath(ins) ?? "").ToLowerInvariant())) n++;
        return n;
    }

    // ---------------------------------------------------------------- window
    PanelContainer _spWin;
    bool _spUiDirty = true;
    CheckBox _spTreesChk;
    SpinBox[] _spDens;
    VBoxContainer _spRows, _spFolderRows;
    Label _spPopMsg;
    string _spBiome = "All";

    public void ToggleSpawnPopWindow()
    {
        if (_spWin == null) SpBuildWindow();
        _spWin.Visible = !_spWin.Visible;
        if (_spWin.Visible) { _spWin.MoveToFront(); _spUiDirty = true; }
    }

    void SpBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _spWin = new PanelContainer { Name = "SpawnPopulations", Position = new Vector2(110, 80), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        vb.AddChild(new Label
        {
            Text = "The game keeps the map filled with trees, bushes, ores, hemp, logs and more (its spawn populations). These settings change what it spawns on this map. Saved with the map; the RustBuildHelper server plugin applies them on the server.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(700, 0), Modulate = new Color(1, 1, 1, 0.75f),
        });
        // density
        var dh = new HBoxContainer(); dh.AddThemeConstantOverride("separation", 6);
        dh.AddChild(new Label { Text = "Amount", TooltipText = "How many the game keeps on the map, compared to normal (1 = the game's own amount)" });
        string[] dn = { "Trees and bushes", "Ores", "Hemp, mushrooms, berries…", "Logs, driftwood, barrels…" };
        _spDens = new SpinBox[4];
        for (int i = 0; i < 4; i++)
        {
            int k = i;
            dh.AddChild(new Label { Text = dn[i], Modulate = new Color(1, 1, 1, 0.8f) });
            var sb = _spDens[i] = new SpinBox { MinValue = 0, MaxValue = 10, Step = 0.05, Value = 1, Prefix = "×", CustomMinimumSize = new Vector2(80, 0), SelectAllOnFocus = true, TooltipText = "1 = normal, 2 = twice as many, 0 = none" };
            sb.ValueChanged += v => SpEdit("Spawn amount", s => { float f = (float)Math.Round(v, 3); if (k == 0) s.DTrees = f; else if (k == 1) s.DOres = f; else if (k == 2) s.DCollect = f; else s.DOther = f; }, "dens" + k, false);
            dh.AddChild(sb);
        }
        vb.AddChild(dh);
        vb.AddChild(new HSeparator());
        // trees
        var th = new HBoxContainer(); th.AddThemeConstantOverride("separation", 8);
        _spTreesChk = new CheckBox { Text = "Full-grown trees", FocusMode = Control.FocusModeEnum.None, TooltipText = "Saplings, dead trees and small trees grow up: the game spawns the full-grown tree of the same biome instead (trees already placed in the map too)" };
        _spTreesChk.Toggled += on => SpSetTrees(on);
        th.AddChild(_spTreesChk);
        th.AddChild(new Label { Text = "Biome" });
        var bio = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        var biomes = new List<string> { "All" }; biomes.AddRange(SpTreeTable.Select(r => r.Biome).Distinct());
        foreach (var b in biomes) bio.AddItem(b);
        bio.ItemSelected += ix => { _spBiome = biomes[(int)ix]; _spUiDirty = true; };
        th.AddChild(bio);
        Button TB(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; th.AddChild(b); return b; }
        TB("All On", "Tick every row of the shown biome", () => SpEdit("Tree swaps on", s => { foreach (var r in SpRows(out _).Where(r => _spBiome == "All" || r.Biome == _spBiome)) SpRowSet(s, r.From, true); }));
        TB("All Off", "Untick every row of the shown biome", () => SpEdit("Tree swaps off", s => { foreach (var r in SpRows(out _).Where(r => _spBiome == "All" || r.Biome == _spBiome)) SpRowSet(s, r.From, false); }));
        TB("Defaults", "Back to the default table (all rows, default targets)", () => SpEdit("Tree swaps default", s => { s.TreeOff.Clear(); s.TreeOn.Clear(); s.TreeTo.Clear(); }));
        vb.AddChild(th);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(700, 330), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _spRows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(_spRows); vb.AddChild(scroll);
        vb.AddChild(new HSeparator());
        // folder swaps
        var fh = new HBoxContainer(); fh.AddThemeConstantOverride("separation", 8);
        fh.AddChild(new Label { Text = "Resource folder swaps", TooltipText = "A population that spawns from the first folder spawns from the second one instead" });
        var add = new Button { Text = "Add Swap", FocusMode = Control.FocusModeEnum.None };
        add.Pressed += () => SpEdit("Add folder swap", s => { var f = SpFolders(); s.Folders.Add((f.FirstOrDefault() ?? "resource/v3_arctic_forest_saplings", f.FirstOrDefault() ?? "resource/v3_arctic_forest")); });
        var ex = new Button { Text = "Add the Example Swaps", FocusMode = Control.FocusModeEnum.None, TooltipText = "Arctic saplings and arctic bushes spawn arctic forest trees" };
        ex.Pressed += () => SpEdit("Add example folder swaps", s => { foreach (var p in SpExampleFolders) if (!s.Folders.Contains(p)) s.Folders.Add(p); });
        fh.AddChild(add); fh.AddChild(ex);
        vb.AddChild(fh);
        _spFolderRows = new VBoxContainer();
        vb.AddChild(_spFolderRows);
        _spPopMsg = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(700, 0), Modulate = new Color(1, 1, 1, 0.8f) };
        _spPopMsg.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_spPopMsg);
        _spWin.AddChild(vb);
        _uiLayer.AddChild(_spWin);
        MakeFloating(_spWin, "Spawn Populations and Trees", 740, 0);
        GetTree().ProcessFrame += SpTick;
    }

    void SpRowSet(SpSet s, string from, bool on)
    {
        bool def = SpTreeTable.Any(r => SpPath(r.From) == from && r.On);
        if (on == def) { s.TreeOff.Remove(from); s.TreeOn.Remove(from); }
        else if (on) s.TreeOn.Add(from); else s.TreeOff.Add(from);
    }

    static string SpShort(string p) { var f = p.StartsWith(SpAuto) ? p[SpAuto.Length..] : p; f = f.StartsWith("resource/") ? f[9..] : f; return f.EndsWith(".prefab") ? f[..^7] : f; }

    void SpRebuildUi()
    {
        _spUiDirty = false;
        if (_spWin == null) return;
        _spTreesChk.SetPressedNoSignal(_sp.Trees);
        float[] d = { _sp.DTrees, _sp.DOres, _sp.DCollect, _sp.DOther };
        for (int i = 0; i < 4; i++) _spDens[i].SetValueNoSignal(d[i]);
        foreach (var c in _spRows.GetChildren()) { _spRows.RemoveChild(c); c.QueueFree(); }
        var rows = SpRows(out int missing);
        foreach (var r in rows.Where(r => _spBiome == "All" || r.Biome == _spBiome))
        {
            var h = new HBoxContainer(); h.AddThemeConstantOverride("separation", 6);
            string from = r.From;
            var chk = new CheckBox { ButtonPressed = r.On, FocusMode = Control.FocusModeEnum.None, Disabled = !_sp.Trees, TooltipText = from };
            chk.Toggled += on => SpEdit(on ? "Tree swap on" : "Tree swap off", s => SpRowSet(s, from, on));
            h.AddChild(chk);
            h.AddChild(new Label { Text = r.Biome, CustomMinimumSize = new Vector2(76, 0), Modulate = new Color(1, 1, 1, 0.6f) });
            h.AddChild(new Label { Text = SpShort(from), CustomMinimumSize = new Vector2(290, 0), TooltipText = from, ClipText = true, Modulate = r.On && _sp.Trees ? Colors.White : new Color(1, 1, 1, 0.5f) });
            h.AddChild(new Label { Text = "→" });
            var to = new OptionButton { FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(280, 0), Disabled = !_sp.Trees, TooltipText = "The full-grown tree spawned instead" };
            var targets = SpTargets(from, r.To);
            foreach (var t in targets) to.AddItem(SpShort(t));
            to.Select(0);
            to.ItemSelected += ix => { string t = targets[(int)ix]; var defTo = SpPath(SpTreeTable.First(x => SpPath(x.From) == from).To); SpEdit("Tree swap target", s => { if (t == defTo) s.TreeTo.Remove(from); else s.TreeTo[from] = t; }); };
            h.AddChild(to);
            _spRows.AddChild(h);
        }
        foreach (var c in _spFolderRows.GetChildren()) { _spFolderRows.RemoveChild(c); c.QueueFree(); }
        var folders = SpFolders();
        for (int i = 0; i < _sp.Folders.Count; i++)
        {
            int ix = i; var (f, t) = _sp.Folders[i];
            var h = new HBoxContainer(); h.AddThemeConstantOverride("separation", 6);
            OptionButton Pick(string cur, Action<string> set)
            {
                var ob = new OptionButton { FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(300, 0) };
                var l = folders.ToList(); if (!l.Contains(cur)) l.Insert(0, cur);
                foreach (var x in l) ob.AddItem(x);
                ob.Select(l.IndexOf(cur));
                ob.ItemSelected += k => set(l[(int)k]);
                return ob;
            }
            h.AddChild(Pick(f, v => SpEdit("Folder swap", s => { if (ix < s.Folders.Count) s.Folders[ix] = (v, s.Folders[ix].To); })));
            h.AddChild(new Label { Text = "→" });
            h.AddChild(Pick(t, v => SpEdit("Folder swap", s => { if (ix < s.Folders.Count) s.Folders[ix] = (s.Folders[ix].From, v); })));
            var del = new Button { Text = "✕", TooltipText = "Remove", FocusMode = Control.FocusModeEnum.None };
            del.Pressed += () => SpEdit("Remove folder swap", s => { if (ix < s.Folders.Count) s.Folders.RemoveAt(ix); });
            h.AddChild(del);
            if (!SpKnown()?.Any(p => p.StartsWith(SpAuto + t + "/")) ?? false) h.AddChild(new Label { Text = "not in this game version", Modulate = new Color(1f, 0.6f, 0.4f) });
            _spFolderRows.AddChild(h);
        }
        if (_sp.Folders.Count == 0) _spFolderRows.AddChild(new Label { Text = "None.", Modulate = new Color(1, 1, 1, 0.6f) });
        int on = rows.Count(r => r.On), placed = SpPlacedHits();
        _spPopMsg.Text = (_sp.Trees ? $"Full-grown trees: {on} of {rows.Count} swaps on{(placed > 0 ? $"; {placed} tree(s) placed in this map change too" : "")}." : "Full-grown trees off.")
            + (missing > 0 ? $" {missing} swap(s) of the table are not in this game version and are left out." : "")
            + (_sp.Folders.Count > 0 ? $" {_sp.Folders.Count} folder swap(s)." : "");
    }

    void SpTick()
    {
        if (_spWin == null || !IsInsideTree() || !_spWin.Visible) return;
        if (_spUiDirty) SpRebuildUi();
    }
}
