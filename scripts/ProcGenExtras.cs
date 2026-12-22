extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// The MapGenny settings that are not generator constants (procx): heightmap image as the terrain (height.min / max /
// smooth / cuts / floor / water, through HeightmapImport's port of ConvertPNG2HeightMap), map name (height.name),
// cargo path (height.cargo / cargofast / cargoshore / cargomin), advert text (ads.*), plus the tabs of the custom
// prefab placement (ProcCustomPrefabs.cs) and "Double check work" (DoubleCheck.cs). The numeric MapGenny switches live
// in RustWorldGen (GennyMods.cs, TuneRegistry). Extra fields are merged into tabs of the same name.
public partial class Main
{
    static IEnumerable<(string tab, GenField[] fields)> GenExtraTabs()
    {
        yield return ("Heightmap", new[]
        {
            new GenField("hm.path", "Heightmap image (PNG/JPG, empty = generated terrain)", GenKind.Text, "", Tip: "Custom height map: the image replaces the generated height map after the Height Map step (same conversion as File ▸ Import ▸ Heightmap, island mode). Biomes, topology, monuments … are generated on it."),
            new GenField("hm.min", "Lowest land height (m)", GenKind.Float, "-2", -500, 500, 0.5, Unbounded: true),
            new GenField("hm.max", "Highest land height (m)", GenKind.Float, "200", -500, 500, 1, Unbounded: true),
            new GenField("hm.smooth", "Smoothing passes", GenKind.Int, "20", 0, 500, 1, Unbounded: true),
            new GenField("hm.cuts", "Coastal inlets (ocean cuts)", GenKind.Int, "40", 0, 500, 1, Unbounded: true),
            new GenField("hm.offshore", "Offshore depth (m)", GenKind.Float, "-30", -500, 500, 0.5, Unbounded: true),
            new GenField("hm.floor", "Sea bed depth (m)", GenKind.Float, "-35", -500, 500, 0.5, Unbounded: true),
            new GenField("hm.water", "Water level (m)", GenKind.Float, "0", -500, 500, 0.5, Unbounded: true),
            new GenField("hm.coastblur", "Soften the coastline", GenKind.Bool, "true"),
            new GenField("hm.invert", "Invert image", GenKind.Bool, "false"),
            new GenField("hm.flipv", "Flip image vertically", GenKind.Bool, "false"),
            new GenField("hm.normalize", "Stretch image to full range", GenKind.Bool, "false"),
        });
        yield return ("Heightmap", HpFields);   // GeneratorHeightPng.cs: the rest of the Import Heightmap options
        yield return ("Cargo & Text", new[]
        {
            new GenField("map.name", "Map name (start of the file name)", GenKind.Text, "", Tip: "Generated maps are saved as <name>.proceduralmap.<size>.<seed>.map."),
            new GenField("cargo.on", "Generate a cargo ship path", GenKind.Bool, "false", Tip: "After generation (and after Rerun Generation Steps when ticked there): the map's ocean path (oceanpathpoints), like Path Tools ▸ Cargo."),
            new GenField("cargo.fast", "Fast cargo path (corner to corner)", GenKind.Bool, "false"),
            new GenField("cargo.shore", "Cargo path distance from the shore (m)", GenKind.Float, "200", 1, 2000, 5, Unbounded: true),
            new GenField("cargo.mindepth", "Cargo path minimum water depth (m, 0 = off)", GenKind.Float, "8", 0, 200, 0.5, Unbounded: true, Tip: "Nodes stop moving towards the island once the water under them is shallower than this."),
            new GenField("ads.compound", "Advert text at the Outpost", GenKind.Text, "", Tip: "Letter prefabs; <br> = new line, <size=N> = size (10 = normal)."),
            new GenField("ads.gate1", "Advert text on Outpost gate 1", GenKind.Text, ""),
            new GenField("ads.gate2", "Advert text on Outpost gate 2", GenKind.Text, ""),
            new GenField("ads.bandit", "Advert text at Bandit Camp", GenKind.Text, ""),
        });
        yield return ("Custom Prefabs", CpFields);
        yield return ("Double Check", DcFields);
    }

    static readonly string[] GenTextKeys = { "ads.compound", "ads.gate1", "ads.gate2", "ads.bandit" };

