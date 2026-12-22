using System;
using System.Collections.Generic;
using System.Linq;
using RustWorldGen;
using UnityEngine;

// proc26 "every monument" (Tune mon.every): after a PlaceMonuments step, every monument type of its folders that is not
// on the map yet (type = file name without a trailing _1 / _a variant) is placed anyway, ignoring the minimum world size:
//   1. relaxed: the game's own spot search with no spacing rule beyond 50 m, any tier, one free corner;
//   2. forced: the least-bad spot of 4000 candidates (spread of the ground under the footprint, water, rivers, lakes,
//      roads, rails, other monuments and keep-out areas), flattened to a plateau (median ground, ≥ 4 m above the sea)
//      that blends into the land with a smoothstep falloff no steeper than mon.every.maxslope; rock texture on the now
//      gentle ground becomes the biome's ground texture. Coastal monuments (water checks) only take spots whose water
//      checks pass and only their land is flattened. The monument's own terrain stamps then do the rest.
// Not forced: biome features (caves, swamps, ice lakes, jungle ruins) and underwater labs.
public partial class PlaceMonuments
{
    static readonly string[] EveryNotForced = { "monument/cave", "monument/swamp", "monument/ice_lakes", "monument/jungle_ruins", "monument/underwater_lab" };

    public static string EveryType(string path)
    {
        string n = System.IO.Path.GetFileNameWithoutExtension(path ?? "").ToLowerInvariant();
        int u = n.LastIndexOf('_');
        if (u > 0 && u < n.Length - 1)
        {
            string tail = n.Substring(u + 1);
            if (tail.All(char.IsDigit) || (tail.Length == 1 && char.IsLetter(tail[0]))) n = n.Substring(0, u);
        }
        return n;
    }

