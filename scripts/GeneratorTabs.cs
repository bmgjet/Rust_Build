using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// procstep22: own tabs for Cargo, Text, Underground (train tunnels) and Underwater Labs in the generator window.
// Only the tab a field is shown on changes: values are keyed by field key, so saved settings and presets keep working.
public partial class Main
{
    static string GenTab(string tab, string key) =>
        key.StartsWith("cargo.") ? "Cargo"
        : key.StartsWith("ads.") || key == "map.name" ? "Text"
        : key.StartsWith("lab.") || key == "wc.underwaterlabs" ? "Underwater Labs"
        : key == "wc.belowrails" || key.StartsWith("rail.tunnel.") ? "Underground"
        : tab;

    static (string tab, GenField[] fields)[] GenRetab((string tab, GenField[] fields)[] tabs)
    {
        var order = new List<string>(); var d = new Dictionary<string, List<GenField>>();
        void Add(string t) { if (!d.ContainsKey(t)) { d[t] = new List<GenField>(); order.Add(t); } }
        foreach (var (t, _) in tabs)
        {
            if (t == "Cargo & Text") { Add("Cargo"); Add("Text"); continue; }
            Add(t);
            if (t == "Underground") Add("Underwater Labs");
        }
        foreach (var (t, fs) in tabs) foreach (var f in fs) { string to = GenTab(t, f.Key); Add(to); d[to].Add(f); }
        return order.Where(t => d[t].Count > 0).Select(t => (t, d[t].ToArray())).ToArray();
    }
}
