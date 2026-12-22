using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using GQuat = Godot.Quaternion;
using GAABB = Godot.Aabb;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Dungeon generator (Tools ▸ Generation ▸ Dungeon Generator). Builds big maze dungeons from the event dungeon cells the
// game's ProceduralDynamicDungeon uses (proceduraldungeon/minetunnels = Halloween, xmastunnels = Christmas; there is
// no Easter set in the game files). Game rules kept: a square grid of 12 m (gridSpacing), each cell is the first
// prefab whose ProceduralDungeonCell north/east/south/west/entrance flags equal the cell's open sides, placed
// unrotated at gridOrigin + (x, 0, y) * spacing (x = east, y = north). Only the grid size / maze shape is ours: the game
// fills a 6x6 grid at random; here a growing-tree maze with branching, loops, dead ends and density settings.
// Sewer mode: the same maze on a 6 m grid from assets/content/structures/sewers tunnel pieces (they have no socket
// components; their ends are measured: every tunnel runs from its origin along -X, 4.5 m tube, junctions centred),
// rotated in 90° steps so their ends meet at the cell edges; open ends are closed with scaled concrete cubes.
// All maths here is in Unity space (x east, y up, z north); UnityToGodotXf converts for placement.
public partial class Main
{
    const string DgRoot = "assets/prefabs/missions/portal/proceduraldungeon/";
    const string DgSewerRoot = "assets/content/structures/sewers/";
    const string DgCubePath = "assets/bundled/prefabs/modding/cubes/concrete_cube.prefab";
    static readonly (int di, int dj)[] DgDirs = { (0, 1), (1, 0), (0, -1), (-1, 0) };   // N E S W (game flag order north, east, south, west)
    static readonly string[] DgSetNames = { "Halloween mine tunnels", "Christmas tunnels", "Sewer tunnels" };

    sealed partial class DgSettings
    {
        public int Set, W = 24, H = 24, Entrances = 2, Seed = 12345, SewerEnd;   // SewerEnd 0 end piece, 1 concrete cube
        public float Density = 0.85f, Branching = 0.5f, Loops = 0.15f, DeadEnds = 0.5f;
        public float X, Z, Height; public bool HeightAbsolute, Group = true;
        public int Ladders, BigRooms, BigRoomType, BuildRooms, BuildW = 2, BuildL = 3, RoomMat; public float BuildH = 4f; public bool FitDepth = true, Triggers;   // sewer extras (SewerExtras.cs)
        public DgSettings Clone() => (DgSettings)MemberwiseClone();
    }
    sealed partial class DgLayout
    {
        public int W, H; public readonly Dictionary<(int, int), int> Mask = new(); public readonly HashSet<(int, int)> Entrance = new();
        public int DeadEnds, Loops, Junctions;
        public float? FloorY; public int Exposed; public readonly List<DgRoom> Rooms = new(); public readonly List<DgLadder> Ladders = new(); public readonly List<string> Warnings = new();
        public readonly HashSet<((int, int), int)> Sockets = new(); public readonly Dictionary<(int, int), float> CellTop = new(), CellBottom = new();
    }
    sealed class DgItem { public string Path; public Vector3 Pos; public int Yaw; public Vector3 Scale = Vector3.One; public (int, int) Cell; public GQuat? URot; }
    sealed class DgPiece { public string Path; public int Mask; public bool Entrance; }
    sealed class DgSewerPiece { public string Path; public int Mask; public Vector3 Centre; }   // Centre = cell centre in the piece's local space

    readonly Dictionary<int, List<DgPiece>> _dgSets = new();
    List<DgSewerPiece> _dgSewer;
    GAABB? _dgCubeBox;

