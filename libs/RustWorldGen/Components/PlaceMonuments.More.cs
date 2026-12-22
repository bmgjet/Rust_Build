using System;
using System.Collections.Generic;
using System.Linq;
using RustWorldGen;
using UnityEngine;

// "More fishing villages" / "More stables".
// After the step that places them (Fishing Villages: monument/fishing_village; Main Monuments: monument/small stables_a
// Ranch / stables_b Large Barn), each of the N largest islands (IslandMap, biggest first; the Max islands setting of
// Multi Island caps the list, default 4) is topped up to X of them. Ones the game already put there count. A new one is
// searched only in that island's region (its land and the sea nearest to it), with the game's own placement checks; the
// spacing to the same kind starts at the step's own distance and is relaxed (½, ¼) before giving up. Islands where there
// is no room keep fewer, and the generator log says so ([more]).
public partial class PlaceMonuments
{
    static readonly (string key, string folder, string match, string label)[] MoreKinds =
    {
        ("fishing", "monument/fishing_village", "/fishing_village/", "fishing village"),
        ("stables", "monument/small", "/stables_", "stables"),
    };

    void MorePass(uint seed)
    {
        if (string.IsNullOrWhiteSpace(ResourceFolder)) return;
        var folders = ResourceFolder.Split(',').Select(f => f.Trim()).ToArray();
        foreach (var k in MoreKinds)
        {
            if (!folders.Contains(k.folder) || !Tune.B("mon.more." + k.key)) continue;
            if (IslandMap.Current != null) return;   // a per-island run: the pass works on all islands itself
            int per = Math.Clamp(Tune.I("mon.more." + k.key + ".count"), 0, 4), want = Math.Clamp(Tune.I("mon.more." + k.key + ".islands"), 1, 8);
            if (per <= 0) continue;
            var prefabs = (Prefab.Load<MonumentInfo>("assets/bundled/prefabs/autospawn/" + k.folder + "/") ?? Array.Empty<Prefab<MonumentInfo>>())
                .Where(p => p?.Component != null && p.Object != null && ("/" + p.Name.ToLowerInvariant()).Contains(k.match)).OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
            if (prefabs.Length == 0) { MoreMonumentsLog.Add($"{k.label}: none of its monuments are available (removed in the monument list?)"); continue; }
            var islands = IslandMap.Islands.Take(want).ToList();
            if (islands.Count == 0) { MoreMonumentsLog.Add($"{k.label}: no island found"); continue; }
            if (islands.Count < want) MoreMonumentsLog.Add($"{k.label}: only {islands.Count} island(s) found (asked for {want}; Multi Island's Max islands and Min island area decide which land counts)");
            var added = new List<SpawnInfo>();
            PathFinder pf = null; List<PathFinder.Point> pt = null;
            foreach (var isl in islands)
            {
                int have = 0;
                foreach (var pd in World.Serialization.world.prefabs)
                {
                    string n = StringPool.Get(pd.id);
                    if (n == null || !n.ToLowerInvariant().Contains(k.match)) continue;
                    if (IslandMap.OwnerAt(pd.position.x, pd.position.z) == isl.Index) have++;
                }
                int need = per - have, got = 0;
                for (int t = 0; t < need; t++)
                {
                    bool ok = false;
                    IslandMap.With(isl, () =>
                    {
                        foreach (var (frac, corners) in new[] { (1f, 3), (0.5f, 3), (0.5f, 1), (0.25f, 1) })
                        {
                            float same = Mathf.Max(100f, MinDistanceSameType * frac), diff = Mathf.Max(50f, MinDistanceDifferentType * frac);
                            foreach (var prefab in prefabs.OrderBy(_ => SeedRandom.Value(ref seed)))
                            {
                                if (!TryFindSpawn(prefab, added, ref seed, ref pf, ref pt, same, diff, 1, corners, corners < 3, Math.Max(2000, Tune.I("mon.retryattempts") * 2), out var sp, out _)) continue;
                                if (IslandMap.OwnerAt(sp.position.x, sp.position.z) != isl.Index) continue;
                                added.Add(sp); AddSpawns(new List<SpawnInfo> { sp }, isl); ok = true; return;
                            }
                        }
                    });
                    if (!ok) break;
                    got++;
                }
                MoreMonumentsLog.Add($"{k.label}: island {isl.Index + 1} ({isl.AreaKm2:F1} km²) had {have}, added {got}" + (have + got < per ? $" — no room for {per - have - got} more" : ""));
            }
        }
    }
}

namespace RustWorldGen
{
    /// <summary>What the More fishing villages / More stables pass did in the running generation (the editor shows it).</summary>
    public static class MoreMonumentsLog
    {
        static readonly List<string> lines = new();
        public static List<string> LastLines = new();
        public static void Clear() { lock (lines) lines.Clear(); }
        public static void Add(string s) { lock (lines) lines.Add(s); Debug.Log("[more] " + s); }
        public static void Take() { lock (lines) LastLines = new List<string>(lines); }
    }
}
