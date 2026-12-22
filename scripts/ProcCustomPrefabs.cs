using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using GTransform = Godot.Transform3D;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Procedural "use custom prefabs" (Tools ▸ Generation ▸ Custom Prefabs window, CustomPrefabsProcWindow.cs; a generation step): places the chosen
// custom prefabs (.prefab groups of the custom prefab library, building blocks + IO included) in free space.
// Per prefab: count (total or per island), spacing, clearance, allowed biomes, height range, max slope, topology
// required / excluded, water, rotation and an optional terrain flatten / the prefab's captured terrain under it.
// Free space = away from existing prefabs (their mesh footprint), paths (roads/rails/rivers/power lines) and water;
// with Multi Island the copies are dealt out over the islands. All placements are one undo step.
public partial class Main
{
    sealed class CpRule
    {
        public string File { get; set; } = "";
        public bool On { get; set; } = true;
        public int Count { get; set; } = 3;
        public bool PerIsland { get; set; }
        public float Spacing { get; set; } = 150f;
        public float Clearance { get; set; } = 10f;
        public float Padding { get; set; } = 4f;
        public int Biomes { get; set; }                 // bit per biome channel (arid, temperate, tundra, arctic, jungle); 0 = any
        public float MinH { get; set; } = 2f;
        public float MaxH { get; set; } = 150f;
        public float MaxSlope { get; set; } = 12f;
        public int TopoAny { get; set; }                // 0 = any
        public int TopoNot { get; set; } = (1 << 7) | (1 << 10) | (1 << 11) | (1 << 13) | (1 << 14) | (1 << 16) | (1 << 19) | (1 << 21) | (1 << 1);   // ocean, monument, road, swamp, river, lake, rail, building, cliff
        public bool AllowWater { get; set; }
        public int Rotation { get; set; }               // 0 random, 1 fixed yaw, 2 random 90° steps
        public float Yaw { get; set; }
        public int Terrain { get; set; } = 1;           // 0 leave, 1 flatten under it, 2 the prefab's captured terrain (else flatten)
        // cpwin22: which captured maps Terrain = 2 stamps and how (same options as the Place Custom Prefab window)
        public bool MapHeight { get; set; } = true;
        public bool MapSplat { get; set; } = true;
        public bool MapBiome { get; set; } = true;
        public bool MapAlpha { get; set; } = true;
        public bool MapTopo { get; set; } = true;
        public int HeightMode { get; set; }             // 0 replace, 1 raise only, 2 lower only
        public int TopoMode { get; set; }               // 0 replace, 1 add
        public float Falloff { get; set; } = -1f;       // edge falloff (m), < 0 = the file's own
        public int MemberStamps { get; set; }           // PftHeight|PftSplat|… : the members' own prefab terrain (monuments; water lives here); 0 = off
        public float HeightOffset { get; set; }         // m above the ground (like the Place Custom Prefab window's Height offset)
        // procstep23: one copy at a fixed spot (map coordinates; Y absolute unless FixOnTerrain), placed before the random ones
        public bool Fixed { get; set; }
        public float FixX { get; set; }
        public float FixY { get; set; }
        public float FixZ { get; set; }
        public bool FixOnTerrain { get; set; } = true;
        public float FixYaw { get; set; }
    }

