extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using RustBuild.MapIO;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Multi Island "Rails on the N largest islands" / "Ring road on the N largest islands" (tunables island.rails /
// island.roads, RustWorldGen GenerateRailRing / GenerateRoadRing / GenerateRailLayout): the drop-down used for small
// whole-number generator settings, and a verifier that generates a multi-island map and counts rail / road segments
// per island.
public partial class Main
{
    /// <summary>Drop-down for a generator tunable with a small fixed whole-number range; null for any other field.</summary>
    Control GenChoiceControl(GenField f, string v)
    {
        if (f.Kind != GenKind.Int || WGen.TuneRegistry.Get(f.Key) is not WGen.TuneDef d || !GenTuneIsChoice(d)) return null;
        var ob = new OptionButton { CustomMinimumSize = new Vector2(150, 0), TooltipText = f.Tip ?? "" };
        int lo = (int)d.HardMin, hi = (int)d.HardMax;
        for (int i = lo; i <= hi; i++) ob.AddItem(i.ToString(), i);
        int cur = int.TryParse(v, out int c) ? System.Math.Clamp(c, lo, hi) : (int)d.Default;
        ob.Selected = cur - lo;
        ob.ItemSelected += idx => { _genValues[f.Key] = (lo + (int)idx).ToString(System.Globalization.CultureInfo.InvariantCulture); SaveGenSettings(); };
        return ob;
    }

    string _multiIslandNetworksResult = "";
    List<WGen.Island> _multiIslandNetworksIslands = new();


    async Task MultiIslandNetworksRun(int size, int seed, string image, int railN, int roadN)
    {
        if (_genValues.Count == 0) LoadGenSettings();
        var keep = GenCurrentValues();
        try
        {
            GenSetValues(null);
            _genValues["map.size"] = size.ToString(); _genValues["map.seed"] = seed.ToString();
            _genValues["island.multi"] = "true"; _genValues["gen.ignoreminsize"] = "true"; _genValues["island.max"] = "8"; _genValues["island.minarea"] = "0.05"; _genValues["hm.max"] = "60";
            _genValues["island.rails"] = railN.ToString(); _genValues["island.roads"] = roadN.ToString();
            if (!string.IsNullOrEmpty(image)) _genValues["hm.path"] = image;
            await RunProcGen();
            _multiIslandNetworksIslands = WGen.WorldGenerator.LastReport?.Islands?.ToList() ?? new List<WGen.Island>();
            _multiIslandNetworksResult = $"done size={size} seed={seed} rails={railN} roads={roadN} islands={_multiIslandNetworksIslands.Count}";
        }
        catch (System.Exception ex) { _multiIslandNetworksResult = "failed " + ex.Message; }
        finally { GenSetValues(keep); }
    }

    string MultiIslandNetworksCheck(int railN, int roadN)
    {
        var islands = _multiIslandNetworksIslands;
        if (_world == null || islands.Count == 0) return "fail: no generated multi-island map";
        int Owner(float x, float z)
        {
            int best = -1; float bd = float.MaxValue;
            foreach (var i in islands)
            {
                bool inRegion = x >= i.RegionMinX && x <= i.RegionMaxX && z >= i.RegionMinZ && z <= i.RegionMaxZ;
                float d = (x - i.CenterX) * (x - i.CenterX) + (z - i.CenterZ) * (z - i.CenterZ) + (inRegion ? 0 : 1e12f);
                if (d < bd) { bd = d; best = i.Index; }
            }
            return best;
        }
        int Major(PathData p) => p.nodes.GroupBy(n => Owner(n.x, n.z)).OrderByDescending(g => g.Count()).First().Key;
        bool Closed(PathData p) => p.nodes.Length >= 8 && new Vector2(p.nodes[0].x - p.nodes[^1].x, p.nodes[0].z - p.nodes[^1].z).Length() < 30f;
        int n = islands.Count;
        var rails = new int[n]; var ringRails = new int[n]; var roads = new int[n]; var ringRoads = new int[n];
        var railPaths = _world.paths.Where(p => p.nodes != null && p.nodes.Length >= 2 && p.name.StartsWith("Rail")).ToList();
        foreach (var p in _world.paths)
        {
            if (p.nodes == null || p.nodes.Length < 2) continue;
            int k = Major(p); if (k < 0) continue;
            if (p.name.StartsWith("Rail")) { rails[k]++; if (Closed(p)) ringRails[k]++; }
            else if (p.name.StartsWith("Road")) { roads[k]++; if (Closed(p) && p.hierarchy == 0) ringRoads[k]++; }
        }
        // dangling rail ends: an open rail end must meet another rail (junction) or a monument's own track
        var monPos = PmExistingPrefabs().Where(e => e.Category == "Monument").Select(e => new Vector2(e.Position.X, e.Position.Z)).ToList();
        int dangling = 0;
        foreach (var p in railPaths)
        {
            if (Closed(p)) continue;
            foreach (var e in new[] { p.nodes[0], p.nodes[^1] })
            {
                var ep = new Vector2(e.x, e.z);
                bool onRail = railPaths.Any(o => o != p && o.nodes.Any(q => new Vector2(q.x - e.x, q.z - e.z).Length() < 15f));
                bool atMon = monPos.Any(m => m.DistanceTo(ep) < 250f);
                if (!onRail && !atMon) dangling++;
            }
        }
        var fails = new List<string>();
        for (int k = 0; k < n; k++)
        {
            if (k >= railN && rails[k] > 0) fails.Add($"#{k} has {rails[k]} rail segment(s)");
            if (k >= roadN && ringRoads[k] > 0) fails.Add($"#{k} has a ring road");
            if (k < railN && ringRails[k] == 0) fails.Add($"#{k} has no ring rail");
            if (k < roadN && ringRoads[k] == 0) fails.Add($"#{k} has no ring road");
        }
        if (dangling > 0) fails.Add($"{dangling} dangling rail end(s)");
        if (n < System.Math.Max(railN, roadN) + 1) fails.Add($"only {n} island(s) — need more than N to test skipping");
        string per = string.Join(" ", Enumerable.Range(0, n).Select(k => $"[#{k} {islands[k].AreaKm2:F2}km² rails={rails[k]} ringRail={ringRails[k]} roads={roads[k]} ringRoad={ringRoads[k]}]"));
        string r = (fails.Count == 0 ? "ok" : "fail " + string.Join("; ", fails)) + $" railN={railN} roadN={roadN} islands={n} {per} danglingRailEnds={dangling}";
        GD.Print("[islandnet] " + r);
        return r;
    }

    string MultiIslandNetworksUi()
    {
        var fails = new List<string>();
        foreach (var key in new[] { "island.rails", "island.roads" })
        {
            var f = GenTabs.Where(t => t.tab == "Multi Island").SelectMany(t => t.fields).FirstOrDefault(g => g.Key == key);
            if (f == null) { fails.Add(key + " not in the Multi Island tab"); continue; }
            if (f.Def != "2") fails.Add($"{key} default {f.Def}");
            if (GenChoiceControl(f, "3") is not OptionButton ob) { fails.Add(key + " not a drop-down"); continue; }
            string items = string.Join(",", Enumerable.Range(0, ob.ItemCount).Select(ob.GetItemText));
            if (items != "1,2,3,4" || ob.GetItemText(ob.Selected) != "3") fails.Add($"{key} items {items} selected {ob.GetItemText(ob.Selected)}");
            ob.Free();
            var jf = JobGenSettings().FirstOrDefault(j => j.Key == key);
            if (jf == null || jf.Unbounded || jf.Min != 1 || jf.Max != 4) fails.Add(key + " job field missing or not limited to 1–4");
        }
        if (GenChoiceControl(GenTabs.SelectMany(t => t.fields).First(g => g.Key == "island.max"), "4") != null) fails.Add("island.max became a drop-down");
        return fails.Count == 0 ? "ok drop-downs 1–4 (default 2) for island.rails / island.roads, job fields present" : "fail " + string.Join("; ", fails);
    }
}