    static float DgSpacing(int set) => set == 2 ? 6f : 12f;
    static int DgRotMask(int mask, int k) { int r = 0; for (int d = 0; d < 4; d++) if ((mask & (1 << d)) != 0) r |= 1 << ((d + k) & 3); return r; }
    static int DgBits(int m) => (m & 1) + ((m >> 1) & 1) + ((m >> 2) & 1) + ((m >> 3) & 1);
    // Unity yaw of k*90°: +Z (north) turns to +X (east), so direction d → d+k
    static Vector3 DgRotY(Vector3 v, int k) { for (int i = 0; i < (k & 3); i++) v = new Vector3(v.Z, v.Y, -v.X); return v; }

    // ---- piece catalogues ----
    List<DgPiece> DgCells(int set)
    {
        if (_dgSets.TryGetValue(set, out var have)) return have;
        var res = new List<DgPiece>();
        string folder = DgRoot + (set == 1 ? "xmastunnels/" : "minetunnels/");
        if (bundles != null)
            foreach (var path in pool.Paths.Where(p => p.StartsWith(folder, System.StringComparison.OrdinalIgnoreCase) && p.EndsWith(".prefab") && p.IndexOf('/', folder.Length) < 0).OrderBy(p => p))
            {
                var f = FindMBFields(ResolveDataGo(path), "ProceduralDungeonCell");
                if (f == null) continue;
                int m = (ToInt(f, "north") != 0 ? 1 : 0) | (ToInt(f, "east") != 0 ? 2 : 0) | (ToInt(f, "south") != 0 ? 4 : 0) | (ToInt(f, "west") != 0 ? 8 : 0);
                res.Add(new DgPiece { Path = path, Mask = m, Entrance = ToInt(f, "entrance") != 0 });
            }
        GD.Print($"[dungeon] {DgSetNames[set]}: {res.Count} cell prefabs");
        if (res.Count > 0) _dgSets[set] = res;
        return res;
    }

    // Game rule: first prefab whose flags match. Two Christmas entrances carry the same flags; the one whose name
    // ends in the side letters (…_exit_n) wins, the other one's model points the other way.
    static DgPiece DgPick(List<DgPiece> cells, int mask, bool entrance)
    {
        var c = cells.Where(p => p.Mask == mask && p.Entrance == entrance).ToList();
        if (c.Count <= 1) return c.FirstOrDefault();
        string letters = string.Concat(Enumerable.Range(0, 4).Where(d => (mask & (1 << d)) != 0).Select(d => "nesw"[d]));
        return c.FirstOrDefault(p => System.IO.Path.GetFileNameWithoutExtension(p.Path).EndsWith("_" + letters)) ?? c[0];
    }

    List<DgSewerPiece> DgSewerPieces()
    {
        if (_dgSewer != null) return _dgSewer;
        // measured from the models: tunnels start at their origin and run along -X; junctions are centred
        _dgSewer = new List<DgSewerPiece>
        {
            new() { Path = DgSewerRoot + "sewer_tunnel_junction_600x600.prefab", Mask = 15, Centre = Vector3.Zero },
            new() { Path = DgSewerRoot + "sewer_tunnel_tjunction_600x600.prefab", Mask = 1 | 2 | 8, Centre = Vector3.Zero },
            new() { Path = DgSewerRoot + "sewer_tunnel_600.prefab", Mask = 2 | 8, Centre = new Vector3(-3, 0, 0) },
            new() { Path = DgSewerRoot + "sewer_tunnel_bend_600x600.prefab", Mask = 1 | 2, Centre = new Vector3(-3, 0, 0) },
            new() { Path = DgSewerRoot + "sewer_tunnel_600_end.prefab", Mask = 2, Centre = new Vector3(-3, 0, 0) },
        };
        _dgSewer.RemoveAll(p => ResolveDataGo(p.Path) == null);
        return _dgSewer;
    }

