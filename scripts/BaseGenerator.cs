using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Random raidable bases (v0.14, CopyPaste Editor ▸ Generate…). A seed and a difficulty give a whole base as a CopyPaste file
// that opens in the editor, like Raidable Bases II's procedural generator: a grid of square foundations split into rooms
// (entrance, utility, loot and core rooms), one locked door between rooms along a random spanning tree so the core sits
// deepest (raid depth), a U-stair well between the floors, a honeycomb ring of triangle foundations on the harder tiers,
// embrasure windows, a flat roof with a low wall, then turrets, shotgun traps, flame turrets, SAM sites and landmines, the tool
// cupboard in the core and loot boxes in the loot rooms, all graded and sized like the example bases of each tier (easy: a few
// stone foundations with shotgun traps; nightmare: 100+ armored foundations with dozens of turrets).
// Geometry is the game's (measured on the example bases): 3 m cells, walls on the cell edges at the floor's height (yaw =
// outward direction − 90°), doors at their doorway's pivot, triangle foundations pivoted on the shared edge, deployables
// 0.1 m above the block they stand on.
public partial class Main
{
    const string BgFound = "assets/prefabs/building core/foundation/foundation.prefab", BgFoundTri = "assets/prefabs/building core/foundation.triangle/foundation.triangle.prefab";
    const string BgFloor = "assets/prefabs/building core/floor/floor.prefab", BgFloorTri = "assets/prefabs/building core/floor.triangle/floor.triangle.prefab";
    const string BgWall = "assets/prefabs/building core/wall/wall.prefab", BgDoorway = "assets/prefabs/building core/wall.doorway/wall.doorway.prefab";
    const string BgFrame = "assets/prefabs/building core/wall.frame/wall.frame.prefab", BgWindow = "assets/prefabs/building core/wall.window/wall.window.prefab";
    const string BgLow = "assets/prefabs/building core/wall.low/wall.low.prefab", BgStairs = "assets/prefabs/building core/stairs.u/block.stair.ushape.prefab";
    const string BgDoorMetal = "assets/prefabs/building/door.hinged/door.hinged.metal.prefab", BgDoorHqm = "assets/prefabs/building/door.hinged/door.hinged.toptier.prefab";
    const string BgDoorWood = "assets/prefabs/building/door.hinged/door.hinged.wood.prefab";
    const string BgGarage = "assets/prefabs/building/wall.frame.garagedoor/wall.frame.garagedoor.prefab", BgEmbrasure = "assets/prefabs/building/wall.window.embrasure/shutter.metal.embrasure.b.prefab";
    const string BgTurret = "assets/prefabs/npc/autoturret/autoturret_deployed.prefab", BgGunTrap = "assets/prefabs/deployable/single shot trap/guntrap.deployed.prefab";
    const string BgFlame = "assets/prefabs/npc/flame turret/flameturret.deployed.prefab", BgSam = "assets/prefabs/npc/sam_site_turret/sam_site_turret_deployed.prefab";
    const string BgMine = "assets/prefabs/deployable/landmine/landmine.prefab", BgBoxL = "assets/prefabs/deployable/large wood storage/box.wooden.large.prefab";
    const string BgBoxS = "assets/prefabs/deployable/woodenbox/woodbox_deployed.prefab", BgTc = "assets/prefabs/deployable/tool cupboard/cupboard.tool.deployed.prefab";
    const string BgFurnace = "assets/prefabs/deployable/furnace/furnace.prefab", BgBench1 = "assets/prefabs/deployable/tier 1 workbench/workbench1.deployed.prefab";
    const string BgBench2 = "assets/prefabs/deployable/tier 2 workbench/workbench2.deployed.prefab", BgBench3 = "assets/prefabs/deployable/tier 3 workbench/workbench3.deployed.prefab";
    const string BgLight = "assets/prefabs/deployable/ceiling light/ceilinglight.deployed.prefab";
    const string BgGenerator = "assets/prefabs/deployable/playerioents/generators/generator.small.prefab", BgSwitch = "assets/prefabs/deployable/playerioents/simpleswitch/switch.prefab";
    const string BgBranch = "assets/prefabs/deployable/playerioents/gates/branch/electrical.branch.deployed.prefab";

    public sealed class BgOpts
    {
        public int Diff = 1, Seed, Floors, W, D;   // 0 = by difficulty
        public int Honeycomb = -1;                 // -1 by difficulty, 0 off, 1 on
        public bool Loot = true, Arm = true, Locks = true;
        public int Gun = -1;                       // CbeTurretGuns index, -1 by difficulty
        public string Code;
    }

    // per difficulty: cells (w range, d range), floors range, outer / core grade, door, garage entrance, honeycomb chance,
    // turrets, shotgun traps, flame turrets, SAM sites, landmines, large boxes, room size max
    static readonly (int w0, int w1, int d0, int d1, int f0, int f1, int gOut, int gCore, string door, bool garage, float honey, int t0, int t1, int g0, int g1, int fl0, int fl1, int s0, int s1, int m0, int m1, int b0, int b1, int room)[] BgTier =
    {
        (2, 3, 2, 2, 1, 1, 2, 2, BgDoorMetal, false, 0.5f, 0, 0, 4, 6, 0, 0, 0, 0, 0, 0, 4, 4, 2),
        (3, 4, 2, 3, 2, 2, 2, 3, BgDoorHqm, true, 0.6f, 4, 6, 6, 10, 0, 1, 0, 1, 0, 0, 4, 6, 3),
        (4, 5, 3, 4, 3, 4, 4, 4, BgDoorHqm, true, 1f, 12, 22, 10, 18, 0, 1, 1, 1, 0, 0, 4, 8, 4),
        (5, 6, 4, 5, 4, 5, 4, 4, BgDoorHqm, true, 1f, 20, 40, 15, 25, 1, 3, 1, 2, 0, 4, 10, 16, 4),
        (6, 7, 5, 6, 4, 5, 4, 4, BgDoorHqm, true, 1f, 25, 40, 15, 25, 2, 6, 2, 3, 4, 10, 14, 20, 4),
    };
    static readonly int[] BgGunByDiff = { 6, 5, 0, 1, 2 };   // Python, Thompson, AK, LR-300, M249