    void EveryPass(uint seed)
    {
        if (!Tune.B("mon.every") || string.IsNullOrWhiteSpace(ResourceFolder)) return;
        var folders = ResourceFolder.Split(',').Select(f => f.Trim()).Where(f => f.StartsWith("monument/") && !EveryNotForced.Any(x => f.StartsWith(x))).ToArray();
        if (folders.Length == 0) return;
        var prefabs = new List<Prefab<MonumentInfo>>();
        foreach (var f in folders)
        {
            var arr = Prefab.Load<MonumentInfo>("assets/bundled/prefabs/autospawn/" + f + "/");   // black / whitelist apply
            if (arr != null) prefabs.AddRange(arr.Where(p => p?.Component != null && p.Object != null));
        }
        if (prefabs.Count == 0) return;
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pd in World.Serialization.world.prefabs) { string n = StringPool.Get(pd.id); if (n != null && n.Contains("/monument/")) placed.Add(EveryType(n)); }
        if (TerrainMeta.Path != null) foreach (var m in TerrainMeta.Path.Monuments) if (m != null) placed.Add(EveryType(m.gameObject?.name));
        var byType = prefabs.GroupBy(p => EveryType(p.Name)).Where(g => !placed.Contains(g.Key)).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        if (byType.Count == 0) return;
        Debug.Log($"[every] {Description}: missing {byType.Count} type(s): {string.Join(", ", byType.Select(g => g.Key))}");
        PathFinder pf = null; List<PathFinder.Point> pt = null;
        foreach (var g in byType)
        {
            var list = g.OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
            var prefab = list[(int)(SeedRandom.Value(ref seed) * list.Length) % list.Length];
            string name = System.IO.Path.GetFileNameWithoutExtension(prefab.Name);
            var none = new List<SpawnInfo>();
            if (TryFindSpawn(prefab, none, ref seed, ref pf, ref pt, 0f, 50f, 1, 1, true, Math.Max(2000, Tune.I("mon.retryattempts") * 2), out var sp, out _)
                && !EveryOnRiver(prefab, sp.position, sp.rotation, sp.scale, EveryRiverMargin))   // never on a river: else the forced search below
            {
                AddSpawns(new List<SpawnInfo> { sp }, null);
                EveryMonumentLog.Add($"{name}: placed in a free spot (spacing relaxed)");
                continue;
            }
            if (!Tune.B("mon.every.flatten")) { EveryMonumentLog.Add($"{name}: left out (no room, flattening is off)"); continue; }
            if (EveryForce(prefab, ref seed, out string why)) continue;
            EveryMonumentLog.Add($"{name}: left out ({why})");
        }
    }

    bool EveryForce(Prefab<MonumentInfo> prefab, ref uint seed, out string why)
    {
        why = null;
        var hm = TerrainMeta.HeightMap; var topo = TerrainMeta.TopologyMap;
        if (hm == null) { why = "no height map"; return false; }
        var lib = prefab.Attribute ?? PrefabAttribute.server;
        bool waterChecks = lib.FindAll<WaterCheck>(prefab.ID).Length > 0;
        string pn = prefab.Name.ToLowerInvariant();
        bool coastal = waterChecks || prefab.Object.GetComponentsInChildren<TerrainPathConnect>(true).Any(c => c.Type == InfrastructureType.Boat)
                       || pn.Contains("/harbor/") || pn.Contains("/fishing_village/") || pn.Contains("/lighthouse/") || pn.Contains("ferry_terminal");
        Bounds b = prefab.Component.Bounds;
        Vector3 ext = b.extents, ctr = b.center;
        if (ext.x < 5f || ext.z < 5f) { ext.x = Mathf.Max(ext.x, 20f); ext.z = Mathf.Max(ext.z, 20f); }
        Vector3 scale = prefab.Object.transform.localScale;
        Quaternion baseRot = prefab.Object.transform.localRotation;
        Vector3 P0 = TerrainMeta.Position, S = TerrainMeta.Size;
        float edge = Mathf.Max(ext.x, ext.z) + 40f;
        if (S.x < edge * 2f + 10f) edge = S.x * 0.5f - 5f;
        const int Bad = TerrainTopology.RIVER | TerrainTopology.RIVERSIDE | TerrainTopology.LAKE | TerrainTopology.LAKESIDE;
        const int Path = TerrainTopology.ROAD | TerrainTopology.RAIL;
        // the best few spots (at least 80 m apart), cheapest first; the first one gentle enough is flattened
        var cands = new List<(float cost, Vector3 pos, Quaternion rot, float target, float delta)>();
        float best = float.MaxValue;
        for (int t = 0; t < 8000 && !(t == 4000 && best < float.MaxValue); t++)   // the first 4000 tries keep to land; only if none fits, the next 4000 may build out into shallow water
        {
            float x = SeedRandom.Range(ref seed, P0.x + edge, P0.x + S.x - edge), z = SeedRandom.Range(ref seed, P0.z + edge, P0.z + S.z - edge);
            float yaw = (int)(SeedRandom.Value(ref seed) * 4f) * 90f + SeedRandom.Range(ref seed, -10f, 10f);
            var rot = Quaternion.Euler(0f, yaw, 0f) * baseRot;
            var pos = new Vector3(x, 0f, z);
            var obb = new OBB(pos, scale, rot, new Bounds(ctr, ext * 2f));
            float dmin = float.MaxValue;
            if (TerrainMeta.Path != null) foreach (var m in TerrainMeta.Path.Monuments) if (m != null) dmin = Mathf.Min(dmin, m.SqrDistance(obb));
            dmin = Mathf.Sqrt(dmin);
            if (dmin < 30f || KeepOut.Blocks(prefab, pos, rot, scale) || EveryOnRiver(pos, rot, scale, ctr, ext, EveryRiverMargin) || RailExits.Blocks(prefab, pos, rot, scale) != null) continue;   // nor in front of a monument's rail exit (RailExits.cs)
            // 9 × 9 samples over the footprint + 15 m
            var hs = new List<float>(81); int water = 0, bad = 0, path = 0, n = 0; bool wet = false;
            for (int i = 0; i < 9; i++)
                for (int j = 0; j < 9; j++)
                {
                    var l = new Vector3(ctr.x + (j / 8f * 2f - 1f) * (ext.x + 15f), 0f, ctr.z + (i / 8f * 2f - 1f) * (ext.z + 15f));
                    var w = pos + rot * Vector3.Scale(scale, l);
                    float nx = TerrainMeta.NormalizeX(w.x), nz = TerrainMeta.NormalizeZ(w.z);
                    if (nx < 0f || nz < 0f || nx > 1f || nz > 1f) { water++; n++; continue; }
                    float h = hm.GetHeight(nx, nz);
                    n++;
                    if (h < 1f) water++; else hs.Add(h);
                    if (topo != null)
                    {
                        int tp = topo.GetTopology(nx, nz);
                        if ((tp & Bad) != 0) bad++; if ((tp & Path) != 0) path++;
                        if ((tp & (TerrainTopology.RIVER | TerrainTopology.LAKE)) != 0 && Mathf.Abs(i - 4) < 4 && Mathf.Abs(j - 4) < 4) wet = true;   // river / lake bed under the footprint itself
                    }
                }
            if (wet || hs.Count < 5 || (!coastal && t < 4000 && water > n / 4)) continue;
            if (coastal) { pos.y = 0f; if (waterChecks ? !prefab.ApplyWaterChecks(pos, rot, scale) || water == 0 : water < n / 5 || water > n * 3 / 4) continue; }   // on the shore: part land, part sea
            hs.Sort();
            float med = hs[hs.Count / 2], target = coastal ? 4f : Mathf.Max(med, 4f);   // coastal: a low shore plateau next to the water
            float delta = Mathf.Max(Mathf.Abs(hs[0] - target), Mathf.Abs(hs[^1] - target));
            float mean = hs.Average(), sd = Mathf.Sqrt(hs.Average(v => (v - mean) * (v - mean)));
            float cost = delta + 3f * sd + (coastal ? 0f : 1500f * water / n) + 300f * bad / n + 150f * path / n;
            // the blended edge must not reach other monuments (it would bury or lift them) nor keep-out areas (road tunnel portals)
            float Fc = Mathf.Clamp(1.5f * delta / Mathf.Tan(Mathf.Clamp(Tune.F("mon.every.maxslope"), 5f, 40f) * Mathf.Deg2Rad), 25f, 400f);
            var cw = pos + rot * Vector3.Scale(scale, ctr);
            if (KeepOut.Any && KeepOut.HitCircle(cw.x, cw.z, new Vector2(ext.x * Mathf.Abs(scale.x), ext.z * Mathf.Abs(scale.z)).magnitude + Fc) >= 0) continue;
            // gen39: never next to a canyon: its terrain stamps reach ~450 m from its origin (deep walls, cliffs and rocks on them)
            if (TerrainMeta.Path != null && TerrainMeta.Path.Monuments.Any(m => m != null && (m.gameObject?.name ?? "").IndexOf("canyon", StringComparison.OrdinalIgnoreCase) >= 0
                && new Vector2(m.transform.position.x - cw.x, m.transform.position.z - cw.z).magnitude < 450f + new Vector2(ext.x * Mathf.Abs(scale.x), ext.z * Mathf.Abs(scale.z)).magnitude + Fc)) continue;
            if (dmin < Fc + 10f) cost += 1000f + (Fc + 10f - dmin) * 20f;
            best = Mathf.Min(best, cost);
            int near = cands.FindIndex(c => (c.pos - pos).sqrMagnitude < 80f * 80f);
            if (near >= 0) { if (cands[near].cost <= cost) continue; cands.RemoveAt(near); }
            if (cands.Count >= 48 && cost >= cands[^1].cost) continue;
            int at = cands.FindIndex(c => c.cost > cost); cands.Insert(at < 0 ? cands.Count : at, (cost, pos, rot, target, delta));
            if (cands.Count > 48) cands.RemoveAt(cands.Count - 1);
        }
        if (cands.Count == 0) { why = coastal ? "no coast with the water it needs (away from rivers)" : "no land big enough away from rivers"; return false; }
        float maxSlope = Mathf.Clamp(Tune.F("mon.every.maxslope"), 5f, 40f);
        float hx = ext.x * Mathf.Abs(scale.x) + 5f, hz = ext.z * Mathf.Abs(scale.z) + 5f;   // the monument's footprint + a small margin
        float tanS = Mathf.Tan(maxSlope * Mathf.Deg2Rad);
        bool heavy = Tune.B("mon.every.heavy");
        var isl = new EveryIslandMap();
        Vector3 bp = default; Quaternion br = default; float bTarget = 0, bDelta = 0, F = 0, changed = 0, share = 0; bool found = false;
        string worst = null; float worstShare = float.MaxValue;
        foreach (var c in cands)
        {
            float f = EveryBlendWidth(c.pos, c.rot, ctr, hx, hz, c.delta, c.target, coastal, tanS, out float d2);
            var (ch, sh) = EveryImpact(c.pos, c.rot, ctr, hx, hz, f, c.target, coastal, isl);
            if (!heavy)
            {
                string bad = Mathf.Max(c.delta, d2) > EveryMaxDelta ? $"the ground would move by {Mathf.Max(c.delta, d2):0} m" : f > EveryMaxBlend ? $"its edge would blend over {f:0} m" : sh > EveryMaxShare ? $"{sh * 100f:0}% of its island would be reshaped" : null;
                if (bad != null) { if (sh < worstShare) { worstShare = sh; worst = bad; } continue; }
            }
            bp = c.pos; br = c.rot; bTarget = c.target; bDelta = c.delta; F = f; changed = ch; share = sh; found = true;
            break;
        }
        if (!found) { why = $"no gentle enough spot: at the best one {worst}; tick \"allow heavy flattening\" to force it"; return false; }
        var keep = new List<MonumentInfo>();
        var big = new OBB(bp, scale, br, new Bounds(ctr, new Vector3(hx + F, 50f, hz + F) * 2f));
        if (TerrainMeta.Path != null) foreach (var m in TerrainMeta.Path.Monuments) if (m != null && m.SqrDistance(big) < 1f) keep.Add(m);
        var (b95, bMax) = EverySlopes(bp, br, ctr, hx, hz, F, keep);
        EveryFlatten(bp, br, ctr, hx, hz, F, bTarget, coastal, keep);
        var (a95, aMax) = EverySlopes(bp, br, ctr, hx, hz, F, keep);
        var p = new Vector3(bp.x, bTarget, bp.z);
        var anchored = p;
        if (prefab.ApplyTerrainAnchors(ref anchored, br, scale, null)) p = anchored;
        AddSpawns(new List<SpawnInfo> { new SpawnInfo { prefab = prefab, position = p, rotation = br, scale = scale } }, null);
        string name = System.IO.Path.GetFileNameWithoutExtension(prefab.Name);
        EveryMonumentLog.AddFlat(new EveryMonumentLog.Flat { Name = name, X = bp.x + (br * ctr).x, Z = bp.z + (br * ctr).z, Yaw = br.eulerAngles.y, HalfX = hx, HalfZ = hz, Falloff = F, Target = bTarget, Coastal = coastal, SlopeBefore95 = b95, SlopeBeforeMax = bMax, SlopeAfter95 = a95, SlopeAfterMax = aMax, Delta = bDelta, Changed = changed, IslandShare = share });
        EveryMonumentLog.Add($"{name}: FLATTENED a {hx * 2f:0} × {hz * 2f:0} m plateau at {bTarget:0.#} m (ground changed by up to {bDelta:0.#} m, edge blended over {F:0} m, blend slope p95 {a95:0.#}° max {aMax:0.#}°, ground there before p95 {b95:0.#}° max {bMax:0.#}°, {changed / 10000f:0.#} ha reshaped = {share * 100f:0}% of its island) at ({bp.x:0}, {bp.z:0})");
        return true;
    }

    // monuments never sit on rivers: the footprint + this margin (m) stays clear of every river path (at its widest)
    const float EveryRiverMargin = 20f;

    static bool EveryOnRiver(Prefab<MonumentInfo> prefab, Vector3 pos, Quaternion rot, Vector3 scale, float margin)
    {
        Bounds b = prefab.Component.Bounds; Vector3 ext = b.extents;
        if (ext.x < 5f || ext.z < 5f) { ext.x = Mathf.Max(ext.x, 20f); ext.z = Mathf.Max(ext.z, 20f); }
        return EveryOnRiver(pos, rot, scale, b.center, ext, margin);
    }

    // true when a river path comes within `margin` m of the rotated footprint (bounds centre ctr, half size ext, 2D)
    static bool EveryOnRiver(Vector3 pos, Quaternion rot, Vector3 scale, Vector3 ctr, Vector3 ext, float margin)
    {
        var rivers = TerrainMeta.Path?.Rivers;
        if (rivers == null || rivers.Count == 0) return false;
        Vector3 c = pos + rot * Vector3.Scale(scale, ctr); c.y = 0f;
        var inv = Quaternion.Inverse(rot);
        float hx = ext.x * Mathf.Abs(scale.x), hz = ext.z * Mathf.Abs(scale.z), round = Mathf.Sqrt(hx * hx + hz * hz);
        foreach (var r in rivers)
        {
            var pts = r?.Path?.Points;
            if (pts == null || pts.Length == 0) continue;
            float rad = r.Width * 0.5f * PathList.EndWidthScale + margin;   // rivers widen to EndWidthScale × towards the mouth
            float reach = round + rad;
            for (int k = 0; k < pts.Length; k++)
            {
                Vector3 a = pts[k], e = k + 1 < pts.Length ? pts[k + 1] : pts[k];
                float len = new Vector2(e.x - a.x, e.z - a.z).magnitude;
                int steps = Mathf.Max(1, Mathf.CeilToInt(len / 4f));
                for (int s = 0; s < steps; s++)
                {
                    Vector3 p = Vector3.Lerp(a, e, s / (float)steps);
                    float ox = p.x - c.x, oz = p.z - c.z;
                    if (ox * ox + oz * oz > reach * reach) continue;
                    var l = inv * new Vector3(ox, 0f, oz);
                    float dx = Mathf.Max(Mathf.Abs(l.x) - hx, 0f), dz = Mathf.Max(Mathf.Abs(l.z) - hz, 0f);
                    if (dx * dx + dz * dz < rad * rad) return true;
                }
            }
        }
        return false;
    }

    // without "allow heavy flattening": the most a forced monument may change
    const float EveryMaxDelta = 15f, EveryMaxBlend = 90f, EveryMaxShare = 0.2f;

    // blend width: smoothstep falloff no steeper than the max slope; the ground out in the blend counts too, so it widens
    // until the blend is gentle enough (d2 = largest height difference met out there)
    static float EveryBlendWidth(Vector3 bp, Quaternion br, Vector3 ctr, float hx, float hz, float bDelta, float bTarget, bool coastal, float tanS, out float d2)
    {
        var hm = TerrainMeta.HeightMap;
        float F = Mathf.Clamp(1.5f * bDelta / tanS, 25f, 400f);
        d2 = 0f;
        for (int it = 0; it < 4; it++)
        {
            float d = 0f;
            foreach (var (wx, wz, _) in EveryRing(bp, br, ctr, hx, hz, F, F * 0.5f, F)) { float nx = TerrainMeta.NormalizeX(wx), nz = TerrainMeta.NormalizeZ(wz); if (nx < 0f || nz < 0f || nx > 1f || nz > 1f) continue; float h = hm.GetHeight(nx, nz); if (coastal && h < 0.5f) continue; d = Mathf.Max(d, Mathf.Abs(h - bTarget)); }
            d2 = Mathf.Max(d2, d);
            float F2 = Mathf.Clamp(1.5f * Mathf.Max(bDelta, d) / tanS, 25f, 400f);
            if (F2 <= F + 1f) break;
            F = F2;
        }
        return F;
    }

    // land of each island on an 8 m grid (height > 0.5 m, 4-connected): label per cell + area per label (m²)
    sealed class EveryIslandMap
    {
        public readonly int N; public readonly float Cell; public readonly int[] Label; public readonly List<float> Area = new();
        public EveryIslandMap()
        {
            var hm = TerrainMeta.HeightMap; float size = TerrainMeta.Size.x;
            N = Mathf.Clamp((int)(size / 8f), 16, 1024); Cell = size / N;
            Label = new int[N * N];
            for (int i = 0; i < Label.Length; i++) Label[i] = hm.GetHeight((i % N + 0.5f) / N, (i / N + 0.5f) / N) > 0.5f ? 0 : -1;
            var q = new Queue<int>();
            for (int s = 0; s < Label.Length; s++)
            {
                if (Label[s] != 0) continue;
                int id = Area.Count + 1, n = 0; Label[s] = id; q.Enqueue(s);
                while (q.Count > 0)
                {
                    int i = q.Dequeue(); n++; int x = i % N, z = i / N;
                    if (x > 0 && Label[i - 1] == 0) { Label[i - 1] = id; q.Enqueue(i - 1); }
                    if (x < N - 1 && Label[i + 1] == 0) { Label[i + 1] = id; q.Enqueue(i + 1); }
                    if (z > 0 && Label[i - N] == 0) { Label[i - N] = id; q.Enqueue(i - N); }
                    if (z < N - 1 && Label[i + N] == 0) { Label[i + N] = id; q.Enqueue(i + N); }
                }
                Area.Add(n * Cell * Cell);
            }
        }
        public int At(float wx, float wz)
        {
            int x = (int)(TerrainMeta.NormalizeX(wx) * N), z = (int)(TerrainMeta.NormalizeZ(wz) * N);
            return x < 0 || z < 0 || x >= N || z >= N ? -1 : Label[z * N + x];
        }
    }

    // ground the flattening would move by more than 1 m (m²) and the share of the island it mostly lies on
    static (float changed, float share) EveryImpact(Vector3 pos, Quaternion rot, Vector3 ctr, float hx, float hz, float F, float target, bool coastal, EveryIslandMap isl)
    {
        var hm = TerrainMeta.HeightMap;
        Vector3 c = pos + rot * ctr; var inv = Quaternion.Inverse(rot);
        Vector3 S = TerrainMeta.Size;
        float reach = Mathf.Sqrt(hx * hx + hz * hz) + F, step = Mathf.Max(2f, S.x / (hm.res - 1));
        var per = new Dictionary<int, float>(); float changed = 0f;
        for (float wz = c.z - reach; wz <= c.z + reach; wz += step)
            for (float wx = c.x - reach; wx <= c.x + reach; wx += step)
            {
                var l = inv * new Vector3(wx - c.x, 0f, wz - c.z);
                float dx = Mathf.Max(Mathf.Abs(l.x) - hx, 0f), dz = Mathf.Max(Mathf.Abs(l.z) - hz, 0f), d = Mathf.Sqrt(dx * dx + dz * dz);
                if (d >= F) continue;
                float nx = TerrainMeta.NormalizeX(wx), nz = TerrainMeta.NormalizeZ(wz);
                if (nx < 0f || nz < 0f || nx > 1f || nz > 1f) continue;
                float h = hm.GetHeight(nx, nz);
                if (coastal && h < 0.5f) continue;
                float t = 1f - d / F, w = t * t * (3f - 2f * t);
                if (Mathf.Abs(target - h) * w <= 1f) continue;
                changed += step * step;
                int id = isl.At(wx, wz);
                if (id > 0) per[id] = per.GetValueOrDefault(id) + step * step;
            }
        if (per.Count == 0) return (changed, 0f);
        var top = per.OrderByDescending(kv => kv.Value).First();
        return (changed, changed / Mathf.Max(1f, isl.Area[top.Key - 1]));
    }

    // points around the plateau (rotated rectangle half hx × hz around the bounds centre) between d0 and d1 metres out, every 6 m
    static IEnumerable<(float x, float z, float d)> EveryRing(Vector3 pos, Quaternion rot, Vector3 ctr, float hx, float hz, float F, float d0, float d1)
    {
        Vector3 c = pos + rot * ctr;
        for (float d = d0; d <= d1 + 0.01f; d += Mathf.Max(4f, (d1 - d0) / 8f))
            for (int side = 0; side < 4; side++)
            {
                float len = side < 2 ? hx : hz;
                for (float u = -len; u <= len; u += 6f)
                {
                    var l = side == 0 ? new Vector3(u, 0, -(hz + d)) : side == 1 ? new Vector3(u, 0, hz + d) : side == 2 ? new Vector3(-(hx + d), 0, u) : new Vector3(hx + d, 0, u);
                    var w = c + rot * l;
                    yield return (w.x, w.z, d);
                }
            }
    }

    // slope (°, 4 m differences) in the blend ring: p95 and max over land points
    static (float p95, float max) EverySlopes(Vector3 pos, Quaternion rot, Vector3 ctr, float hx, float hz, float F, List<MonumentInfo> keep)
    {
        var hm = TerrainMeta.HeightMap; var sl = new List<float>();
        foreach (var (wx, wz, _) in EveryRing(pos, rot, ctr, hx, hz, F, 4f, F - 2f))
        {
            float nx = TerrainMeta.NormalizeX(wx), nz = TerrainMeta.NormalizeZ(wz), ex = 4f / TerrainMeta.Size.x;
            if (nx < ex || nz < ex || nx > 1f - ex || nz > 1f - ex) continue;
            float h = hm.GetHeight(nx, nz);
            if (h < 0.5f) continue;
            var q = new Vector3(wx, h, wz); bool near = false;
            foreach (var m in keep) if (m.Distance(q) < 16f) { near = true; break; }   // where it meets another monument's protected ground
            if (near) continue;
            float gx = (hm.GetHeight(nx + ex, nz) - hm.GetHeight(nx - ex, nz)) / 8f, gz = (hm.GetHeight(nx, nz + ex) - hm.GetHeight(nx, nz - ex)) / 8f;
            sl.Add(Mathf.Atan(Mathf.Sqrt(gx * gx + gz * gz)) * Mathf.Rad2Deg);
        }
        if (sl.Count == 0) return (0f, 0f);
        sl.Sort();
        return (sl[(int)(sl.Count * 0.95f)], sl[^1]);
    }

    // smoothstep plateau (rotated rectangle half hx × hz around the bounds centre) + rock → ground texture on the blend
    static void EveryFlatten(Vector3 pos, Quaternion rot, Vector3 ctr, float hx, float hz, float F, float target, bool coastal, List<MonumentInfo> keep)
    {
        var hm = TerrainMeta.HeightMap; var sm = TerrainMeta.SplatMap; var bm = TerrainMeta.BiomeMap; var topo = TerrainMeta.TopologyMap;
        Vector3 c = pos + rot * ctr; c.y = 0f;
        var inv = Quaternion.Inverse(rot);
        float reach = Mathf.Sqrt(hx * hx + hz * hz) + F;
        Vector3 P0 = TerrainMeta.Position, S = TerrainMeta.Size;
        float W(float wx, float wz)
        {
            var l = inv * new Vector3(wx - c.x, 0f, wz - c.z);
            float dx = Mathf.Max(Mathf.Abs(l.x) - hx, 0f), dz = Mathf.Max(Mathf.Abs(l.z) - hz, 0f);
            float d = Mathf.Sqrt(dx * dx + dz * dz);
            if (d >= F) return 0f;
            float t = 1f - d / F;
            return t * t * (3f - 2f * t);
        }
        int res = hm.res;
        int x0 = Mathf.Max(0, (int)((c.x - reach - P0.x) / S.x * (res - 1))), x1 = Mathf.Min(res - 1, (int)((c.x + reach - P0.x) / S.x * (res - 1)) + 1);
        int z0 = Mathf.Max(0, (int)((c.z - reach - P0.z) / S.z * (res - 1))), z1 = Mathf.Min(res - 1, (int)((c.z + reach - P0.z) / S.z * (res - 1)) + 1);
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                float wx = P0.x + x / (float)(res - 1) * S.x, wz = P0.z + z / (float)(res - 1) * S.z;
                float w = W(wx, wz);
                if (w <= 0f) continue;
                float h = hm.GetHeight(x, z);
                if (coastal && h < 0.5f) continue;   // the sea stays; the monument's stamp shapes its own harbour
                if (topo != null && (topo.GetTopology(x / (float)(res - 1), z / (float)(res - 1)) & (TerrainTopology.RIVER | TerrainTopology.LAKE)) != 0) continue;   // river / lake beds in the blend keep their ground
                if (keep.Count > 0) { var q = new Vector3(wx, h, wz); bool near = false; foreach (var m in keep) if (m.Distance(q) < 10f) { near = true; break; } if (near) continue; }   // other monuments keep their ground
                hm.SetHeight(x, z, Mathf.Clamp01(TerrainMeta.NormalizeY(h + (target - h) * w)));   // SetHeight takes 0–1
            }
        if (sm == null) return;
        int sres = sm.res;
        int sx0 = Mathf.Max(0, (int)((c.x - reach - P0.x) / S.x * sres)), sx1 = Mathf.Min(sres - 1, (int)((c.x + reach - P0.x) / S.x * sres) + 1);
        int sz0 = Mathf.Max(0, (int)((c.z - reach - P0.z) / S.z * sres)), sz1 = Mathf.Min(sres - 1, (int)((c.z + reach - P0.z) / S.z * sres) + 1);
        for (int z = sz0; z <= sz1; z++)
            for (int x = sx0; x <= sx1; x++)
            {
                float nx = (x + 0.5f) / sres, nz = (z + 0.5f) / sres;
                float w = W(P0.x + nx * S.x, P0.z + nz * S.z);
                if (w <= 0.05f) continue;
                if (hm.GetSlope(nx, nz) > 25f) continue;
                float rock = sm.GetSplat(x, z, TerrainSplat.ROCK) + sm.GetSplat(x, z, TerrainSplat.STONES) * 0.5f;
                if (rock <= 0.02f) continue;
                int ground = TerrainSplat.GRASS;
                if (bm != null) switch (bm.GetBiomeMaxType(nx, nz)) { case TerrainBiome.ARID: ground = TerrainSplat.SAND; break; case TerrainBiome.ARCTIC: ground = TerrainSplat.SNOW; break; }
                sm.SetSplat(x, z, ground, Mathf.Clamp01(sm.GetSplat(x, z, ground) + rock * w));
            }
    }
}