    static readonly GenField[] CpFields =
    {
        new GenField("cp.enabled", "Place custom prefabs after generation", GenKind.Bool, "false", Tip: "The Custom Prefabs step: runs after the generator steps of a new map or of Rerun Generation Steps. The custom prefabs to place are chosen in Tools ▸ Generation ▸ Custom Prefabs."),
        new GenField("cp.seed", "Placement seed (0 = map seed)", GenKind.Int, "0", 0, 2147483647),
        new GenField("cp.ignoresmall", "Ignore existing prefabs smaller than (m radius)", GenKind.Float, "0", 0, 100, 0.5, Unbounded: true, Tip: "0 = keep clear of every prefab; e.g. 3 lets custom prefabs cover small rocks and props."),
        new GenField("cp.attempts", "Attempts per copy", GenKind.Int, "1000", 10, 100000, 10, Unbounded: true),
        new GenField("cp.cleardecor", "Clear small decor under them (rocks, clutter, ores, collectables)", GenKind.Bool, "true", Tip: "Generated maps are covered in rocks: decor up to the size below does not block a spot and is removed where a custom prefab lands (part of the same undo step)."),
        new GenField("cp.decormax", "Largest decor cleared round custom prefabs (m radius)", GenKind.Float, "20", 0, 500, 1, Unbounded: true),
        new GenField("cp.keepout", "Keep fixed custom prefabs clear (monuments, rocks, roads, rails, rivers)", GenKind.Bool, "true", Tip: "Custom prefabs with a fixed position: the generator keeps their ground clear. No monument, cliff, rock or decor lands there, roads, rails and power lines go around, rivers stop before it."),
        new GenField("cp.keepmargin", "Ground kept clear round custom prefabs (m)", GenKind.Float, "20", 0, 500, 1, Unbounded: true, Tip: "Extra free ground around each fixed custom prefab's footprint (its size + the terrain it flattens or brings along)."),
    };
    static readonly string[] CpRotNames = { "Random", "Fixed yaw", "Random 90° steps" };
    static readonly string[] CpTerrainNames = { "Leave terrain", "Flatten under it", "Prefab's own terrain (else flatten)" };