    // tabs with the same name are merged (extra fields after the generator's)
    static (string tab, GenField[] fields)[] GenMergeTabs(IEnumerable<(string tab, GenField[] fields)> tabs)
    {
        var order = new List<string>(); var d = new Dictionary<string, List<GenField>>();
        foreach (var (t, f) in tabs) { if (!d.TryGetValue(t, out var l)) { d[t] = l = new List<GenField>(); order.Add(t); } l.AddRange(f); }
        return order.Select(t => (t, d[t].ToArray())).ToArray();
    }

    // keys that are kept in the settings although no field declares them (custom prefab rules)
    static bool GenKeepKey(string key) => key.StartsWith("step.") || key.StartsWith("cp.") || key.StartsWith("x26.");   // x26: GeneratorSteps.cs

    string GenS(string key) => _genValues.TryGetValue(key, out var v) ? v ?? "" : "";
    float GenF(string key, float def) => float.TryParse(GenS(key), System.Globalization.NumberStyles.Float, GenInv, out var v) ? v : def;

    /// <summary>Text settings + the heightmap image into a generator config.</summary>
    void GenApplyExtras(WGen.WorldGenConfig cfg)
    {
        foreach (var k in GenTextKeys) { string v = GenS(k); if (v.Length > 0) cfg.Text[k] = v; }
        string img = GenS("hm.path").Trim().Trim('"');
        if (img.Length == 0) return;
        if (!System.IO.File.Exists(img)) { GenStatus($"heightmap image not found: {img} (using the generated terrain)"); return; }
        var src = GenLoadHeightImage(img, out int w, out int h);
        if (src == null) { GenStatus("heightmap image unreadable: " + img); return; }
        var s = HpGenSettings();   // GeneratorHeightPng.cs: every option of the Import Heightmap window
        cfg.CustomHeight = res => PftRev(HmiConvert(src, w, h, res, s, null), res, 1);   // editor layout (row 0 = north) → library layout
    }

    // grey values of an image as HeightmapImport reads them (packed 16-bit export, grey, or colour elevation scale)
    float[] GenLoadHeightImage(string path, out int w, out int h)
    {
        var keep = (_hmiPath, _hmiSrc, _hmiSrcW, _hmiSrcH, _hmiSrcPacked, _hmiSrcColour);
        try
        {
            if (HmiLoadSource(path) != null) { w = h = 0; return null; }
            w = _hmiSrcW; h = _hmiSrcH;
            return _hmiSrc;
        }
        finally { (_hmiPath, _hmiSrc, _hmiSrcW, _hmiSrcH, _hmiSrcPacked, _hmiSrcColour) = keep; }
    }

    // A map of the same size and seed is kept: the new one becomes "… (2).map".
    string GenNewMapPath(string dir, uint size, uint seed)
    {
        string p = System.IO.Path.Combine(dir, GenMapFileName(size, seed)), b = p[..^System.IO.Path.GetExtension(p).Length], e = System.IO.Path.GetExtension(p);
        for (int n = 2; System.IO.File.Exists(p); n++) p = $"{b} ({n}){e}";
        return p;
    }
    string GenMapFileName(uint size, uint seed)
    {
        string n = string.Concat(GenS("map.name").Split(System.IO.Path.GetInvalidFileNameChars())).Trim();
        return (n.Length > 0 ? n + "." : "") + $"proceduralmap.{size}.{seed}.map";
    }

