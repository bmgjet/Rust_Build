extern alias wg;
using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Small procedural maps: Rust's native height generator keeps a fixed-width ocean margin (~400 m), so at 1000–1250 m many
// seeds give (almost) no land — the real server makes exactly the same map (checked against RustDedicated: 1000/1234 and
// 1000/777 are 0.1 % land, 79 / 53 prefabs, no paths, like ours). "Find seed with land" (Map tab) tries random seeds on the
// height map alone (~30 ms each) until one reaches the wanted land share; the result is still a vanilla seed a server
// reproduces. Generated maps with < 2 % land say so in the status line.
public partial class Main
{
    static IEnumerable<(string tab, GenField[] fields)> GenLandTabs()
    {
        yield return ("Map", new[]
        {
            new GenField("map.minland", "Find seed: minimum land % (height map)", GenKind.Float, "10", 0, 70, 0.5,
                Tip: "Used by 'Find seed with land'. Typical land share of the plain height map: 1000 m ≈ 5 % (one seed in five has none), 1500 m ≈ 19 %, 2000 m ≈ 30 %, 3000 m ≈ 46 %, 4500 m ≈ 59 %. Above ~20 % at 1000 m is rare."),
        });
    }

    bool _genFindingSeed;
    string _genLandSeedResult = "";

    void GenLandSeedRow(GridContainer grid)
    {
        var b = new Button { Text = "Find seed with land", TooltipText = "Try random seeds (height map only, fast) until one has at least the minimum land % above at this map size. Small maps (1000–1250) often come out as open ocean in Rust — the game generates the same." };
        b.Pressed += () => _ = GenFindLandSeed();
        grid.AddChild(new Control()); grid.AddChild(b);
    }

    uint GenMapSize() => uint.TryParse(_genValues.GetValueOrDefault("map.size"), out var sz) ? System.Math.Clamp(sz, 1000u, 6000u) : 3000u;

    async Task<string> GenFindLandSeed()
    {
        if (_genFindingSeed || _genRunning) return "busy";
        string native = GenNativeDll(_serverRoot, ClientRoot);
        if (native == null) { GenStatus(RustNativeHint + "."); return _genLandSeedResult = "no RustNative"; }
        if (_genValues.Count == 0) LoadGenSettings();
        uint size = GenMapSize();
        float min = GenF("map.minland", 10f) / 100f;
        var cfg = BuildGenConfig(size, 1);
        _genFindingSeed = true;
        GenStatus($"Looking for a seed with at least {min * 100:0.#} % land at {size} m…");
        try
        {
            var r = await Task.Run(() => { WGen.RustNativeLoader.DllPath = native; return WGen.WorldGenerator.FindLandSeed(cfg, min, 2000, new System.Random(), null); });
            _genValues["map.seed"] = r.seed.ToString();
            SaveGenSettings(); RebuildGenPanel();
            _genLandSeedResult = $"seed={r.seed} land={r.land * 100:0.0} tries={r.tries} ok={r.land >= min}";
            GenStatus(r.land >= min ? $"Seed {r.seed}: {r.land * 100:0.0} % land on the height map ({r.tries} seeds tried). Press Generate New Map."
                : $"No seed reached {min * 100:0.#} % land in {r.tries} tries; best is seed {r.seed} with {r.land * 100:0.0} % (now set). Lower the minimum or use a bigger map.");
        }
        catch (System.Exception ex) { GenStatus("Seed search failed: " + ex.Message); _genLandSeedResult = "failed " + ex.Message; }
        finally { _genFindingSeed = false; }
        return _genLandSeedResult;
    }

    static float GenLandShare(MapIO.WorldData data)
    {
        byte[] h = data?.maps?.FirstOrDefault(m => m.name == "height")?.data;
        if (h == null || h.Length < 2) return -1f;
        int n = h.Length / 2, land = 0;
        for (int i = 0; i < n; i++) if (System.BitConverter.ToInt16(h, i * 2) * 3.051944E-05f > 0.5f) land++;
        return (float)land / n;
    }

    string _genLandWarn = "";
    string GenLandNote(MapIO.WorldData data)
    {
        float f = GenLandShare(data);
        _genLandWarn = f < 0f || f >= 0.02f ? "" : $" Only {f * 100:0.0} % land: Rust makes this size and seed (almost) all ocean too — use 'Find seed with land' on the Map tab.";
        return _genLandWarn;
    }

    // after the map is loaded (the Generate window is closed by then): the warning on the main status bar
    void GenShowLandWarn() { if (_genLandWarn.Length > 0 && _status != null) _status.Text = _genLandWarn.Trim(); }

}