    List<CpRule> CpRules()
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<List<CpRule>>(GenS("cp.list")) ?? new List<CpRule>(); }
        catch { return new List<CpRule>(); }
    }
    void CpSaveRules(List<CpRule> rules) { _genValues["cp.list"] = System.Text.Json.JsonSerializer.Serialize(rules); SaveGenSettings(); }

    // ---------------------------------------------------------------- settings UI (tab content)
    Control GenTabContent(string tab, GridContainer grid)
    {
        if (tab == "Heightmap") return HpPngSection();   // GeneratorHeightPng.cs
        if (tab == "Double Check") { var v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; v.AddChild(grid); v.AddChild(DcTabButtons()); return v; }
        return grid;
    }

    MenuButton CpTopoMenu(string text, System.Func<int> get, System.Action<int> set, string tip)
    {
        var mb = new MenuButton { Text = text, Flat = false, TooltipText = tip };
        var pm = mb.GetPopup();
        pm.HideOnCheckableItemSelection = false;
        for (int b = 0; b < TopologyLayerNames.Length; b++) { pm.AddCheckItem(TopologyLayerNames[b], b); pm.SetItemChecked(b, (get() & (1 << b)) != 0); }
        pm.IdPressed += id => { int b = (int)id; bool on = !pm.IsItemChecked(b); pm.SetItemChecked(b, on); set(on ? get() | (1 << b) : get() & ~(1 << b)); };
        return mb;
    }

    // ---------------------------------------------------------------- islands on the editor terrain
    sealed class CpIsland { public int Index; public double AreaKm2; public List<int> Cells = new(); }
    (List<CpIsland> islands, int res, float cell, short[] owner) CpFindIslands(bool multi)
    {
        float size = _heightSize, half = size * 0.5f;
        int res = System.Math.Clamp((int)(size / 8f), 64, 512);
        float cell = size / res;
        var owner = new short[res * res]; System.Array.Fill(owner, (short)-1);
        var list = new List<CpIsland>();
        if (!multi)
        {
            var all = new CpIsland { Index = 0 };
            for (int c = 0; c < res * res; c++) { owner[c] = 0; all.Cells.Add(c); }
            all.AreaKm2 = size * (double)size / 1e6; list.Add(all);
            return (list, res, cell, owner);
        }
        float sea = GenF("island.sealevel", 0f);
        var land = new bool[res * res];
        for (int i = 0; i < res; i++) for (int j = 0; j < res; j++) land[i * res + j] = HeightAt(-half + (j + 0.5f) * cell, -half + (i + 0.5f) * cell) > sea;
        var comp = new int[res * res]; System.Array.Fill(comp, -1);
        var comps = new List<List<int>>(); var q = new Queue<int>();
        for (int s = 0; s < land.Length; s++)
        {
            if (!land[s] || comp[s] >= 0) continue;
            var cells = new List<int>(); comp[s] = comps.Count; q.Enqueue(s);
            while (q.Count > 0)
            {
                int c = q.Dequeue(); cells.Add(c); int ci = c / res, cj = c % res;
                void V(int o) { if (land[o] && comp[o] < 0) { comp[o] = comps.Count; q.Enqueue(o); } }
                if (cj > 0) V(c - 1); if (cj < res - 1) V(c + 1); if (ci > 0) V(c - res); if (ci < res - 1) V(c + res);
            }
            comps.Add(cells);
        }
        double ck = cell * (double)cell / 1e6, minA = GenF("island.minarea", 0.25f);
        int maxI = (int)GenF("island.max", 4);
        foreach (var cells in comps.Where(c => c.Count * ck >= minA).OrderByDescending(c => c.Count).Take(System.Math.Max(1, maxI)))
        {
            var isl = new CpIsland { Index = list.Count, AreaKm2 = cells.Count * ck, Cells = cells };
            foreach (int c in cells) owner[c] = (short)isl.Index;
            list.Add(isl);
        }
        return (list, res, cell, owner);
    }

    // ---------------------------------------------------------------- footprints of what is on the map
    readonly Dictionary<string, float> _cpRadiusCache = new(System.StringComparer.OrdinalIgnoreCase);
    float InstRadius(Inst ins)
    {
        string p = InstPath(ins) ?? "";
        var xf = ins.Node.GlobalTransform;
        float s = Mathf.Max(xf.Basis.X.Length(), xf.Basis.Z.Length());
        if (!_cpRadiusCache.TryGetValue(p, out float r))
        {
            var inv = xf.AffineInverse(); r = 0f;
            void Walk(Node n)
            {
                if (n is MeshInstance3D mi && mi.Mesh != null && mi.Visible)
                {
                    var b = inv * mi.GlobalTransform * mi.Mesh.GetAabb();
                    foreach (var c in new[] { b.Position, b.End, new Vector3(b.Position.X, 0, b.End.Z), new Vector3(b.End.X, 0, b.Position.Z) })
                        r = Mathf.Max(r, new Vector2(c.X, c.Z).Length());
                }
                foreach (var ch in n.GetChildren()) Walk(ch);
            }
            Walk(ins.Node);
            if (r <= 0f) r = 1f;
            r = Mathf.Min(r, 600f);
            _cpRadiusCache[p] = r;
        }
        return r * s;
    }

    // ---------------------------------------------------------------- placement
    public sealed class CpPlaced { public string File; public float X, Z, Yaw, Radius; public int Island, Members, Rule = -1; public bool Dry; }
    readonly List<CpPlaced> _cpLast = new();
    string _cpLastMsg = "";

    // what blocks a custom prefab: existing prefabs (x, z, radius) in a 64 m grid, paths as segments; small decor listed apart
    sealed class CpObstacles
    {
        const float G = 64f;
        public float Half;
        public readonly Dictionary<long, List<(float x, float z, float r)>> Cells = new();
        public readonly List<(Vector2 a, Vector2 b, float w)> Segs = new();
        public readonly List<(Inst ins, float r)> Decor = new();
        static long Key(int gx, int gz) => ((long)gx << 32) ^ (uint)gz;
        public void Add(float x, float z, float r)
        {
            int g0 = (int)Mathf.Floor((x - r + Half) / G), g1 = (int)Mathf.Floor((x + r + Half) / G), h0 = (int)Mathf.Floor((z - r + Half) / G), h1 = (int)Mathf.Floor((z + r + Half) / G);
            for (int a = g0; a <= g1; a++) for (int b = h0; b <= h1; b++) { if (!Cells.TryGetValue(Key(a, b), out var l)) Cells[Key(a, b)] = l = new(); l.Add((x, z, r)); }
        }
        public bool Blocked(float x, float z, float r)
        {
            int g0 = (int)Mathf.Floor((x - r + Half) / G), g1 = (int)Mathf.Floor((x + r + Half) / G), h0 = (int)Mathf.Floor((z - r + Half) / G), h1 = (int)Mathf.Floor((z + r + Half) / G);
            for (int a = g0; a <= g1; a++) for (int b = h0; b <= h1; b++)
                    if (Cells.TryGetValue(Key(a, b), out var l)) foreach (var (ox, oz, orad) in l) if ((ox - x) * (ox - x) + (oz - z) * (oz - z) < (r + orad) * (r + orad)) return true;
            var c = new Vector2(x, z);
            foreach (var (a, b, w) in Segs)
            {
                var ab = b - a; float l2 = ab.LengthSquared();
                float t = l2 > 1e-6f ? Mathf.Clamp((c - a).Dot(ab) / l2, 0f, 1f) : 0f;
                if ((a + ab * t - c).Length() < r + w) return true;
            }
            return false;
        }
    }

    CpObstacles CpBuildObstacles()
    {
        var o = new CpObstacles { Half = _heightSize * 0.5f };
        float ignoreSmall = GenF("cp.ignoresmall", 0f);
        bool clearDecor = GenBool("cp.cleardecor"); float decorMax = GenF("cp.decormax", 20f);
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            float r = InstRadius(ins);
            if (r < ignoreSmall) continue;
            if (clearDecor && r <= decorMax && CpIsDecor(InstPath(ins))) { o.Decor.Add((ins, r)); continue; }
            var p = ins.Node.GlobalPosition; o.Add(p.X, p.Z, r);
        }
        foreach (var p in _world.paths)
        {
            if (p?.nodes == null || p.nodes.Length < 2) continue;
            float w = Mathf.Max(p.width, 4f) * 0.5f + Mathf.Max(0f, p.outerPadding);
            for (int i = 1; i < p.nodes.Length; i++) o.Segs.Add((new Vector2(p.nodes[i - 1].x, -p.nodes[i - 1].z), new Vector2(p.nodes[i].x, -p.nodes[i].z), w));
        }
        return o;
    }

    // footprint radius of a rule's custom prefab (member extent + padding)
    static float CpRadius(List<PrefabData> members, CpRule rule) => members.Max(m => m.position == null ? 0f : new Vector2(m.position.x, m.position.z).Length()) + rule.Padding;

    /// <summary>Places every ticked rule (the caller folds it into one undo step). dry = only find the spots (preview); nothing changes.</summary>
    string CpPlaceAll(out int total, bool dry = false)
    {
        total = 0; _cpLast.Clear();
        if (_heightRaw == null || _world == null) return _cpLastMsg = "custom prefabs: no map";
        var all = CpRules();
        var rules = Enumerable.Range(0, all.Count).Where(i => CpUsed(all[i])).OrderBy(i => all[i].Fixed ? 0 : 1).ToList();   // CustomPrefabsFixedPosition.cs: fixed spots first
        if (rules.Count == 0) return _cpLastMsg = "custom prefabs: none chosen";
        bool multi = GenBool("island.multi");
        var (islands, ires, icell, owner) = CpFindIslands(multi);
        if (islands.Count == 0) return _cpLastMsg = "custom prefabs: no island found";
        float half = _heightSize * 0.5f;
        int attempts = System.Math.Max(1, (int)GenF("cp.attempts", 400));
        int seed = (int)GenF("cp.seed", 0); if (seed == 0) seed = (int)GenF("map.seed", 1337);
        var rng = new System.Random(seed);
        var obs = CpBuildObstacles();
        bool clearDecor = GenBool("cp.cleardecor");
        int cleared = 0;

        // keep the library's armed custom prefab intact
        var keep = (_customGroup, _customBrushFile, _customGroupFile);
        var msgs = new List<string>();
        try
        {
            foreach (int ri in rules)
            {
                var rule = all[ri];
                PrefabBrushFile file;
                try { file = LoadCustomFile(rule.File); } catch (System.Exception ex) { msgs.Add($"{System.IO.Path.GetFileName(rule.File)}: {ex.Message}"); continue; }
                var members = CustomGroupMembers(file);
                if (members.Count == 0) { msgs.Add($"{System.IO.Path.GetFileName(rule.File)}: empty"); continue; }
                float rad = CpRadius(members, rule);
                float slopeTan = Mathf.Tan(Mathf.DegToRad(Mathf.Clamp(rule.MaxSlope, 0f, 89.9f)));
                if (rule.Fixed) { int fm = CpPlaceFixed(file, members, rule, ri, rad, obs, dry, ref cleared, msgs); total += fm > 0 ? 1 : 0; continue; }   // CustomPrefabsFixedPosition.cs
                // targets per island
                var targets = new int[islands.Count];
                if (!multi || rule.PerIsland) System.Array.Fill(targets, rule.Count);
                else
                {
                    double sum = islands.Sum(i => i.AreaKm2); int given = 0;
                    var rem = new List<(int i, double f)>();
                    for (int i = 0; i < islands.Count; i++) { double ex = rule.Count * islands[i].AreaKm2 / sum; targets[i] = (int)ex; given += targets[i]; rem.Add((i, ex - targets[i])); }
                    foreach (var (i, _) in rem.OrderByDescending(t => t.f).Take(rule.Count - given)) targets[i]++;
                }
                var mine = new List<Vector2>();
                var why = new Dictionary<string, int>();
                void No(string w) => why[w] = why.GetValueOrDefault(w) + 1;
                int placedRule = 0, wanted = targets.Sum();
                for (int ii = 0; ii < islands.Count; ii++)
                {
                    var isl = islands[ii];
                    // coarse cells inside the height range (a quick pre-filter)
                    var cells = isl.Cells.Where(c => { float h = HeightAt(-half + (c % ires + 0.5f) * icell, -half + (c / ires + 0.5f) * icell); return h >= rule.MinH - 5f && h <= rule.MaxH + 5f; }).ToList();
                    if (cells.Count == 0) { No("no land in the height range"); continue; }
                    for (int n = 0; n < targets[ii]; n++)
                    {
                        bool ok = false;
                        for (int t = 0; t < attempts && !ok; t++)
                        {
                            int c = cells[rng.Next(cells.Count)];
                            float x = -half + (c % ires + (float)rng.NextDouble()) * icell, z = -half + (c / ires + (float)rng.NextDouble()) * icell;
                            if (Mathf.Abs(x) > half - rad - 10f || Mathf.Abs(z) > half - rad - 10f) { No("map edge"); continue; }
                            if (multi && owner[(int)((z + half) / icell) * ires + (int)((x + half) / icell)] != isl.Index) { No("other island"); continue; }
                            if (!CpSpotOk(rule, x, z, rad, slopeTan, out string bad)) { No(bad); continue; }
                            if (mine.Any(m => m.DistanceTo(new Vector2(x, z)) < rule.Spacing)) { No("spacing"); continue; }
                            if (obs.Blocked(x, z, rad + rule.Clearance)) { No("prefabs/paths in the way"); continue; }
                            float yaw = rule.Rotation switch { 1 => rule.Yaw, 2 => 90f * rng.Next(4), _ => (float)rng.NextDouble() * 360f };
                            int m = dry ? members.Count : CpPlaceOne(file, members, rule, ref x, ref z, Mathf.DegToRad(yaw), rad);
                            if (m == 0) continue;
                            mine.Add(new Vector2(x, z)); obs.Add(x, z, rad);
                            if (clearDecor && !dry) cleared += CpClearDecor(obs.Decor, x, z, rad);
                            _cpLast.Add(new CpPlaced { File = rule.File, X = x, Z = z, Yaw = yaw, Radius = rad, Island = multi ? isl.Index : -1, Members = m, Rule = ri, Dry = dry });
                            placedRule++; ok = true;
                        }
                    }
                }
                total += placedRule;
                msgs.Add($"{System.IO.Path.GetFileNameWithoutExtension(rule.File)} {placedRule}/{wanted} (r {rad:F0} m)" + (placedRule < wanted && why.Count > 0 ? " — rejected: " + string.Join(", ", why.OrderByDescending(k => k.Value).Take(4).Select(k => $"{k.Key} {k.Value}")) : ""));
            }
        }
        finally
        {
            (_customGroup, _customBrushFile, _customGroupFile) = keep;
            if (_customBrushFile != null) _customGroup = CustomGroupMembers(_customBrushFile);
        }
        _cpLastMsg = $"custom prefabs: {total} {(dry ? "spots found (preview, nothing placed)" : "placed")} ({string.Join(", ", msgs)}){(multi ? $" on {islands.Count} island(s)" : "")}{(cleared > 0 ? $", {cleared} decor prefab(s) cleared" : "")}";
        GD.Print("[customprefabs] " + _cpLastMsg);
        if (!dry) CpPushSpotsUndo();   // CustomPrefabsWindow.cs: undo turns the placed spots back into preview spots
        CpWinAfterRun();   // CustomPrefabsProcWindow.cs: markers + spot lists
        return _cpLastMsg;
    }

    static bool CpIsDecor(string p) => p != null && (p.Contains("/autospawn/decor/") || p.Contains("/autospawn/clutter/") || p.Contains("/autospawn/resource/") || p.Contains("/autospawn/collectable/"));

    int CpClearDecor(List<(Inst ins, float r)> decor, float x, float z, float rad)
    {
        var ops = new List<IUndoable>();
        foreach (var (ins, r) in decor)
        {
            if (ins.Deleted || !InstAlive(ins)) continue;
            var o = ins.Node.GlobalPosition;
            if (new Vector2(o.X - x, o.Z - z).Length() >= rad + r * 0.5f) continue;
            var parent = ins.Node.GetParent() as Node3D;
            if (parent == null) continue;
            ins.Deleted = true; deletedMapIndices.Add(ins.MapIndex);
            if (ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node);
            ops.Add(new DeleteOp(this, ins, parent));
        }
        if (ops.Count > 0) Push(new CompositeOp("clear decor", ops));
        return ops.Count;
    }

    // biome / height / water / topology / slope of a footprint (centre + 2 rings of 8)
    bool CpSpotOk(CpRule rule, float x, float z, float rad, float slopeTan, out string why)
    {
        why = null;
        float hc = HeightAt(x, z);
        if (hc < rule.MinH || hc > rule.MaxH) { why = "height"; return false; }
        if (rule.Biomes != 0 && (rule.Biomes & (1 << BiomeAt(x, z))) == 0) { why = "biome"; return false; }
        int tc = TopoAtWorld(x, z);
        if (rule.TopoAny != 0 && tc >= 0 && (tc & rule.TopoAny) == 0) { why = "topology"; return false; }
        const int water = (1 << 7) | (1 << 14) | (1 << 16);
        float hmin = hc, hmax = hc;
        for (int ring = 0; ring <= 2; ring++)
        {
            float rr = ring == 0 ? 0f : rad * ring / 2f;
            for (int k = 0; k < (ring == 0 ? 1 : 8); k++)
            {
                float a = k * Mathf.Pi / 4f, sx = x + Mathf.Cos(a) * rr, sz = z + Mathf.Sin(a) * rr;
                float h = HeightAt(sx, sz);
                hmin = Mathf.Min(hmin, h); hmax = Mathf.Max(hmax, h);
                if (h < rule.MinH - 2f || h > rule.MaxH + 2f) { why = "height"; return false; }
                if (!rule.AllowWater && h < 0.5f) { why = "water"; return false; }
                int t = TopoAtWorld(sx, sz);
                if (t >= 0 && (t & rule.TopoNot) != 0) { why = "topology " + TopologyLayerNames[System.Numerics.BitOperations.TrailingZeroCount(t & rule.TopoNot)]; return false; }
                if (!rule.AllowWater && t >= 0 && (t & water) != 0) { why = "water"; return false; }
            }
        }
        if (rad > 0f && (hmax - hmin) > slopeTan * 2f * rad) { why = "slope"; return false; }
        return true;
    }

    // Terrain first (like PlaceCustomGroup): the captured maps through the Place Custom Prefab window's stamp with this rule's
    // layers / blend / falloff (snapped to the terrain grid like a hand placement), else a flatten; then the members at the new
    // ground + height offset; then the members' own prefab terrain stamps (monuments: height … water) when ticked.
    int CpPlaceOne(PrefabBrushFile file, List<PrefabData> members, CpRule rule, ref float x, ref float z, float yaw, float rad, float? absY = null, bool exact = false)
    {
        bool stamped = false, captured = rule.Terrain == 2 && file.HasTerrain;
        if (captured)
        {
            _customBrushFile = file;
            var keep = (_customPrefabCreateHeight, _customPrefabCreateSplat, _customPrefabCreateBiome, _customPrefabCreateAlpha, _customPrefabCreateTopo, _customPrefabCreateHeightMode, _customPrefabCreateTopoMode, _customPrefabCreateFalloff, _customPrefabCreateFalloffFile);
            try
            {
                (_customPrefabCreateHeight, _customPrefabCreateSplat, _customPrefabCreateBiome, _customPrefabCreateAlpha, _customPrefabCreateTopo) = (rule.MapHeight, rule.MapSplat, rule.MapBiome, rule.MapAlpha, rule.MapTopo);
                _customPrefabCreateHeightMode = System.Math.Clamp(rule.HeightMode, 0, 2); _customPrefabCreateTopoMode = System.Math.Clamp(rule.TopoMode, 0, 1);
                if (rule.Falloff >= 0f) { _customPrefabCreateFalloffFile = file; _customPrefabCreateFalloff = rule.Falloff; } else _customPrefabCreateFalloffFile = null;
                if (!exact && CustomPrefabCreateOwns(file) && _customPrefabCreateSnapOn && CustomPrefabCreateSnappable(file)) CustomPrefabCreateSnapPoint(ref x, ref z);   // on the terrain grid like a hand placement (texel for texel at yaw 0)
                var snap = CpBlendSnap(file, x, z, rad);   // CustomPrefabsWindow.cs
                stamped = StampBrushTerrain(x, z, out var tops, yaw);
                CpBlendApply(snap, ref tops);   // CustomPrefabsWindow.cs: fade the stamp's edge out over Blend edge
                if (tops != null && tops.Count > 0) Push(tops.Count == 1 ? tops[0] : new CompositeOp("prefab terrain", tops));
            }
            finally
            {
                (_customPrefabCreateHeight, _customPrefabCreateSplat, _customPrefabCreateBiome, _customPrefabCreateAlpha, _customPrefabCreateTopo, _customPrefabCreateHeightMode, _customPrefabCreateTopoMode, _customPrefabCreateFalloff, _customPrefabCreateFalloffFile) = keep;
                if (_customPrefabCreateFalloffFile != null) _customPrefabCreateFalloffSpin?.SetValueNoSignal(_customPrefabCreateFalloff);
            }
        }
        if (!captured && rule.Terrain >= 1) CpFlatten(x, z, rad, CpBlendM);   // fade = Blend edge (CustomPrefabsWindow.cs); captured terrain: only what its ticked maps change (no flatten when they match the ground)
        var groupXf = new GTransform(new Basis(Vector3.Up, yaw), new Vector3(x, absY ?? HeightAt(x, z) + rule.HeightOffset, z));
        var placed = new List<Inst>();
        foreach (var e in members)
        {
            string p = pool.TryGet(e.id);
            var go = p == null ? null : ResolveDataGo(p);
            if (go == null) continue;
            var node = PlaceCustomMember(go, p, groupXf * CustomMemberLocal(e), e);
            if (node == null) continue;
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = e.id, MapIndex = -1, IsNew = true, NewPath = p, Modified = true };
            instances.Add(ins); _newPlacements.Add(p); placed.Add(ins); NoteCustomMemberGrade(ins, e);
        }
        if (placed.Count == 0) return 0;
        Push(new ScatterOp(this, placed, world));
        TagCustomGroup(placed, rule.File);
        _customBrushFile = file; _customGroupFile = rule.File;
        int p0 = _world.paths.Count;
        PlaceCustomExtras(groupXf, placed);   // IO (own undo step) + paths
        if (_world.paths.Count > p0)
        {
            var added = _world.paths.GetRange(p0, _world.paths.Count - p0).ToList();
            var vz = _pathVizes.Where(v => added.Contains(v.Data)).ToList();
            Push(new DelegateOp("custom prefab paths",
                () => { foreach (var a in added) _world.paths.Remove(a); foreach (var v in vz) { v.Mesh.Visible = false; _pathVizes.Remove(v); } },
                () => { _world.paths.AddRange(added); foreach (var v in vz) { v.Mesh.Visible = true; _pathVizes.Add(v); } }));
        }
        if ((rule.MemberStamps & PftAll) != 0)
        {
            var (msg, _) = ApplyPrefabTerrainSync(placed, rule.MemberStamps & PftAll, true);   // PrefabTerrain.cs: only members that carry a stamp
            _cpStampMsg = msg;
        }
        return placed.Count;
    }
    string _cpStampMsg = "";

    // flatten to the footprint's mean height inside rad, smooth fade over `fade` m (Blend edge) (one sculpt undo step)
    void CpFlatten(float x, float z, float rad, float fade = 12f)
    {
        int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        float sum = 0f; int n = 0;
        for (int k = 0; k < 16; k++) { float a = k * Mathf.Pi / 8f; sum += HeightAt(x + Mathf.Cos(a) * rad * 0.6f, z + Mathf.Sin(a) * rad * 0.6f); n++; }
        sum += HeightAt(x, z) * 4f; n += 4;
        float target = sum / n, outer = rad + fade;
        int j0 = Mathf.Clamp(Mathf.FloorToInt((x - outer + half) / mps), 0, res - 1), j1 = Mathf.Clamp(Mathf.CeilToInt((x + outer + half) / mps), 0, res - 1);
        int i0 = Mathf.Clamp(Mathf.FloorToInt((z - outer + half) / mps), 0, res - 1), i1 = Mathf.Clamp(Mathf.CeilToInt((z + outer + half) / mps), 0, res - 1);
        bool savedAuto = _autoAdjustPrefab; _autoAdjustPrefab = false;
        _sculptTouched = new();
        for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
            {
                float wx = j * mps - half, wz = i * mps - half, d = new Vector2(wx - x, wz - z).Length();
                if (d > outer) continue;
                float w = d <= rad ? 1f : 1f - Mathf.SmoothStep(0f, 1f, (d - rad) / fade);
                int idx = i * res + j;
                float cur = YOff + _heightRaw[idx] / 32766f * MaxH, nv = Mathf.Lerp(cur, target, w);
                short s = (short)Mathf.Clamp(Mathf.RoundToInt((nv - YOff) / MaxH * 32766f), 0, 32766);
                if (s == _heightRaw[idx]) continue;
                _sculptTouched[idx] = _heightRaw[idx];
                _heightRaw[idx] = s;
            }
        { int sc = Step * Chunk; RebuildHeightRegion(Mathf.Clamp(i0 / sc, 0, _chunksX - 1), Mathf.Clamp(i1 / sc, 0, _chunksX - 1), Mathf.Clamp(j0 / sc, 0, _chunksX - 1), Mathf.Clamp(j1 / sc, 0, _chunksX - 1)); }
        CommitSculpt();
        _autoAdjustPrefab = savedAuto;
    }


}