    // ---------------------------------------------------------------- after a new map / Rerun Generation Steps run
    // Cargo path, custom prefabs and the double check, each folded into one undo step with the run's own changes.
    float _cargoMinDepth;
    async Task<string> GenRunExtras(bool cargo, bool customPrefabs, bool doubleCheck, string tag)
    {
        var msgs = new List<string>();
        if (_world == null || _heightRaw == null) return "";
        int mark = _undoTop;
        if (customPrefabs && GenBool("cp.enabled")) { string cp = null; await BusyRunSync("Placing custom prefabs", () => cp = CpPlaceAll(out _)); msgs.Add(cp); LogGeneratorMemory("custom prefabs"); }   // ProgressUI.cs
        if (customPrefabs) msgs.AddRange(await GeneratorStepsRunGenerators());   // GeneratorSteps.cs: caves, dungeons, late tunnels, tunnel roads
        if (cargo && GenBool("cargo.on"))   // link42: after everything the run places in the sea (icebergs' rooms, island link, custom prefabs)
        {
            _cargoMinDepth = GenF("cargo.mindepth", 0f);
            try { string r = await GenerateCargoPathAsync(GenF("cargo.shore", 200f), GenBool("cargo.fast"), 100000); msgs.Add(r.StartsWith("ok") ? r.Substring(3) : "cargo: " + r); }   // perf2: progress window
            finally { _cargoMinDepth = 0f; }
            LogGeneratorMemory("cargo path");
        }
        UndoFold(mark, tag);
        if (doubleCheck && GenBool("dc.enabled") && _fastGenerationFast) await FastGenerationTrim();   // FastGeneration.cs: the double check loads the generator prefab source (GBs): start it from a trimmed heap
        if (doubleCheck && GenBool("dc.enabled")) { var h53 = BigMapDoubleCheckBefore(); int m53 = _undoTop; msgs.Add(await DcRunAsync(GenBool("dc.autofix"), true)); string s53 = BigMapDoubleCheckSettle(h53, m53); if (s53.Length > 0) msgs.Add(s53); LogGeneratorMemory("double check");
            string f56 = RunFinalCheck("after the double check"); if (f56.Length > 0) msgs.Add(f56); }   // FinalCheck.cs: its terrain fits / snaps changed the ground again
        if (_selPath != null) DeselectPath();   // gen58: nothing selected at the end of a run (the new cargo path was left selected, its node numbers showing)
        ClearSelection();
        string all = string.Join(" | ", msgs.Where(m => !string.IsNullOrEmpty(m)));
        if (all.Length > 0) GD.Print($"[{tag}] extras: {all}");
        return all;
    }

    // ---------------------------------------------------------------- the extras row on the steps tab of both modes (Rerun: after its steps, or alone)
    Control PmExtrasRow()
    {
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = _genRerun ? "After the steps also:" : "After generation also:", TooltipText = "Extras that run after the generator; their settings are on the Cargo and Double Check tabs (custom prefabs: the Custom Prefabs step below)" });
        CheckBox C(string text, string key, string tip) { var c = new CheckBox { Text = text, ButtonPressed = GenBool(key), TooltipText = tip }; c.Toggled += on => { _genValues[key] = on ? "true" : "false"; SaveGenSettings(); RebuildGenPanel(); }; row.AddChild(c); return c; }
        _pmCargo = C("Cargo path", "cargo.on", "Generate the cargo ship path (settings on the Cargo tab)");
        _pmCheck = C("Double check", "dc.enabled", "Check flying / buried prefabs and the alpha map (settings on the Double Check tab)");
        FastGenerationRow(row);   // FastGeneration.cs: fast creation
        return row;
    }
    bool PmAnyExtra() => GenBool("cp.enabled") || GenBool("cargo.on") || GenBool("dc.enabled") || GeneratorStepsAnyStep();   // GeneratorSteps.cs
    void PmSyncExtras()
    {
        if (_pmCustom != null && IsInstanceValid(_pmCustom)) _pmCustom.SetPressedNoSignal(GenBool("cp.enabled"));
        if (_pmCargo != null && IsInstanceValid(_pmCargo)) _pmCargo.SetPressedNoSignal(GenBool("cargo.on"));
        if (_pmCheck != null && IsInstanceValid(_pmCheck)) _pmCheck.SetPressedNoSignal(GenBool("dc.enabled"));
    }
    async Task<string> PmRunExtras(string commit, int mark)
    {
        _pmBusy = true;
        try
        {
            string ex = await GenRunExtras(true, true, true, "procedural extras");
            UndoFold(mark, "procedural steps + extras");
            return string.Join(" | ", new[] { commit, ex }.Where(s => !string.IsNullOrEmpty(s)));
        }
        finally { _pmBusy = false; }
    }

    /// <summary>Folds every undo step pushed since <paramref name="mark"/> (= _undoTop before) into one.</summary>
    void UndoFold(int mark, string label)
    {
        if (_undoTop - mark <= 1) return;
        var ops = _undoStack.GetRange(mark, _undoTop - mark);
        _undoStack.RemoveRange(mark, _undoStack.Count - mark);
        _undoTop = mark;
        Push(new CompositeOp(label, ops));
    }

}
