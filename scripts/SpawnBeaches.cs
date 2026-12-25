using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// spawn30: beach spawn areas a server can really use.
// The game (SpawnHandler.UpdateDistributions / GetSpawnPointStandard) builds the new-player spawn map from its CharacterSpawn
// filter (BeachSpawnAreas.cs: Tier0|1, Mainland + Beach + Oceanside, not cliff / road / river …, temperate or tundra) on a
// size/2 grid; a fresh player gets 60 samples of it, each refused within 50 m of a monument. A map where nothing passes has
// CharDistribution density 0, every sample fails and ServerMgr.FindSpawnPoint drops the player at the camera (0, 0, 0),
// inside the terrain. The sample map (NZ height data, steep coast) had 0 m²: 77 % of its beach is Cliff topology (the coast
// is steeper than the generator's cliff slope), Cliffside takes most of the rest and the last 118 m² are jungle biome.
// Game-generated maps (procparity game.map files) have ~200–860 m² per km of coast (3000 m: ~3500 m² in the waterline strip).
// Fix (generator step + Tools ▸ Map ▸ Fix Beach Spawn Areas, one undo step): dry, gentle shore texels close to the sea, away
// from monuments, roads, rivers, lakes, rails and swamps are grouped in 40 m cells; cells spread along the coast (farthest
// first) are painted Beach + Oceanside + Mainland, Cliff / Cliffside cleared, tier 2 → tier 1 (no tier → tier 0), and biome
// set to temperate (tundra where it was arctic) until the area reaches ~600 m² per km of coast and ~one spot per km.
// Check: after a manual save, in the Beach Spawn overlay legend and in Double Check (kind "spawn").
public partial class Main
{
    const int SpawnBeachesCliff = 1 << 1, SpawnBeachesCliffside = 1 << 22, SpawnBeachesTier2 = 1 << 28, SpawnBeachesTier1 = 1 << 27, SpawnBeachesTier0 = 1 << 26, SpawnBeachesMainland = 1 << 29, SpawnBeachesOcean = 1 << 8;
    // never painted over: Monument, Road, Roadside, Swamp, River, Riverside, Lake, Lakeside, Rail, Railside, Building
    const int SpawnBeachesBad = (1 << 10) | (1 << 11) | (1 << 12) | (1 << 13) | (1 << 14) | (1 << 15) | (1 << 16) | (1 << 17) | (1 << 19) | (1 << 20) | (1 << 21);
    const float SpawnBeachesPerKm = 600f, SpawnBeachesMinArea = 4000f, SpawnBeachesMaxArea = 80000f, SpawnBeachesCell = 40f, SpawnBeachesMonGap = 60f;
    public string SpawnBeachesLast = "";
    string _spawnBeachesSig; SpawnBeachStats _spawnBeachesStat;

    public sealed class SpawnBeachStats { public float Area, CoastKm, Target; public int Spots, SpotTarget; public bool Low; }

    // coast length (land texel edges next to the sea), current spawn area / spots and the targets
    SpawnBeachStats SpawnBeachesCheck(bool force = false)
    {
        if (_topo == null || _topoRes < 2 || _heightSize <= 0) return null;
        string sig = $"{_editRev}:{_undoTop}:{_undoStack.Count}:{_topoRes}:{instances.Count}:{_heightSize}:{MapFile}";
        if (!force && sig == _spawnBeachesSig && _spawnBeachesStat != null) return _spawnBeachesStat;
        BsComputeMask();
        int tr = _topoRes; float size = _heightSize, half = size * 0.5f, cell = size / tr;
        var rows = new int[tr];
        System.Threading.Tasks.Parallel.For(1, tr - 1, r =>
        {
            float gz = -half + (r + 0.5f) * cell; int n = 0;
            for (int c = 1; c < tr - 1; c++)
            {
                float gx = -half + (c + 0.5f) * cell;
                if (SampleTerrain(gx, gz) <= 0f) continue;
                if (SampleTerrain(gx + cell, gz) <= 0f || SampleTerrain(gx - cell, gz) <= 0f || SampleTerrain(gx, gz + cell) <= 0f || SampleTerrain(gx, gz - cell) <= 0f) n++;
            }
            rows[r] = n;
        });
        var s = new SpawnBeachStats { Area = BsAreaKm2 * 1e6f, Spots = BsSpots, CoastKm = rows.Sum() * cell / 1000f };
        s.Target = Mathf.Clamp(SpawnBeachesPerKm * s.CoastKm, SpawnBeachesMinArea, SpawnBeachesMaxArea);
        s.SpotTarget = Mathf.Clamp(Mathf.RoundToInt(s.CoastKm), 8, 80);
        s.Low = s.Area < Mathf.Max(1500f, 150f * s.CoastKm) || s.Spots < 4;
        _spawnBeachesSig = sig; _spawnBeachesStat = s;
        return s;
    }