    GAABB DgCubeBox()
    {
        if (_dgCubeBox is GAABB b) return b;
        var go = ResolveDataGo(DgCubePath);
        var node = go == null ? null : PlacePrefabXf(go, DgCubePath, GTransform.Identity);
        b = node != null ? LocalBounds(node) : new GAABB(new Vector3(-0.5f, 0, -0.5f), Vector3.One);
        node?.QueueFree();
        if (b.Size.X < 0.01f || b.Size.Y < 0.01f || b.Size.Z < 0.01f) b = new GAABB(new Vector3(-0.5f, 0, -0.5f), Vector3.One);
        b = new GAABB(new Vector3(b.Position.X, b.Position.Y, -b.End.Z), b.Size);   // Unity space
        _dgCubeBox = b;
        return b;
    }

    // ---- maze ----
    static DgLayout DgGenerate(DgSettings s)
    {
        var L = new DgLayout { W = System.Math.Clamp(s.W, 2, 400), H = System.Math.Clamp(s.H, 2, 400) };
        int W = L.W, H = L.H;
        var rnd = new System.Random(s.Seed);
        var m = L.Mask;
        bool In((int, int) c) => c.Item1 >= 0 && c.Item2 >= 0 && c.Item1 < W && c.Item2 < H;
        void Link((int, int) a, int d)
        {
            var b = (a.Item1 + DgDirs[d].di, a.Item2 + DgDirs[d].dj);
            m[a] = (m.TryGetValue(a, out var ma) ? ma : 0) | (1 << d);
            m[b] = (m.TryGetValue(b, out var mb) ? mb : 0) | (1 << ((d + 2) & 3));
        }
        // growing tree: newest cell = long winding corridors, random cell = many short branches
        int target = System.Math.Max(2, (int)System.Math.Round(W * H * System.Math.Clamp(s.Density, 0.05f, 1f)));
        var start = (W / 2, H / 2);
        m[start] = 0;
        var active = new List<(int, int)> { start };
        var dirs = new List<int>(4);
        while (active.Count > 0 && m.Count < target)
        {
            int idx = rnd.NextDouble() < s.Branching ? rnd.Next(active.Count) : active.Count - 1;
            var c = active[idx];
            dirs.Clear();
            for (int d = 0; d < 4; d++) { var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj); if (In(n) && !m.ContainsKey(n)) dirs.Add(d); }
            if (dirs.Count == 0) { active.RemoveAt(idx); continue; }
            int dd = dirs[rnd.Next(dirs.Count)];
            Link(c, dd);
            active.Add((c.Item1 + DgDirs[dd].di, c.Item2 + DgDirs[dd].dj));
        }
        // loops: open walls between neighbouring corridors
        if (s.Loops > 0)
            foreach (var c in m.Keys.OrderBy(k => k.Item2).ThenBy(k => k.Item1).ToList())
                for (int d = 0; d < 2; d++)   // north + east: each wall once
                {
                    var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj);
                    if ((m[c] & (1 << d)) != 0 || !m.ContainsKey(n)) continue;
                    if (rnd.NextDouble() < s.Loops) { Link(c, d); L.Loops++; }
                }
        // dead ends: keep the asked share; the others join another corridor next to them, or are cut off
        if (s.DeadEnds < 1f)
        {
            var ends = m.Where(kv => DgBits(kv.Value) == 1).Select(kv => kv.Key).OrderBy(k => k.Item2).ThenBy(k => k.Item1).ToList();
            foreach (var c in ends)
            {
                if (!m.TryGetValue(c, out var mc) || DgBits(mc) != 1 || rnd.NextDouble() < s.DeadEnds) continue;
                dirs.Clear();
                for (int d = 0; d < 4; d++) { var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj); if ((mc & (1 << d)) == 0 && m.ContainsKey(n)) dirs.Add(d); }
                if (dirs.Count > 0) { Link(c, dirs[rnd.Next(dirs.Count)]); L.Loops++; continue; }
                // cut the corridor back to the next junction
                var cur = c;
                while (m.TryGetValue(cur, out var mm) && DgBits(mm) == 1 && m.Count > 2)
                {
                    int d = System.Numerics.BitOperations.TrailingZeroCount(mm);
                    var n = (cur.Item1 + DgDirs[d].di, cur.Item2 + DgDirs[d].dj);
                    m.Remove(cur);
                    m[n] &= ~(1 << ((d + 2) & 3));
                    cur = n;
                }
            }
        }
        // entrances: one cell outside the grid edge, joined to a corridor on the edge (the game's entrance cell
        // has one open side towards the dungeon; its tunnel leads away from the grid)
        DgCarveRooms(s, L, rnd);
        if (s.Entrances > 0 && s.Set != 2)
        {
            var cand = new List<((int, int) c, int d)>();
            foreach (var c in m.Keys)
                for (int d = 0; d < 4; d++) { var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj); if (!In(n)) cand.Add((c, d)); }
            cand = cand.OrderBy(t => t.c.Item2).ThenBy(t => t.c.Item1).ThenBy(t => t.d).ToList();
            var chosen = new List<(int, int)>();
            for (int e = 0; e < s.Entrances && cand.Count > 0; e++)
            {
                // spread out: best of a few random tries by distance to the entrances already chosen
                (int, int) bestC = default; int bestD = 0; float bestScore = -1;
                for (int t = 0; t < 12; t++)
                {
                    var (c, d) = cand[rnd.Next(cand.Count)];
                    var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj);
                    if (m.ContainsKey(n)) continue;
                    float sc = chosen.Count == 0 ? 1 : chosen.Min(o => (float)System.Math.Abs(o.Item1 - n.Item1) + System.Math.Abs(o.Item2 - n.Item2));
                    if (sc > bestScore) { bestScore = sc; bestC = c; bestD = d; }
                }
                if (bestScore < 0) break;
                Link(bestC, bestD);
                var en = (bestC.Item1 + DgDirs[bestD].di, bestC.Item2 + DgDirs[bestD].dj);
                L.Entrance.Add(en); chosen.Add(en);
            }
        }
        foreach (var kv in m)
        {
            if (L.Entrance.Contains(kv.Key)) continue;
            int b = DgBits(kv.Value);
            if (b == 1) L.DeadEnds++; else if (b >= 3) L.Junctions++;
        }
        return L;
    }

    Vector3 DgOrigin(DgSettings s, DgLayout L)
    {
        float sp = DgSpacing(s.Set);
        float y = DgClampY(L, L.FloorY ?? (s.HeightAbsolute ? s.Height : SampleTerrain(s.X, -s.Z) + s.Height));   // gen35: DungeonUnderground.cs
        return new Vector3(s.X - (L.W - 1) * sp * 0.5f, y, s.Z - (L.H - 1) * sp * 0.5f);
    }

    Vector3 DgCellPos(DgSettings s, DgLayout L, (int, int) c) => DgOrigin(s, L) + new Vector3(c.Item1, 0, c.Item2) * DgSpacing(s.Set);

    // Prefabs for a layout (Unity space). missing = cells no piece fits (none with the game's sets).
    List<DgItem> DgPlan(DgSettings s, DgLayout L, out int missing)
    {
        missing = 0;
        var items = new List<DgItem>();
        DgPrepare(s, L);
        var o = DgOrigin(s, L);
        float sp = DgSpacing(s.Set);
        if (s.Set < 2)
        {
            var cells = DgCells(s.Set);
            foreach (var kv in L.Mask.OrderBy(k => k.Key.Item2).ThenBy(k => k.Key.Item1))
            {
                var pc = DgPick(cells, kv.Value, L.Entrance.Contains(kv.Key));
                if (pc == null) { missing++; continue; }
                items.Add(new DgItem { Path = pc.Path, Pos = o + new Vector3(kv.Key.Item1, 0, kv.Key.Item2) * sp, Cell = kv.Key });
            }
            return items;
        }
        var pieces = DgSewerPieces();
        var cube = DgCubeBox();
        foreach (var kv in L.Mask.OrderBy(k => k.Key.Item2).ThenBy(k => k.Key.Item1))
        {
            var cp = o + new Vector3(kv.Key.Item1, 0, kv.Key.Item2) * sp;
            int mask = kv.Value;
            bool capEnd = DgBits(mask) == 1 && (s.SewerEnd == 1 || DgEndBlocked(L, kv.Key, (System.Numerics.BitOperations.TrailingZeroCount(mask) + 2) & 3));   // an end piece overshoots its cell by 0.43 m
            if (capEnd) mask |= 1 << ((System.Numerics.BitOperations.TrailingZeroCount(mask) + 2) & 3);   // straight through, cube on the far end
            DgSewerPiece best = null; int bk = 0;
            foreach (var p in pieces)
                for (int k = 0; k < 4 && best == null; k++)
                    if (DgRotMask(p.Mask, k) == mask) { best = p; bk = k; }
            if (best == null) { missing++; continue; }
            items.Add(new DgItem { Path = best.Path, Pos = cp - DgRotY(best.Centre, bk), Yaw = bk * 90, Cell = kv.Key });
            // close every tube end that leads nowhere with a concrete cube (dead-end caps, entrances' outer side)
            for (int d = 0; d < 4; d++)
            {
                if ((mask & (1 << d)) == 0 || (kv.Value & (1 << d)) != 0 && (L.Mask.ContainsKey((kv.Key.Item1 + DgDirs[d].di, kv.Key.Item2 + DgDirs[d].dj)) || L.Sockets.Contains((kv.Key, d)) || L.StubSide(kv.Key, d))) continue;
                var dir = new Vector3(DgDirs[d].di, 0, DgDirs[d].dj);
                var size = new Vector3(4.6f, 4.9f, 0.5f);   // across, up, along (covers the 4.5 m tube; narrow enough to clear a big room next door)
                if (d == 1 || d == 3) size = new Vector3(size.Z, size.Y, size.X);
                var sc = new Vector3(size.X / cube.Size.X, size.Y / cube.Size.Y, size.Z / cube.Size.Z);
                var centre = cp + dir * (sp * 0.5f - 0.25f) + new Vector3(0, 2.25f, 0);   // inside its own cell: never into the next one (another cap, a room)
                var boxCentre = cube.GetCenter() * sc;
                items.Add(new DgItem { Path = DgCubePath, Pos = centre - boxCentre, Scale = sc, Cell = kv.Key });
            }
        }
        DgPlanExtras(s, L, o, items);
        return items;
    }

    static GQuat DgUnityYaw(int deg) { float h = Mathf.DegToRad(deg) * 0.5f; return new GQuat(0, Mathf.Sin(h), 0, Mathf.Cos(h)); }

    // Place the plan as one undo step (co-op picks it up from the undo stack like any placement).
    async Task<string> DgBuild(DgSettings s, bool ui)
    {
        if (world == null || bundles == null) return "no map";
        if (MapLoading) return "not built: the map is still loading; build it when it has finished";   // gen41
        var L = DgGenerate(s);
        s = s.Clone(); var items = DgSafePlan(s, L, out int missing);   // gen35: under the ground, clear of other prefabs
        if (items.Count == 0) return DungeonShapeCheckEmpty(L);   // dungeon47: no cell fits here (was placed unchecked)
        if (ManholeClearanceProcNoEntrance(s, L) is string ne) return ne;   // clear50 (ManholeClearance.cs): procedural sewers need an entrance
        var ops = new List<IUndoable>();
        var made = new List<Inst>();
        int gid = s.Group ? ++_groupCounter : 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Busy b = ui ? BusyBegin($"Building dungeon ({items.Count} prefabs)", true) : null;
        try
        {
            if (!await DgPlaceItems(items, gid, b, ui, ops, made)) return "cancelled — nothing placed";
            var snap = TsBeginAround(L.Ladders.Select(l => l.Shaft), 24f);   // gen41: manholes flatten the ground → settle what it leaves floating
            DgTerrainOps(L, DgOrigin(s, L), ops);
            _dgSettled = TsSettle(snap, made.ToHashSet(), ops);
            _dgCleared = EntranceClearanceClear(made, made.ToHashSet(), ops);   // gen45 (EntranceClearance.cs): nothing left over the manholes
            if (items.Any(i => IsTriggerVolume(i.Path))) { RebuildWaterCullVolumes(); BuildWaterMesh(); }
            if (gid != 0 && made.Count > 1) _customGroupNames[gid] = s.Set == 2 ? "sewer" : "dungeon";
            if (ops.Count > 0) Push(new CompositeOp($"{(s.Set == 2 ? "sewer" : "dungeon")} ({ops.Count} prefabs)", ops));
            _dgLastBuilt = made; _dgLastPlan = items; _dgLastLayout = L;
        }
        finally { if (ui) { PerfWarmDone(); BusyEnd(b); } }
        string r = $"placed {made.Count} prefabs: {L.Mask.Count} cells, {L.Junctions} junctions, {L.DeadEnds} dead ends{(s.Set == 2 ? "" : $", {L.Entrance.Count} entrances")}{(missing > 0 ? $", {missing} cells without a piece" : "")}{DgExtrasSummary(L)}{(_dgSettled.del + _dgSettled.mov > 0 ? $", {_dgSettled.del} prefabs left floating or buried removed{(_dgSettled.mov > 0 ? $", {_dgSettled.mov} moved with the ground" : "")}" : "")}{(_dgCleared > 0 ? $", {_dgCleared} rocks / plants cleared from the manholes" : "")} in {sw.ElapsedMilliseconds} ms";
        r += DungeonShapeCheckNote(made, s);   // dungeon47: final check of the placed pieces by their meshes
        GD.Print("[dungeon] " + r);
        return r;
    }

    // Places the items (Unity-space pivot + yaw + scale) as new map prefabs; ops/made receive one PlaceOp / Inst each.
    // Shared with the cave generator (CaveGenerator.cs). Returns false when cancelled (nothing is left on the map).
    async Task<bool> DgPlaceItems(List<DgItem> items, int gid, Busy b, bool ui, List<IUndoable> ops, List<Inst> made)
    {
        if (ui) { await BusyFrames(2); await GridWarmAsync(b, items.Select(i => i.Path).Distinct().ToList(), 0, items.Count); }
        int done = 0;
        foreach (var it in items)
        {
            if (b?.Cancelled ?? false) break;
            done++;
            var go = ResolveDataGo(it.Path);
            if (go == null) continue;
            var xf = UnityToGodotXf(it.Pos, it.URot ?? DgUnityYaw(it.Yaw));
            if (it.Scale != Vector3.One) xf.Basis = xf.Basis.ScaledLocal(it.Scale);
            var node = PlacePrefabXf(go, it.Path, xf);
            if (node == null) continue;
            world.AddChild(node);
            uint id = pathToId.TryGetValue(it.Path, out var pid) ? pid : (pool.TryGetId(it.Path) ?? 0u);
            var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = it.Path, Modified = true, GroupId = gid };
            instances.Add(ins); _newPlacements.Add(it.Path); made.Add(ins);
            ops.Add(new PlaceOp(this, ins, world));
            if (ui && (done & 7) == 0) { BusyReport(b, done / (float)items.Count, $"{done} / {items.Count}"); await BusyYield(b); }
            if (_placeMemLimit > 0 && (done & 7) == 0 && MemPrivateBytes() > _placeMemLimit) { _placeMemHit = true; break; }   // gen41 memory guard (CaveMemory.cs)
        }
        if (!(b?.Cancelled ?? false) && !_placeMemHit) return true;
        foreach (var ins in made)
        {
            instances.Remove(ins); _newPlacements.Remove(ins.NewPath);
            if (GodotObject.IsInstanceValid(ins.Node)) { ins.Node.GetParent()?.RemoveChild(ins.Node); ins.Node.QueueFree(); }
        }
        made.Clear(); ops.Clear();
        return false;
    }

    List<Inst> _dgLastBuilt = new();
    (int del, int mov) _dgSettled;
    long _placeMemLimit; bool _placeMemHit;
}