    // ================================================================ dialog
    void BgShowDialog()
    {
        var (win, body, btns) = TerrainSetupDialog("BgGen", "Generate a Raidable Base", 620);
        body.AddChild(new Label { Text = "A random base for a Raidable Bases difficulty: rooms behind locked doors with the loot and tool cupboard deepest inside, honeycomb, turrets, traps and loot sized like real bases of that tier. The same seed always gives the same base. It opens in the CopyPaste Editor to change and save.", AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(1, 1, 1, 0.7f) });
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 10); g.AddThemeConstantOverride("v_separation", 6);
        body.AddChild(g);
        T Row<T>(string label, T c, string tip) where T : Control { g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; c.TooltipText = tip; g.AddChild(c); return c; }
        var diff = Row("Difficulty", new OptionButton(), "Easy … Nightmare, like Raidable Bases' tiers");
        foreach (var n in CbeDiffNames) diff.AddItem(n);
        diff.Selected = 1;
        var seedRow = new HBoxContainer(); seedRow.AddThemeConstantOverride("separation", 6);
        var seed = new SpinBox { MinValue = int.MinValue, MaxValue = int.MaxValue, Value = new Random().Next(1, 999999), Rounded = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        seedRow.AddChild(seed);
        var dice = new Button { Text = "Random", FocusMode = Control.FocusModeEnum.None }; dice.Pressed += () => seed.Value = new Random().Next(1, 999999);
        seedRow.AddChild(dice);
        Row("Seed", seedRow, "Same seed + same settings = the same base");
        var floors = Row("Floors", new SpinBox { MinValue = 0, MaxValue = 8, Value = 0, Rounded = true }, "0 = by difficulty");
        var w = Row("Width (cells)", new SpinBox { MinValue = 0, MaxValue = 12, Value = 0, Rounded = true }, "Square foundations across (3 m each), 0 = by difficulty");
        var d = Row("Depth (cells)", new SpinBox { MinValue = 0, MaxValue = 12, Value = 0, Rounded = true }, "Square foundations deep, 0 = by difficulty");
        var honey = Row("Honeycomb", new OptionButton(), "A ring of triangle foundations and walls round the base");
        honey.AddItem("By difficulty"); honey.AddItem("Off"); honey.AddItem("On");
        var gun = Row("Turret gun", new OptionButton(), "What the auto turrets hold");
        gun.AddItem("By difficulty"); foreach (var t in CbeTurretGuns) gun.AddItem(t.name);
        var loot = new CheckBox { Text = "Fill the boxes with loot (off: empty boxes, a template for Raidable Bases' own loot tables)", ButtonPressed = true };
        body.AddChild(loot);
        var arm = new CheckBox { Text = "Arm turrets and traps (gun, ammo, fuel, rockets)", ButtonPressed = true };
        body.AddChild(arm);
        var locks = new CheckBox { Text = "Code locks on every door (one random code)", ButtonPressed = true };
        body.AddChild(locks);
        var info = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(0.75f, 0.9f, 1f) };
        body.AddChild(info);
        StartScreenBtn(btns, "Cancel", () => win.Visible = false);
        StartScreenBtn(btns, "Generate", () =>
        {
            var o = new BgOpts { Diff = diff.Selected, Seed = (int)seed.Value, Floors = (int)floors.Value, W = (int)w.Value, D = (int)d.Value, Honeycomb = honey.Selected - 1, Gun = gun.Selected - 1, Loot = loot.ButtonPressed, Arm = arm.ButtonPressed, Locks = locks.ButtonPressed };
            win.Visible = false;
            CbeRunGuarded(() => _ = BgGenerateAndOpen(o));
        }, true);
        win.Visible = true;
    }

    public async System.Threading.Tasks.Task<string> BgGenerateAndOpen(BgOpts o)
    {
        var root = BgGenerate(o, out string summary);
        string name = $"raid{CbeDiffNames[Math.Clamp(o.Diff, 0, 4)].ToLowerInvariant()}_{o.Seed}";
        string r = await CbeOpenJson(root, null, name);
        if (!r.StartsWith("ok") || _cbe == null) return r;
        _undoStack.Clear(); _undoTop = 0; _cbe.SavedUndo = -1;   // the generated base is the start of its history (not saved yet)
        if (_cbeDiff != null) _cbeDiff.Selected = Math.Clamp(o.Diff, 0, 4);
        if (_cbeCode != null && o.Code != null) _cbeCode.Text = o.Code;
        CbeMsg(summary);
        return $"ok {name} | {summary}";
    }

    // ================================================================ generator
    sealed class BgRoom { public int Id, Level; public List<(int i, int j)> Cells = new(); public int Depth = -1; public string Kind = "room"; }

    public JsonObject BgGenerate(BgOpts o, out string summary)
    {
        var rng = new Random(o.Seed);
        int df = Math.Clamp(o.Diff, 0, 4);
        var T = BgTier[df];
        int W = o.W > 0 ? o.W : rng.Next(T.w0, T.w1 + 1), D = o.D > 0 ? o.D : rng.Next(T.d0, T.d1 + 1);
        if (D > W) (W, D) = (D, W);
        int F = o.Floors > 0 ? o.Floors : rng.Next(T.f0, T.f1 + 1);
        bool honey = o.Honeycomb == 1 || (o.Honeycomb < 0 && rng.NextDouble() < T.honey);
        string code = o.Code ??= rng.Next(0, 10000).ToString("0000", CultureInfo.InvariantCulture);
        var ents = new JsonArray();
        var ci = CultureInfo.InvariantCulture;
        int nFound = 0, nTri = 0, nWall = 0, nDoor = 0, nTur = 0, nTrap = 0, nFlame = 0, nSam = 0, nMine = 0, nBox = 0;
        JsonObject Add(string prefab, float x, float y, float z, float yawDeg, int grade = -1, float pitch = 0f, float roll = 0f)
        {
            float yaw = Mathf.PosMod(yawDeg, 360f);
            var e = new JsonObject
            {
                ["prefabname"] = prefab, ["skinid"] = 0, ["flags"] = new JsonObject(),
                ["pos"] = new JsonObject { ["x"] = x.ToString("R", ci), ["y"] = y.ToString("R", ci), ["z"] = z.ToString("R", ci) },
                ["rot"] = new JsonObject { ["x"] = Mathf.DegToRad(pitch).ToString("R", ci), ["y"] = Mathf.DegToRad(yaw).ToString("R", ci), ["z"] = Mathf.DegToRad(roll).ToString("R", ci) },
            };
            if (grade >= 0) e["grade"] = grade;
            if (!BgIsBlock(prefab)) e["items"] = new JsonArray();
            ents.Add(e);
            return e;
        }
        // Unity yaw ψ: local +z → (sin ψ, cos ψ)
        static (float x, float z) Dir(float deg) { float r = Mathf.DegToRad(deg); return (Mathf.Sin(r), Mathf.Cos(r)); }
        static (float x, float z) Rot(float x, float z, float deg) { float r = Mathf.DegToRad(deg), c = Mathf.Cos(r), s = Mathf.Sin(r); return (x * c + z * s, -x * s + z * c); }
        float Cx(int i) => (i - (W - 1) * 0.5f) * 3f;
        float Cz(int j) => (j - (D - 1) * 0.5f) * 3f;
        bool In(int i, int j) => i >= 0 && j >= 0 && i < W && j < D;
        int[] DI = { 0, 1, 0, -1 }, DJ = { 1, 0, -1, 0 };   // edge e: direction 0 = +z (yaw 0), 1 = +x (90), 2 = −z (180), 3 = −x (270)

        // ---- rooms: binary splits of the grid (same on every floor, so walls stand on walls)
        var roomOf = new int[W, D];
        var rects = new List<(int i0, int j0, int i1, int j1)>();
        void Split(int i0, int j0, int i1, int j1)
        {
            int w = i1 - i0 + 1, d = j1 - j0 + 1;
            int max = Math.Max(1, T.room + (rng.NextDouble() < 0.3 ? 1 : 0));
            if (w * d <= max && (w <= 2 && d <= 2 || w * d == 1)) { rects.Add((i0, j0, i1, j1)); return; }
            bool alongI = w > d || (w == d && rng.Next(2) == 0);
            if (alongI && w >= 2) { int c = rng.Next(i0, i1); Split(i0, j0, c, j1); Split(c + 1, j0, i1, j1); }
            else if (d >= 2) { int c = rng.Next(j0, j1); Split(i0, j0, i1, c); Split(i0, c + 1, i1, j1); }
            else rects.Add((i0, j0, i1, j1));
        }
        Split(0, 0, W - 1, D - 1);
        for (int k = 0; k < rects.Count; k++) { var r = rects[k]; for (int i = r.i0; i <= r.i1; i++) for (int j = r.j0; j <= r.j1; j++) roomOf[i, j] = k; }
        int R = rects.Count;
        // stair well: one cell (not on the entrance edge) used on every floor
        var stair = F > 1 ? (rng.Next(W), rng.Next(D)) : (-1, -1);
        // rooms per floor
        var rooms = new List<BgRoom>();
        BgRoom RoomAt(int lv, int i, int j) => rooms[lv * R + roomOf[i, j]];
        for (int lv = 0; lv < F; lv++) for (int k = 0; k < R; k++)
        {
            var rr = new BgRoom { Id = lv * R + k, Level = lv }; var r = rects[k];
            for (int i = r.i0; i <= r.i1; i++) for (int j = r.j0; j <= r.j1; j++) rr.Cells.Add((i, j));
            rooms.Add(rr);
        }
        // ---- doors: a random spanning tree of each floor's rooms; floors join at the stair well
        var doorEdges = new HashSet<(int lv, int i, int j, int e)>();   // canonical (cell, edge e ∈ {0 +z, 1 +x})
        var adj = new Dictionary<int, List<int>>(); foreach (var r in rooms) adj[r.Id] = new List<int>();
        for (int lv = 0; lv < F; lv++)
        {
            // shared edges between rooms
            var shared = new Dictionary<(int, int), List<(int i, int j, int e)>>();
            for (int i = 0; i < W; i++) for (int j = 0; j < D; j++)
                for (int e = 0; e < 2; e++)
                {
                    int ni = i + DI[e], nj = j + DJ[e];
                    if (!In(ni, nj) || roomOf[i, j] == roomOf[ni, nj]) continue;
                    var key = (Math.Min(roomOf[i, j], roomOf[ni, nj]), Math.Max(roomOf[i, j], roomOf[ni, nj]));
                    if (!shared.TryGetValue(key, out var l)) shared[key] = l = new();
                    l.Add((i, j, e));
                }
            var keys = shared.Keys.OrderBy(_ => rng.Next()).ToList();
            var uf = Enumerable.Range(0, R).ToArray();
            int Find(int x) { while (uf[x] != x) x = uf[x] = uf[uf[x]]; return x; }
            foreach (var (a, b) in keys)
            {
                if (Find(a) == Find(b)) continue;
                uf[Find(a)] = Find(b);
                var l = shared[(a, b)]; var pick = l[rng.Next(l.Count)];
                doorEdges.Add((lv, pick.i, pick.j, pick.e));
                adj[lv * R + a].Add(lv * R + b); adj[lv * R + b].Add(lv * R + a);
            }
            if (lv > 0 && stair.Item1 >= 0) { var lo = RoomAt(lv - 1, stair.Item1, stair.Item2); var hi = RoomAt(lv, stair.Item1, stair.Item2); adj[lo.Id].Add(hi.Id); adj[hi.Id].Add(lo.Id); }
        }
        // ---- entrance: an outside edge of a ground floor cell that is not the stair well
        var outside = new List<(int i, int j, int e)>();
        for (int i = 0; i < W; i++) for (int j = 0; j < D; j++) for (int e = 0; e < 4; e++) if (!In(i + DI[e], j + DJ[e]) && (i, j) != stair) outside.Add((i, j, e));
        var ent = outside.Count > 0 ? outside[rng.Next(outside.Count)] : (0, 0, 2);
        var entRoom = RoomAt(0, ent.Item1, ent.Item2);
        // raid depth: doors from the entrance
        var q = new Queue<BgRoom>(); entRoom.Depth = 0; q.Enqueue(entRoom);
        while (q.Count > 0) { var r = q.Dequeue(); foreach (var n in adj[r.Id]) if (rooms[n].Depth < 0) { rooms[n].Depth = r.Depth + (rooms[n].Level != r.Level ? 0 : 1); q.Enqueue(rooms[n]); } }
        foreach (var r in rooms) if (r.Depth < 0) r.Depth = 0;
        entRoom.Kind = "entrance";
        var core = rooms.Where(r => r.Cells.Any(c => c != stair)).OrderByDescending(r => r.Depth).ThenByDescending(r => r.Level).ThenBy(_ => rng.Next()).First();
        core.Kind = "core";
        var loots = rooms.Where(r => r != core && r != entRoom && r.Cells.Any(c => c != stair)).OrderByDescending(r => r.Depth).Take(Math.Max(1, rooms.Count / 3)).ToList();
        foreach (var r in loots) r.Kind = "loot";
        var util = rooms.Where(r => r.Kind == "room" && r.Level == 0).OrderBy(r => r.Depth).FirstOrDefault() ?? (entRoom.Cells.Count > 1 ? entRoom : null);
        if (util != null && util.Kind == "room") util.Kind = "utility";
        int CoreGrade(BgRoom r) => r.Kind is "core" or "loot" ? T.gCore : T.gOut;

        // ---- triangle honeycomb on outside edges (not the entrance)
        var tris = new List<(int i, int j, int e)>();
        if (honey) foreach (var oe in outside) if (oe != ent && (df >= 2 || rng.NextDouble() < 0.6)) tris.Add(oe);
        var triAt = new HashSet<(int, int, int)>(tris);

        // ---- structure
        for (int lv = 0; lv < F; lv++)
        {
            float y = lv * 3f;
            for (int i = 0; i < W; i++) for (int j = 0; j < D; j++)
            {
                var room = RoomAt(lv, i, j);
                int gr = CoreGrade(room);
                if (lv == 0) { Add(BgFound, Cx(i), 0f, Cz(j), 0f, T.gOut); nFound++; }
                else if ((i, j) != stair) Add(BgFloor, Cx(i), y, Cz(j), 0f, gr);
                if ((i, j) == stair && lv < F - 1) Add(BgStairs, Cx(i), y + 0.1f, Cz(j), 90f * rng.Next(4), T.gOut);
                for (int e = 0; e < 4; e++)
                {
                    int ni = i + DI[e], nj = j + DJ[e];
                    float th = e * 90f; var (dx, dz) = Dir(th);
                    float wx = Cx(i) + dx * 1.5f, wz = Cz(j) + dz * 1.5f, wy = th - 90f;
                    if (!In(ni, nj))
                    {
                        // outside wall: entrance, embrasure windows on the upper floors, else a wall
                        if (lv == 0 && (i, j, e) == ent)
                        {
                            if (T.garage) { Add(BgFrame, wx, y, wz, wy, T.gOut); BgLock(Add(BgGarage, wx, y, wz, wy), o.Locks, code); }
                            else { Add(BgDoorway, wx, y, wz, wy, T.gOut); BgLock(Add(T.door, wx, y, wz, wy), o.Locks, code); }
                            nDoor++;
                        }
                        else if (lv > 0 && df >= 2 && !triAt.Contains((i, j, e)) && rng.NextDouble() < 0.18) { Add(BgWindow, wx, y, wz, wy, T.gOut); Add(BgEmbrasure, wx, y, wz, wy); }
                        else Add(BgWall, wx, y, wz, wy, T.gOut);
                        nWall++;
                        continue;
                    }
                    if (e >= 2) continue;   // inside edges once, from the lower cell
                    if (roomOf[i, j] == roomOf[ni, nj]) continue;   // open inside a room
                    var other = RoomAt(lv, ni, nj);
                    int g2 = Math.Max(gr, CoreGrade(other));
                    if (doorEdges.Contains((lv, i, j, e)))
                    {
                        bool garage = T.garage && df >= 3 && rng.NextDouble() < 0.35;
                        if (garage) { Add(BgFrame, wx, y, wz, wy, g2); BgLock(Add(BgGarage, wx, y, wz, wy), o.Locks, code); }
                        else { Add(BgDoorway, wx, y, wz, wy, g2); BgLock(Add(df == 0 && rng.NextDouble() < 0.3 ? BgDoorWood : T.door, wx, y, wz, wy), o.Locks, code); }
                        nDoor++;
                    }
                    else Add(BgWall, wx, y, wz, wy, g2);
                    nWall++;
                }
            }
            // honeycomb triangles: foundation (ground) or floor, walls on the two outer edges
            foreach (var (i, j, e) in tris)
            {
                float th = e * 90f; var (dx, dz) = Dir(th);
                float px = Cx(i) + dx * 1.5f, pz = Cz(j) + dz * 1.5f;
                if (lv == 0) { Add(BgFoundTri, px, 0f, pz, th, T.gOut); nFound++; nTri++; } else Add(BgFloorTri, px, y, pz, th, T.gOut);
                foreach (int side in new[] { -1, 1 })
                {
                    var (ox, oz) = Rot(side * 0.75f, 1.299038f, th);
                    Add(BgWall, px + ox, y, pz + oz, th + side * 60f - 90f, T.gOut); nWall++;
                }
            }
        }
        // ---- roof: floors over everything, a low wall round the edge (medium and up)
        float top = F * 3f;
        for (int i = 0; i < W; i++) for (int j = 0; j < D; j++)
        {
            Add(BgFloor, Cx(i), top, Cz(j), 0f, T.gOut);
            if (df >= 1 && tris.Count == 0)
                for (int e = 0; e < 4; e++)
                    if (!In(i + DI[e], j + DJ[e])) { var (dx, dz) = Dir(e * 90f); Add(BgLow, Cx(i) + dx * 1.5f, top, Cz(j) + dz * 1.5f, e * 90f - 90f, T.gOut); }
        }
        foreach (var (i, j, e) in tris)
        {
            float th = e * 90f; var (dx, dz) = Dir(th);
            float px = Cx(i) + dx * 1.5f, pz = Cz(j) + dz * 1.5f;
            Add(BgFloorTri, px, top, pz, th, T.gOut);
            if (df >= 1) foreach (int side in new[] { -1, 1 }) { var (ox, oz) = Rot(side * 0.75f, 1.299038f, th); Add(BgLow, px + ox, top, pz + oz, th + side * 60f - 90f, T.gOut); }
        }

        // ---- furnishing, like the example bases: almost every turret inside watching a door (~3 m away), about half the shotgun
        // traps hanging from the ceiling (~3 m from a door), flame turrets ~2 m from a door, the tool cupboard right by the core's
        // door, boxes along the walls of the core and loot rooms. Spots: two per solid wall side of a cell, the cell centre, four
        // on the ceiling.
        bool Solid(int lv, int i, int j, int e)
        {
            int ni = i + DI[e], nj = j + DJ[e];
            if (!In(ni, nj)) return !(lv == 0 && (i, j, e) == ent);
            if (roomOf[i, j] == roomOf[ni, nj]) return false;
            int ci0 = e < 2 ? i : ni, cj0 = e < 2 ? j : nj, ce = e < 2 ? e : e - 2;
            return !doorEdges.Contains((lv, ci0, cj0, ce));
        }
        IEnumerable<(int i, int j)> Free(BgRoom r) => r.Cells.Where(c => c != stair);
        // doors of each room (their centre)
        var doorsOf = new Dictionary<int, List<(float x, float z)>>();
        foreach (var r in rooms)
        {
            var l = doorsOf[r.Id] = new();
            foreach (var (i, j) in r.Cells)
                for (int e = 0; e < 4; e++)
                {
                    int ni = i + DI[e], nj = j + DJ[e];
                    bool door = !In(ni, nj) ? r.Level == 0 && (i, j, e) == ent : roomOf[i, j] != roomOf[ni, nj] && doorEdges.Contains((r.Level, e < 2 ? i : ni, e < 2 ? j : nj, e < 2 ? e : e - 2));
                    if (door) { var (dx, dz) = Dir(e * 90f); l.Add((Cx(i) + dx * 1.5f, Cz(j) + dz * 1.5f)); }
                }
        }
        float DoorDist(BgRoom r, float x, float z) => doorsOf[r.Id].Count == 0 ? 3f : doorsOf[r.Id].Min(d => Mathf.Sqrt((d.x - x) * (d.x - x) + (d.z - z) * (d.z - z)));
        float FaceDoor(BgRoom r, float x, float z)
        {
            float best = float.MaxValue, yaw = rng.Next(4) * 90f;
            foreach (var (dxp, dzp) in doorsOf[r.Id]) { float tx = dxp - x, tz = dzp - z, dd = tx * tx + tz * tz; if (dd < best && dd > 0.01f) { best = dd; yaw = Mathf.RadToDeg(Mathf.Atan2(tx, tz)); } }
            return yaw;
        }
        var taken = new HashSet<string>();
        // kinds: 1 against a solid wall (facing into the room), 2 floor centre, 4 ceiling
        (bool ok, float x, float y, float z, float yaw, bool ceil) Spot(BgRoom r, int kinds, float wantDist, float inset)
        {
            var c = new List<(string key, float x, float y, float z, float yaw, bool ceil)>();
            float y0 = r.Level * 3f + 0.1f, yc = r.Level * 3f + 2.96f;
            foreach (var (i, j) in Free(r))
            {
                if ((kinds & 1) != 0)
                    for (int e = 0; e < 4; e++)
                    {
                        if (!Solid(r.Level, i, j, e)) continue;
                        var (dx, dz) = Dir(e * 90f); var (tx, tz) = Dir(e * 90f + 90f);
                        for (int sl = 0; sl < 2; sl++)
                        {
                            float off = sl == 0 ? -0.75f : 0.75f, x = Cx(i) + dx * inset + tx * off, z = Cz(j) + dz * inset + tz * off;
                            c.Add(($"w{r.Level},{i},{j},{e},{sl}", x, y0, z, e * 90f + 180f, false));
                        }
                    }
                if ((kinds & 2) != 0) c.Add(($"c{r.Level},{i},{j}", Cx(i), y0, Cz(j), float.NaN, false));
                if ((kinds & 4) != 0)
                    for (int q = 0; q < 4; q++)
                    {
                        float x = Cx(i) + (q % 2 == 0 ? -0.75f : 0.75f), z = Cz(j) + (q < 2 ? -0.75f : 0.75f);
                        c.Add(($"k{r.Level},{i},{j},{q}", x, yc, z, float.NaN, true));
                    }
            }
            var free = c.Where(t => !taken.Contains(t.key)).ToList();
            if (free.Count == 0) return default;
            var pick = free.OrderBy(t => Mathf.Abs(DoorDist(r, t.x, t.z) - wantDist) + (float)rng.NextDouble() * 0.9f).First();
            taken.Add(pick.key);
            return (true, pick.x, pick.y, pick.z, pick.yaw, pick.ceil);
        }
        var deep = rooms.Where(r => Free(r).Any()).OrderByDescending(r => r.Depth).ThenBy(_ => rng.Next()).ToList();
        var lootRooms = new List<BgRoom> { core }; lootRooms.AddRange(loots.Where(r => Free(r).Any()));
        // tool cupboard by the core's door
        var tcs = Spot(core, 1, 1.3f, 0.95f);
        if (!tcs.ok) tcs = Spot(core, 2, 1.3f, 0f);
        if (!tcs.ok) foreach (var r in deep) { tcs = Spot(r, 3, 1.3f, 0.95f); if (tcs.ok) break; }
        if (tcs.ok) Add(BgTc, tcs.x, tcs.y, tcs.z, float.IsNaN(tcs.yaw) ? FaceDoor(core, tcs.x, tcs.z) : tcs.yaw);
        // utility room: furnace + workbench
        if (util != null)
        {
            var fu = Spot(util, 1, 2.5f, 0.9f); if (fu.ok) Add(BgFurnace, fu.x, fu.y, fu.z, fu.yaw);
            var wb = Spot(util, 1, 2.5f, 0.85f); if (wb.ok) Add(df >= 3 ? BgBench3 : df >= 2 ? BgBench2 : BgBench1, wb.x, wb.y, wb.z, wb.yaw);
        }
        // boxes: a third (at least two) in the core, the rest in the loot rooms, then any deep room
        int boxes = rng.Next(T.b0, T.b1 + 1);
        for (int k = 0, guard = 0; k < boxes && guard < boxes * 8; guard++)
        {
            var r = k < Math.Max(2, boxes / 3) && guard < boxes * 2 ? core : guard < boxes * 5 ? lootRooms[rng.Next(lootRooms.Count)] : deep[rng.Next(deep.Count)];
            var at = Spot(r, 1, 2.2f, 1.02f);
            if (!at.ok) continue;
            Add(df >= 4 && rng.NextDouble() < 0.15 ? BgBoxS : BgBoxL, at.x, at.y, at.z, at.yaw); nBox++; k++;
        }
        // shotgun traps: deeper rooms first, about half on the ceiling (upside down), facing the nearest door
        int traps = rng.Next(T.g0, T.g1 + 1);
        for (int k = 0, guard = 0; k < traps && guard < traps * 6; guard++)
        {
            var r = deep[guard % deep.Count];
            bool ceil = rng.NextDouble() < 0.55;
            var at = Spot(r, ceil ? 4 : 3, 3f, 0.8f);
            if (!at.ok) { at = Spot(r, 7, 3f, 0.8f); if (!at.ok) continue; }
            float yaw = FaceDoor(r, at.x, at.z);
            if (at.ceil) Add(BgGunTrap, at.x, at.y, at.z, yaw, -1, 0f, 180f); else Add(BgGunTrap, at.x, at.y, at.z, yaw);
            nTrap++; k++;
        }
        // flame turrets ~2 m from a door of the core / loot rooms
        int flames = rng.Next(T.fl0, T.fl1 + 1);
        for (int k = 0; k < flames; k++) { var r = k == 0 ? core : lootRooms[rng.Next(lootRooms.Count)]; var at = Spot(r, 3, 1.9f, 0.9f); if (at.ok) { Add(BgFlame, at.x, at.y, at.z, FaceDoor(r, at.x, at.z)); nFlame++; } }
        // auto turrets: nearly all inside watching a door ~3 m away (deeper rooms first), a few on the roof looking out
        int turrets = rng.Next(T.t0, T.t1 + 1);
        int onRoof = df >= 2 ? Math.Max(1, (int)Math.Round(turrets * 0.08)) : 0;
        var turretsAt = new List<(JsonObject e, int lv, float x, float y, float z)>();
        for (int k = 0, guard = 0; k < turrets - onRoof && guard < turrets * 6; guard++)
        {
            var r = deep[guard % deep.Count];
            var at = Spot(r, 3, 3.3f, 0.95f);
            if (!at.ok) continue;
            var t = Add(BgTurret, at.x, at.y, at.z, FaceDoor(r, at.x, at.z));
            turretsAt.Add((t, r.Level, at.x, at.y, at.z)); nTur++; k++;
        }
        var roofSpots = new List<(float x, float z, float yaw)>();
        for (int i = 0; i < W; i++) for (int j = 0; j < D; j++)
            for (int e = 0; e < 4; e++) if (!In(i + DI[e], j + DJ[e])) { var (dx, dz) = Dir(e * 90f); roofSpots.Add((Cx(i) + dx * 0.8f, Cz(j) + dz * 0.8f, e * 90f)); }
        roofSpots = roofSpots.OrderBy(_ => rng.Next()).ToList();
        for (int k = 0; k < Math.Min(onRoof, roofSpots.Count); k++) { var s2 = roofSpots[k]; var t = Add(BgTurret, s2.x, top + 0.1f, s2.z, s2.yaw); turretsAt.Add((t, F, s2.x, top + 0.1f, s2.z)); nTur++; }
        // SAM sites on the roof, away from its edge
        int sams = rng.Next(T.s0, T.s1 + 1);
        var samAt = new List<(JsonObject e, float x, float z)>();
        for (int k = 0; k < sams; k++) { float sx = Cx(rng.Next(W)) + (rng.NextDouble() < 0.5 ? -0.75f : 0.75f), sz = Cz(rng.Next(D)); samAt.Add((Add(BgSam, sx, top + 0.1f, sz, rng.Next(4) * 90f), sx, sz)); nSam++; }

        // ---- power, the examples' layout: small generator (fuelled, on) -> switch (on) -> a chain of electrical branches, one beside
        // each turret: branch out 1 -> turret, out 0 -> the next branch. Three turrets per generator (10 power each of its 40); each
        // SAM site gets a generator of its own (25 power).
        ulong ioNext = 1;
        JsonObject Io(JsonObject e, string prefab, int nIn, int nOut)
        {
            var def = GetIODef(prefab);
            int ni = def?.Inputs.Count ?? nIn, no = def?.Outputs.Count ?? nOut;
            var ins = new JsonArray(); var outs = new JsonArray();
            for (int k = 0; k < ni; k++) ins.Add(new JsonObject { ["connectedID"] = 0, ["connectedToSlot"] = 0, ["niceName"] = def != null ? def.Inputs[k].Name : "", ["type"] = def != null ? def.Inputs[k].Type : 0, ["wireColour"] = 0 });
            for (int k = 0; k < no; k++) outs.Add(new JsonObject { ["connectedID"] = 0, ["connectedToSlot"] = 0, ["niceName"] = def != null ? def.Outputs[k].Name : "", ["type"] = def != null ? def.Outputs[k].Type : 0, ["wireColour"] = 0, ["linePoints"] = new JsonArray() });
            var io = new JsonObject { ["inputs"] = ins, ["outputs"] = outs, ["oldID"] = ioNext++ };
            e["IOEntity"] = io;
            return io;
        }
        JsonObject IoOf(JsonObject e, string prefab, int nIn, int nOut) => e["IOEntity"] as JsonObject ?? Io(e, prefab, nIn, nOut);
        int wires = 0, nGen = 0;
        void Wire(JsonObject a, string pa, int outSlot, JsonObject b, string pb, int inSlot)
        {
            var ia = IoOf(a, pa, 0, 3); var ib = IoOf(b, pb, 1, 1);
            if (ia["outputs"] is not JsonArray oa || outSlot >= oa.Count || ib["inputs"] is not JsonArray ib2 || inSlot >= ib2.Count) return;
            oa[outSlot]["connectedID"] = ib["oldID"].GetValue<ulong>(); oa[outSlot]["connectedToSlot"] = inSlot;
            ib2[inSlot]["connectedID"] = ia["oldID"].GetValue<ulong>(); ib2[inSlot]["connectedToSlot"] = outSlot;
            wires++;
        }
        void On(JsonObject e) => e["flags"] = new JsonObject { ["On"] = true };
        // a generator spot on a level: a free wall spot of a room on that level near (x, z); on the roof: next to the point
        (bool ok, float x, float y, float z, float yaw) GenSpot(int lv, float x, float z)
        {
            if (lv >= F) return (true, x + 1.2f, top + 0.1f, z, 0f);
            foreach (var r in rooms.Where(r => r.Level == lv && Free(r).Any()).OrderBy(r => r.Cells.Min(c => Mathf.Abs(Cx(c.i) - x) + Mathf.Abs(Cz(c.j) - z))))
            {
                var at = Spot(r, 1, 2.5f, 0.95f);
                if (at.ok) return (true, at.x, at.y, at.z, at.yaw);
            }
            return default;
        }
        float FaceOf(JsonObject e) => Mathf.RadToDeg(float.Parse(e["rot"]["y"].ToString(), CultureInfo.InvariantCulture));
        void PowerChain(List<(JsonObject e, string path, float x, float y, float z)> loads, int lv)
        {
            if (loads.Count == 0) return;
            float cx = loads.Average(l => l.x), cz = loads.Average(l => l.z);
            var g = GenSpot(lv, cx, cz);
            if (!g.ok) return;
            var gen = Add(BgGenerator, g.x, g.y, g.z, g.yaw); On(gen); nGen++;
            var (tx, tz) = Dir(g.yaw + 90f);
            var sw = Add(BgSwitch, g.x + tx * 0.9f, g.y + 0.9f, g.z + tz * 0.9f, g.yaw); On(sw);
            Wire(gen, BgGenerator, 0, sw, BgSwitch, 0);
            JsonObject prev = sw; string prevPath = BgSwitch;
            foreach (var l in loads)
            {
                float face = FaceOf(l.e);
                var (rx, rz) = Dir(face + 90f);
                var br = Add(BgBranch, l.x + rx * 0.6f, l.y, l.z + rz * 0.6f, face);
                Io(br, BgBranch, 1, 2)["branchAmount"] = l.path == BgSam ? 25 : 11;
                Wire(prev, prevPath, 0, br, BgBranch, 0);
                Wire(br, BgBranch, 1, l.e, l.path, 0);
                prev = br; prevPath = BgBranch;
            }
        }
        foreach (var lvGroup in turretsAt.GroupBy(t => t.lv))
        {
            var l = lvGroup.OrderBy(t => t.x).ThenBy(t => t.z).ToList();
            for (int k = 0; k < l.Count; k += 3) PowerChain(l.Skip(k).Take(3).Select(t => (t.e, BgTurret, t.x, t.y, t.z)).ToList(), lvGroup.Key);
        }
        foreach (var sm in samAt) PowerChain(new() { (sm.e, BgSam, sm.x, top + 0.1f, sm.z) }, F);
        foreach (var t in turretsAt) On(t.e);
        // landmines on the ground in front of the entrance (the ground is 1 m under the foundations' top)
        int mines = rng.Next(T.m0, T.m1 + 1);
        {
            var (dx, dz) = Dir(ent.Item3 * 90f); var (sx, sz) = Dir(ent.Item3 * 90f + 90f);
            for (int k = 0; k < mines; k++)
            {
                float a = 3.5f + (float)rng.NextDouble() * 6f, b = ((float)rng.NextDouble() - 0.5f) * 8f;
                Add(BgMine, Cx(ent.Item1) + dx * (1.5f + a) + sx * b, -0.95f, Cz(ent.Item2) + dz * (1.5f + a) + sz * b, rng.Next(360)); nMine++;
            }
        }
        // a ceiling light in every room
        foreach (var r in rooms) { var c = Spot(r, 4, 2f, 0f); if (c.ok) Add(BgLight, c.x, c.y, c.z, 0f); }
        // what goes inside: guns, ammo and fuel (Arm), loot in the boxes and the tool cupboard (Loot)
        int armed = 0, filled = 0;
        if (ItemCatalog().Count > 0)
        {
            var lootRng = new Random(o.Seed ^ 0x5bd1e995);
            int gunIx = o.Gun >= 0 ? o.Gun : BgGunByDiff[df];
            foreach (var n in ents)
            {
                if (n is not JsonObject e) continue;
                string pp = e["prefabname"]?.ToString() ?? "";
                var l = new List<CbeItem>();
                if (o.Arm && CbeArmItems(pp, gunIx, df, l) >= 0) { CbeSetItems(e, l); armed++; }
                else if (o.Loot && (pp == BgBoxL || pp == BgBoxS || pp == BgTc)) { CbeSetItems(e, CbeRollLoot(pp, df, lootRng)); filled++; }
            }
        }

        int maxDepth = rooms.Max(r => r.Depth);
        summary = $"{CbeDiffNames[df]} seed {o.Seed}: {W}×{D} cells, {F} floor(s){(honey ? ", honeycomb" : "")}, {R * F} rooms, raid depth {maxDepth} doors to the core; {nFound} foundations ({nTri} triangles), {nWall} walls, {nDoor} doors{(o.Locks ? $" (code {code})" : "")}, {nTur} turrets, {nTrap} shotgun traps, {nFlame} flame turrets, {nSam} SAM sites, {nMine} landmines, {nBox} boxes, {nGen} generators powering them ({wires} wires); {armed} armed, {filled} with loot; {ents.Count} entities";
        GD.Print("[basegen] " + summary);
        var root = CbeEmptyRoot();
        root["entities"] = ents;
        return root;
    }

    static bool BgIsBlock(string p) => p.Contains("/building core/");
    static void BgLock(JsonObject door, bool on, string code) { if (on) door["lock"] = new JsonObject { ["prefabname"] = CbeCodeLock, ["code"] = code }; }

    // bridge checks (GDScript can't await a Task): start, then read DebugLast
    public string DebugLast = "";




}