    // a spawn texel near the middle of the biggest group (Godot position), for notes
    Vector3 SpawnBeachesAnySpot()
    {
        var mask = BsComputeMask(); int tr = _topoRes; float half = _heightSize * 0.5f, cell = _heightSize / (float)tr;
        var pts = new List<Vector2>();
        for (int i = 0; i < mask.Length; i++) if (mask[i] == 1) pts.Add(new Vector2(-half + (i % tr + 0.5f) * cell, -half + (i / tr + 0.5f) * cell));
        if (pts.Count == 0) return Vector3.Zero;
        int step = System.Math.Max(1, pts.Count / 400); var few = pts.Where((_, k) => k % step == 0).ToList();
        var best = few.OrderByDescending(p => few.Count(q => q.DistanceSquaredTo(p) < 3600f)).First();
        return new Vector3(best.X, SampleTerrain(best.X, best.Y), best.Y);
    }

    string SpawnBeachesText(SpawnBeachStats s) => s == null ? "no map" : $"{s.Area:0} m² of beach spawn area in {s.Spots} spot{(s.Spots == 1 ? "" : "s")} along {s.CoastKm:0.#} km of coast";

    // monuments as (world → local, centre, extents) like the overlay
    List<(Transform3D inv, Vector3 c, Vector3 e)> SpawnBeachesMonuments()
    {
        var mons = new List<(Transform3D, Vector3, Vector3)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins);
            if (p == null || p.IndexOf("/monument/", StringComparison.OrdinalIgnoreCase) < 0) continue;
            var bb = BsMonBounds(p);
            if (bb != null) mons.Add((ins.Node.GlobalTransform.AffineInverse(), bb.Value.c, bb.Value.e));
        }
        if (mons.Count == 0 && _world?.prefabs != null)
            foreach (var pd in _world.prefabs)
            {
                string p = pool.TryGet(pd.id);
                if (p == null || p.IndexOf("/monument/", StringComparison.OrdinalIgnoreCase) < 0 || pd.position == null) continue;
                var bb = BsMonBounds(p);
                if (bb != null) mons.Add((MapTransform(pd).AffineInverse(), bb.Value.c, bb.Value.e));
            }
        return mons;
    }

    /// <summary>Paints spawn beaches until the map has about as much as a game-generated map of its coast; one undo step.</summary>
    public string SpawnBeachesFix(bool notify)
    {
        if (_topo == null || _topoRes < 2 || _heightSize <= 0) return SpawnBeachesLast = "spawn areas: no map with a topology layer";
        var before = SpawnBeachesCheck(true);
        int tr = _topoRes; float size = _heightSize, half = size * 0.5f, cell = size / tr;
        var mask = BsComputeMask();
        // heights + distance to the sea (texels, BFS over land from the shore)
        var h = new float[tr * tr];
        System.Threading.Tasks.Parallel.For(0, tr, r => { float gz = -half + (r + 0.5f) * cell; for (int c = 0; c < tr; c++) h[r * tr + c] = SampleTerrain(-half + (c + 0.5f) * cell, gz); });
        int maxD = Mathf.CeilToInt(200f / cell);
        var dist = new short[tr * tr];
        var q = new Queue<int>();
        for (int i = 0; i < h.Length; i++)
        {
            dist[i] = short.MaxValue;
            if (h[i] <= 0f) continue;
            int r = i / tr, c = i % tr;
            if ((c > 0 && h[i - 1] <= 0f) || (c < tr - 1 && h[i + 1] <= 0f) || (r > 0 && h[i - tr] <= 0f) || (r < tr - 1 && h[i + tr] <= 0f)) { dist[i] = 1; q.Enqueue(i); }
        }
        while (q.Count > 0)
        {
            int i = q.Dequeue(), r = i / tr, c = i % tr; short d = dist[i];
            if (d >= maxD) continue;
            for (int k = 0; k < 4; k++)
            {
                int rr = r + (k == 0 ? -1 : k == 1 ? 1 : 0), cc = c + (k == 2 ? -1 : k == 3 ? 1 : 0);
                if (rr < 0 || cc < 0 || rr >= tr || cc >= tr) continue;
                int j = rr * tr + cc;
                if (h[j] <= 0f || dist[j] <= d + 1) continue;
                dist[j] = (short)(d + 1); q.Enqueue(j);
            }
        }
        var mons = SpawnBeachesMonuments();
        int br = _biomeRes, bch = _biomeChannels; var bio = _biomeMap?.data;
        int BioAt(int i) { int r = i / tr, c = i % tr; return Math.Clamp(r * br / tr, 0, br - 1) * br + Math.Clamp(c * br / tr, 0, br - 1); }
        int BioMax(int bi) { int plane = br * br, best = 0; byte bv = 0; int s = 0; for (int k = 0; k < bch; k++) { byte v = bio[k * plane + bi]; s += v; if (v >= bv) { bv = v; best = k; } } if (bch == 4 && 255 - s >= bv) best = 4; return best; }
        // candidates: strict first, relaxed when a steep coast gives (almost) nothing
        List<int> Cands(float maxSlope, float maxDistM, float maxH)
        {
            float tanMax = Mathf.Tan(Mathf.DegToRad(maxSlope)); int dLim = Mathf.Max(1, Mathf.RoundToInt(maxDistM / cell));
            var res = new System.Collections.Concurrent.ConcurrentBag<int>();
            System.Threading.Tasks.Parallel.For(1, tr - 1, r =>
            {
                for (int c = 1; c < tr - 1; c++)
                {
                    int i = r * tr + c;
                    if (dist[i] > dLim || h[i] < 0.5f || h[i] > maxH || mask[i] == 1) continue;
                    if ((_topo[i] & SpawnBeachesBad) != 0) continue;
                    float gx = (h[i + 1] - h[i - 1]) / (2 * cell), gz = (h[i + tr] - h[i - tr]) / (2 * cell);
                    if (gx * gx + gz * gz > tanMax * tanMax) continue;
                    var P = new Vector3(-half + (c + 0.5f) * cell, h[i], -half + (r + 0.5f) * cell);
                    bool near = false;
                    foreach (var m in mons)
                    {
                        var l = m.inv * P - m.c;
                        var d = new Vector3(Mathf.Max(Mathf.Abs(l.X) - m.e.X, 0), Mathf.Max(Mathf.Abs(l.Y) - m.e.Y, 0), Mathf.Max(Mathf.Abs(l.Z) - m.e.Z, 0));
                        if (d.LengthSquared() < SpawnBeachesMonGap * SpawnBeachesMonGap) { near = true; break; }
                    }
                    if (!near) res.Add(i);
                }
            });
            return res.ToList();
        }
        // 40 m cells spread along the coast (farthest from what is chosen first), existing spots seed the spread; gentle shore
        // first, then (steep coasts) gentler limits further from the water: the game only reads the topology, not the distance
        int nb = Mathf.CeilToInt(size / SpawnBeachesCell);
        Vector2 Ctr(int k) => new Vector2((k % nb + 0.5f) * SpawnBeachesCell, (k / nb + 0.5f) * SpawnBeachesCell);
        var chosen = new List<Vector2>(); var usedCells = new HashSet<int>();
        for (int i = 0; i < mask.Length; i++) if (mask[i] == 1) { int r = i / tr, c = i % tr; var p = new Vector2((c + 0.5f) * cell, (r + 0.5f) * cell); if (!chosen.Any(x => x.DistanceSquaredTo(p) < SpawnBeachesCell * SpawnBeachesCell)) chosen.Add(p); }
        int minTex = Mathf.Max(6, Mathf.CeilToInt(120f / (cell * cell)));
        float area = before.Area; int spots = before.Spots, newSpots = 0, tierUsed = 0;
        var paint = new List<int>();
        var tiers = new[] { (20f, 30f, 10f), (25f, 80f, 25f), (28f, 200f, 50f) };
        for (int ti = 0; ti < tiers.Length && (area < before.Target || spots < before.SpotTarget); ti++)
        {
            var cells = new Dictionary<int, List<int>>();
            foreach (int i in Cands(tiers[ti].Item1, tiers[ti].Item2, tiers[ti].Item3)) { int r = i / tr, c = i % tr; int k = (int)((r + 0.5f) * cell / SpawnBeachesCell) * nb + (int)((c + 0.5f) * cell / SpawnBeachesCell); if (usedCells.Contains(k)) continue; if (!cells.TryGetValue(k, out var l)) cells[k] = l = new List<int>(); l.Add(i); }
            var cellPool = cells.Where(kv => kv.Value.Count >= minTex).Select(kv => kv.Key).ToList();
            while (cellPool.Count > 0 && (area < before.Target || spots < before.SpotTarget))
            {
                int best = -1; float bd = -1f;
                foreach (int k in cellPool)
                {
                    var p = Ctr(k); float d = float.MaxValue;
                    foreach (var cpt in chosen) { float e = cpt.DistanceSquaredTo(p); if (e < d) d = e; }
                    if (chosen.Count == 0) d = cells[k].Count;
                    if (d > bd || (d == bd && cells[k].Count > cells[best].Count)) { bd = d; best = k; }
                }
                if (area >= before.Target && chosen.Count > 0 && Mathf.Sqrt(bd) < 150f) break;   // enough area; more spots only when they are really elsewhere
                cellPool.Remove(best); usedCells.Add(best);
                chosen.Add(Ctr(best)); paint.AddRange(cells[best]);
                area += cells[best].Count * cell * cell; spots++; newSpots++; tierUsed = ti;
            }
        }
        string relaxed = tierUsed > 0 ? " (steep coast: some spots a little inland)" : "";
        if (paint.Count == 0)
        {
            SpawnBeachesLast = before.Low ? $"spawn areas: no gentle dry shore left to paint{relaxed} — {SpawnBeachesText(before)}" : $"spawn areas: enough already — {SpawnBeachesText(before)}";
            if (notify) Notify("Beach spawn areas: " + SpawnBeachesLast.Substring(13), before.Low ? LogWarn : LogNotice);
            return SpawnBeachesLast;
        }
        var topoBefore = (int[])_topo.Clone();
        byte[] bioBefore = bio != null && br >= 2 ? (byte[])bio.Clone() : null;
        int bioChanged = 0; var bioDone = new HashSet<int>();
        foreach (int i in paint)
        {
            int t = _topo[i];
            t = (t | SpawnBeachesOcean | (1 << 4) | SpawnBeachesMainland) & ~(SpawnBeachesCliff | SpawnBeachesCliffside);
            if ((t & (SpawnBeachesTier0 | SpawnBeachesTier1)) == 0) t = (t & SpawnBeachesTier2) != 0 ? (t & ~SpawnBeachesTier2) | SpawnBeachesTier1 : t | SpawnBeachesTier0;
            _topo[i] = t;
            if (bioBefore == null) continue;
            int bi = BioAt(i);
            if (!bioDone.Add(bi)) continue;
            int mx = BioMax(bi);
            if (mx == 1 || mx == 2) continue;
            int to = mx == 3 ? 2 : 1, plane = br * br;
            for (int k = 0; k < bch; k++) bio[k * plane + bi] = (byte)(k == to ? 255 : 0);
            bioChanged++;
        }
        SyncTopoBlob();
        var ops = new List<IUndoable>();
        var tOp = BulkPaintOp.Create(this, 3, -1, "spawn topology", topoBefore, _topo, tr);
        if (tOp != null) { ops.Add(tOp); tOp.Refresh(); }
        if (bioBefore != null) { var bOp = BulkPaintOp.Create(this, 1, -1, "spawn biome", bioBefore, bio, br); if (bOp != null) { ops.Add(bOp); bOp.Refresh(); } }
        if (ops.Count > 0) Push(new CompositeOp("fix spawn areas", ops));
        _ovDirty = true;
        if (_bsOn) UpdateLayerOverlay();
        var after = SpawnBeachesCheck(true);
        newSpots = Math.Max(newSpots, after.Spots - before.Spots);
        SpawnBeachesLast = $"spawn areas: {newSpots} spot{(newSpots == 1 ? "" : "s")} painted ({paint.Count * cell * cell:0} m²{(bioChanged > 0 ? $", biome changed on {bioChanged * (size / br) * (size / br):0} m²" : "")}){relaxed} — now {SpawnBeachesText(after)} (was {before.Area:0} m² in {before.Spots})";
        GD.Print("[spawns] " + SpawnBeachesLast);
        if (notify) Notify("Beach spawn areas: " + SpawnBeachesLast.Substring(13) + ". Edit ▸ Undo removes it in one step.");
        return SpawnBeachesLast;
    }

    // ---------------------------------------------------------------- hooks
    void SpawnBeachesMenuFix() => SlowOp("Fixing beach spawn areas", () => SpawnBeachesFix(true));   // Menus.cs: Tools ▸ Map

    void SpawnBeachesAfterSave()   // Hook (SaveMap / OnSaveAsSelected)
    {
        try
        {
            var s = SpawnBeachesCheck();
            if (s != null && s.Low)
                Notify($"Few beach spawn spots: {SpawnBeachesText(s)}. New players may spawn at the map centre inside the ground. Tools ▸ Map ▸ Fix Beach Spawn Areas paints more (the Server Plugin also adds safe spawn points).", LogWarn);
        }
        catch (Exception ex) { GD.PrintErr("[spawns] " + ex.Message); }
    }

    string SpawnBeachesLegendText()   // Hook (BeachSpawn26.BsLegendSync)
    {
        var s = SpawnBeachesCheck();
        if (s == null) return "";
        return s.Low ? $" TOO LITTLE: aim for about {s.Target:0} m² in {s.SpotTarget} spots for this much coast (Fix Spawn Areas)." : $" Enough for this coast (the aim for it is about {s.Target:0} m² in {s.SpotTarget} spots).";
    }

    Button _spawnBeachesLegendBtn;
    void SpawnBeachesLegendButton(VBoxContainer vb)   // Hook (BeachSpawn26.BsLegendSync, legend built)
    {
        _spawnBeachesLegendBtn = new Button { Text = "Fix Spawn Areas", MouseFilter = Control.MouseFilterEnum.Stop, FocusMode = Control.FocusModeEnum.None, TooltipText = "Paints beach spawn topology (and a temperate biome where needed) on gentle dry shores away from monuments, spread along the coast. One undo step." };
        _spawnBeachesLegendBtn.Pressed += SpawnBeachesMenuFix;
        vb.AddChild(_spawnBeachesLegendBtn);
    }

    // Double Check: one row when the map has too little spawn area (fix = paint)
    void SpawnBeachesDoubleCheck(bool fix, ref int fixedN)   // Hook (DoubleCheck.DcRunAsync)
    {
        var s = SpawnBeachesCheck(true);
        if (s == null || !s.Low) return;
        var row = new DcIssue { Kind = "spawn", Name = $"few beach spawn spots: {SpawnBeachesText(s)} (new players may spawn inside the ground)", At = Vector3.Zero };
        if (fix) { SpawnBeachesFix(false); row.Fixed = !(SpawnBeachesCheck(true)?.Low ?? true) || SpawnBeachesLast.Contains("painted"); if (row.Fixed) fixedN++; }
        _dcIssues.Add(row);
    }

    // ---------------------------------------------------------------- procedural step (on by default)
    bool SpawnBeachesStep() => GenS("x30.spawn") != "false";
    void SpawnBeachesStepRow(VBoxContainer list)   // Hook (GeneratorStepsStepRows)
    {
        var cb = new CheckBox { Text = "Make sure new players have beach spawn spots", ButtonPressed = SpawnBeachesStep(), Name = "P30_spawn", TooltipText = "Last step: when the coast gives the game too few places to spawn new players (steep or cliffy shores, arid / arctic / jungle beaches), spawn beach is painted on gentle dry shores away from monuments, spread along the coast, about as much as a game-generated map has. Without it a server may spawn players at the map centre inside the ground." };
        cb.Toggled += on => GeneratorStepsSet("x30.spawn", on ? "true" : "false");
        list.AddChild(cb);
    }
    async System.Threading.Tasks.Task<string> SpawnBeachesStepAsync()
    {
        await BusyFrames(1);
        var s = SpawnBeachesCheck(true);
        if (s == null) return "";
        if (!s.Low && s.Area >= s.Target * 0.5f) return "spawn areas: " + SpawnBeachesText(s);
        return SpawnBeachesFix(false);
    }

}
