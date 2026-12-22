extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Multi Island "never duplicate these monuments" list (Multi Island tab; RustWorldGen IslandMap.UniqueGroup) and the
// verifier for it and the map edge fade (terrain.edgefade, GennyMods.EdgeCut / EdgeReblend). Saved settings without
// the list get the default through GenSetValues (defaults first, then the file).
public partial class Main
{
    static readonly string GenUniqueDefault = string.Join(", ", WGen.IslandMap.DefaultUnique);

    static IEnumerable<(string tab, GenField[] fields)> GenUniqueTabs()
    {
        yield return ("Multi Island", new[]
        {
            new GenField("mon.unique", "Never place these monuments twice (comma separated)", GenKind.Text, GenUniqueDefault,
                Tip: "Multi Island: each listed monument appears at most once on the whole map (the biggest island that has room gets it), even when Don't double up monuments is off. Names are monument prefab names; a name also covers its numbered versions, so harbor = harbor_1 and harbor_2 (Harbors), ferry_terminal = Ferry Terminal, apartments_complex = Apartment Complex. Empty = every island gets its own."),
        });
    }

    static List<string> GenUniqueList(string s) => (s ?? "").Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries).ToList();

    void GenApplyUnique(WGen.WorldGenConfig cfg) => cfg.UniqueMonuments = GenUniqueList(_genValues.TryGetValue("mon.unique", out var v) ? v : GenUniqueDefault);

    // ---------------------------------------------------------------- verification (eval)
    string _multiIslandUniqueResult = "";


    async Task MultiIslandUniqueRun(string mode, int size, int seed, string image, float fade)
    {
        if (_genValues.Count == 0) LoadGenSettings();
        var keep = GenCurrentValues();
        try
        {
            GenSetValues(null);
            _genValues["map.size"] = size.ToString(); _genValues["map.seed"] = seed.ToString();
            _genValues["terrain.edgefade"] = fade.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (mode == "custom") { _genValues["terrain.shallow"] = "true"; _genValues["terrain.covergc"] = "true"; _genValues["terrain.edgefloor"] = "-40"; _genValues["mon.nodouble"] = "true"; _genValues["road.main.width"] = "12"; }
            if (mode == "multi") { _genValues["island.multi"] = "true"; _genValues["gen.ignoreminsize"] = "true"; }
            if ((mode == "heightmap" || mode == "multi") && !string.IsNullOrEmpty(image)) _genValues["hm.path"] = image;
            await RunProcGen();
            _multiIslandUniqueResult = $"done mode={mode} size={size} seed={seed} fade={fade}";
        }
        catch (System.Exception ex) { _multiIslandUniqueResult = "failed " + ex.Message; }
        finally { GenSetValues(keep); }
    }

    string MultiIslandUniqueCheck(string mode, float fade)
    {
        if (_heightRaw == null) return "fail: no map";
        int res = _heightRes; float size = _heightSize, cell = size / (res - 1);
        float H(int i) => YOff + _heightRaw[i] / 32766f * MaxH;
        var sb = new System.Text.StringBuilder();
        bool ok = true;
        float Ring(int k, out float mn, out float mx)
        {
            mn = float.MaxValue; mx = float.MinValue; double sum = 0; int n = 0;
            for (int i = k; i < res - k; i++)
                foreach (int idx in new[] { k * res + i, (res - 1 - k) * res + i, i * res + k, i * res + res - 1 - k })
                { float v = H(idx); mn = System.Math.Min(mn, v); mx = System.Math.Max(mx, v); sum += v; n++; }
            return (float)(sum / n);
        }
        float r0 = Ring(0, out float mn0, out float mx0);
        sb.Append($"res={res} cell={cell:0.00}m ring0 {mn0:0.00}/{mx0:0.00}");
        float margin = fade / cell;
        foreach (int k in new[] { 1, 2, 4, 8, 16, 32, 64, 128 })
        {
            if (k >= res / 2) break;
            float mean = Ring(k, out float mn, out float mx);
            sb.Append($" | k{k} ({k * cell:0}m) {mn:0.00}/{mx:0.00}/{mean:0.00}");
        }
        // steepest inward step in the band vs. the outermost step (a hard drop is a big step at the edge)
        int band = fade > 0 ? System.Math.Max(2, (int)System.Math.Ceiling(margin)) : 8;
        float edgeStep = 0f, bandStep = 0f;
        for (int i = 0; i < res; i++)
            for (int k = 0; k < band && k + 1 < res / 2; k++)
                foreach (var (a, b) in new[] { (k * res + i, (k + 1) * res + i), ((res - 1 - k) * res + i, (res - 2 - k) * res + i), (i * res + k, i * res + k + 1), (i * res + res - 1 - k, i * res + res - 2 - k) })
                {
                    float d = System.Math.Abs(H(a) - H(b));
                    if (k == 0) edgeStep = System.Math.Max(edgeStep, d);
                    bandStep = System.Math.Max(bandStep, d);
                }
        sb.Append($" | step edge={edgeStep:0.00}m band={bandStep:0.00}m ({band} cells)");
        if (fade > 0)
        {
            if (mx0 - mn0 > 0.05f) { ok = false; sb.Append(" FAIL ring0 not level"); }
            if (edgeStep > 0.5f) { ok = false; sb.Append(" FAIL hard drop at the edge"); }
        }
        // listed monuments (Multi Island)
        var list = GenUniqueList(_genValues.TryGetValue("mon.unique", out var lv) ? lv : GenUniqueDefault);
        var counts = new Dictionary<string, int>();
        foreach (var e in PmExistingPrefabs())
        {
            if (e.Category != "Monument") continue;
            string n = System.IO.Path.GetFileNameWithoutExtension(e.Path.Replace('\\', '/')).ToLowerInvariant();
            foreach (var g in list) if (WGen.IslandMap.UniqueMatch(g.ToLowerInvariant(), n)) { counts[g] = counts.GetValueOrDefault(g) + 1; break; }
        }
        sb.Append(" | listed: " + string.Join(",", list.Select(g => $"{g}={counts.GetValueOrDefault(g)}")));
        if (mode == "multi" && counts.Values.Any(c => c > 1)) { ok = false; sb.Append(" FAIL duplicate listed monument"); }
        string r = (ok ? "ok " : "fail ") + sb;
        GD.Print("[islands] " + r);
        return r;
    }

    string MultiIslandUniqueSettings()
    {
        if (_genValues.Count == 0) LoadGenSettings();
        var keep = GenCurrentValues();
        var fails = new List<string>();
        try
        {
            bool shown = GenTabs.Any(t => t.tab == "Multi Island" && t.fields.Any(f => f.Key == "mon.unique"));
            if (!shown) fails.Add("field not in the Multi Island tab");
            GenSetValues(new Dictionary<string, string> { ["map.size"] = "2000", ["island.multi"] = "true" });   // a settings file from before the list
            if (_genValues["mon.unique"] != GenUniqueDefault) fails.Add("old settings did not get the default: " + _genValues["mon.unique"]);
            var cfg = BuildGenConfig(2000, 1);
            string got = string.Join(",", cfg.UniqueMonuments);
            if (got != "compound,bandit_town,harbor,ferry_terminal,apartments_complex") fails.Add("config list " + got);
            GenSetValues(new Dictionary<string, string> { ["mon.unique"] = "" });   // cleared by the user stays cleared
            if (BuildGenConfig(2000, 1).UniqueMonuments.Count != 0) fails.Add("empty list not kept");
            GenSetValues(null);
            float fade = float.Parse(_genValues["terrain.edgefade"], System.Globalization.CultureInfo.InvariantCulture);
            if (fade <= 0) fails.Add("edge fade off by default");
            bool[] match = { WGen.IslandMap.UniqueMatch("harbor", "harbor_1"), WGen.IslandMap.UniqueMatch("harbor", "harbor_2"), !WGen.IslandMap.UniqueMatch("harbor", "harbors"), WGen.IslandMap.UniqueMatch("compound", "compound"), WGen.IslandMap.UniqueMatch("apartments_complex", "apartments_complex_1") };
            if (match.Any(m => !m)) fails.Add("name matching " + string.Join("", match.Select(m => m ? "1" : "0")));
            return (fails.Count == 0 ? "ok" : "fail " + string.Join("; ", fails)) + $" default='{GenUniqueDefault}' edgefade={fade} m";
        }
        finally { GenSetValues(keep); }
    }
}
