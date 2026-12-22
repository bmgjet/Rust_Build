using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Sewer mode extras for the dungeon generator: ladder entrances, the game's big sewer rooms, buildable rooms and the
// trigger volumes that make the pocket playable on a server. Findings (bundles + server code):
//   • sewer_tunnel_300_high_ladder: a 3 m tube running from its origin along -X with a shaft at x = -1.5 whose top
//     carries a ~7 m ground disc (road_ground_layer) at y ≈ 8.9 and a manhole collar up to 9.66. The game's monuments
//     sit it in a terrain hole; on a loaded map the server applies no prefab terrain stamps, so we flatten the ground to
//     the disc and cut an alpha hole under it ourselves. Its own TerrainCollisionTrigger children let players climb out.
//   • sewer_bigroom_a / _b: their tube sockets (from the Sewer Branch and large sewer cave monuments) are at room-local
//     (±7.5, 0, -9) and (±7.5, 0, 12), floor level = tube floor. Only one z row fits a 6 m grid; on room A the sewer
//     joins with a 3 m / 6 m stub as the monument does, room B with one 3 m stub. Unused openings get concrete caps.
//   • terrain_trigger_noenv (TerrainCollisionTrigger) / water_trigger_noenv (WaterVisibilityTrigger + WaterCullingVolume):
//     EnvironmentVolume Size (1,1,1), Center 0, Type 0 (no lighting change) → a unit box, the prefab scale is the size.
//     TerrainCollisionTrigger adds itself to the TerrainIgnoreGrid and switches terrain collision off for colliders
//     inside (no "inside terrain" violation); WaterVisibilityTrigger makes water collision ignore them (no flooding).
//   • invisible_collider: unit box collider on layer 16 (Terrain) — foundations need terrain under them.
public partial class Main
{
    const string DgLadderPath = DgSewerRoot + "sewer_tunnel_300_high_ladder.prefab";
    const string DgTube300 = DgSewerRoot + "sewer_tunnel_300.prefab", DgTube600 = DgSewerRoot + "sewer_tunnel_600.prefab";
    const string DgVt = "assets/bundled/prefabs/modding/volumes_and_triggers/";
    const string DgTerrainTrig = DgVt + "terrain_trigger_noenv.prefab", DgWaterTrig = DgVt + "water_trigger_noenv.prefab", DgInvisCol = DgVt + "invisible_collider.prefab";
    const float DgDiscY = 8.9f, DgDiscR = 3.45f, DgHoleR = 2.4f, DgFlatFall = 8f;   // ladder ground disc height / radius above the tube floor
    const float DgSill = 0.7f, DgDoorHalf = 1.55f, DgDoorTop = 3.8f;   // buildable room floor / doorway (inside the tube's 2.25 m ring)
    static readonly string[] DgBigRoomTypes = { "Small (one floor)", "Large (two floors)", "Mixed" };

    sealed class DgRoomDef
    {
        public string Path; public int A0, A1, B0, B1; public float Cx0, Cz0, Top, Bottom;
        public (int a, int b, int d, string stub, Vector3 stubPos)[] Sockets;
        public (Vector3 p, int d)[] Caps;
        public (Vector3 min, Vector3 max)[] Roof;   // room-local boxes closed with concrete (open-topped rooms)
    }
    static readonly DgRoomDef[] DgBigRooms =
    {
        new() { Path = DgSewerRoot + "sewer_bigroom_b.prefab", A0 = -1, A1 = 1, B0 = -3, B1 = 3, Cx0 = 1.5f, Cz0 = 3f, Top = 6.06f, Bottom = -2.92f,
                Sockets = new[] { (-1, -2, 3, (string)null, Vector3.Zero), (1, -2, 1, DgSewerRoot + "sewer_tunnel_300.prefab", new Vector3(10.5f, 0, -9)) },
                Caps = new[] { (new Vector3(-7.5f, 0, 12), 3), (new Vector3(7.5f, 0, 12), 1) },
                Roof = new[] { (new Vector3(-7.6f, 6.06f, -18.7f), new Vector3(7.6f, 6.56f, 21.7f)) } },
        new() { Path = DgSewerRoot + "sewer_bigroom_a.prefab", A0 = -2, A1 = 1, B0 = -3, B1 = 3, Cx0 = 4.5f, Cz0 = 0f, Top = 12f, Bottom = -2.92f,
                Sockets = new[] { (-2, 2, 3, DgSewerRoot + "sewer_tunnel_300.prefab", new Vector3(-7.5f, 0, 12)), (1, 2, 1, DgSewerRoot + "sewer_tunnel_600.prefab", new Vector3(13.5f, 0, 12)) },
                Caps = new[] { (new Vector3(-7.5f, 0, -9), 3), (new Vector3(7.5f, 0, -9), 1), (new Vector3(4.5f, 6, -21), 2), (new Vector3(-4.5f, 6, 21), 0), (new Vector3(13.5f, 6, -9), 1) },
                Roof = new[] { (new Vector3(-10.6f, 12f, -21.1f), new Vector3(13.6f, 12.5f, 21.7f)) } },
    };

    sealed class DgRoom
    {
        public int Def = -1, K; public (int, int) Anchor; public int W, L;   // Def -1 = buildable room (W × L cells from Anchor)
        public readonly List<(int, int)> Cells = new();
        public readonly List<((int, int) cell, int d, int socket)> Doors = new();   // room cell + side towards the sewer
    }
    sealed class DgLadder { public (int, int) Cell; public int K; public Vector3 Shaft; public float Ground; public int D = -1, Levels; public (int, int) Edge; }   // D/Levels/Edge: ramp stub (DeepSewers.cs)

    // ---- layout: rooms carved into the maze (static; runs inside DgGenerate) ----
    static void DgCarveRooms(DgSettings s, DgLayout L, System.Random rnd)
    {
        if (s.Set != 2 || s.BigRooms + s.BuildRooms <= 0) return;
        var m = L.Mask; int W = L.W, H = L.H;
        bool In((int, int) c) => c.Item1 >= 0 && c.Item2 >= 0 && c.Item1 < W && c.Item2 < H;
        var taken = new HashSet<(int, int)>();
        var reqs = new List<int>();   // room def index, -1 buildable
        for (int i = 0; i < s.BigRooms; i++) reqs.Add(s.BigRoomType == 2 ? rnd.Next(2) : s.BigRoomType);
        for (int i = 0; i < s.BuildRooms; i++) reqs.Add(-1);
        foreach (var def in reqs)
        {
            for (int t = 0; t < 400; t++)
            {
                var r = new DgRoom { Def = def, K = def >= 0 ? rnd.Next(4) : 0, Anchor = (rnd.Next(W), rnd.Next(H)) };
                var socks = new List<((int, int) cell, int d, int idx)>();
                if (def >= 0)
                {
                    var D = DgBigRooms[def];
                    for (int a = D.A0; a <= D.A1; a++) for (int b = D.B0; b <= D.B1; b++) r.Cells.Add(DgRoomCell(r, a, b));
                    for (int k = 0; k < D.Sockets.Length; k++) socks.Add((DgRoomCell(r, D.Sockets[k].a, D.Sockets[k].b), (D.Sockets[k].d + r.K) & 3, k));
                }
                else
                {
                    bool swap = rnd.Next(2) == 1;
                    r.W = System.Math.Max(1, swap ? s.BuildL : s.BuildW); r.L = System.Math.Max(1, swap ? s.BuildW : s.BuildL);
                    for (int a = 0; a < r.W; a++) for (int b = 0; b < r.L; b++) r.Cells.Add((r.Anchor.Item1 + a, r.Anchor.Item2 + b));
                    var per = new List<((int, int), int, int)>();
                    foreach (var c in r.Cells) for (int d = 0; d < 4; d++) { var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj); if (!r.Cells.Contains(n)) per.Add((c, d, 0)); }
                    if (per.Count > 0) socks.Add(per[rnd.Next(per.Count)]);
                }
                if (r.Cells.Any(c => !In(c) || taken.Contains(c))) continue;
                var ok = socks.Where(sk => { var n = (sk.cell.Item1 + DgDirs[sk.d].di, sk.cell.Item2 + DgDirs[sk.d].dj); return In(n) && !taken.Contains(n) && (def >= 0 || In((n.Item1 + DgDirs[sk.d].di, n.Item2 + DgDirs[sk.d].dj))); }).ToList();
                if (ok.Count == 0) continue;
                if (!DgBuildRoomClear(L, r, ok.Select(sk => (sk.cell, sk.d)))) continue;
                foreach (var c in r.Cells) for (int di = -1; di <= 1; di++) for (int dj = -1; dj <= 1; dj++) taken.Add((c.Item1 + di, c.Item2 + dj));
                foreach (var sk in ok) r.Doors.Add((sk.cell, sk.d, sk.idx));
                L.Rooms.Add(r);
                break;
            }
        }
        // carve: room cells leave the maze, sockets join the cell outside
        var roomCells = new HashSet<(int, int)>(L.Rooms.SelectMany(r => r.Cells));
        foreach (var c in roomCells)
        {
            if (!m.Remove(c)) continue;
            for (int d = 0; d < 4; d++) { var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj); if (m.ContainsKey(n)) m[n] &= ~(1 << ((d + 2) & 3)); }
        }
        DgClearRoomRings(L);   // buildable rooms: empty ring, straight door cell (before the doors are joined)
        foreach (var r in L.Rooms)
            for (int k = r.Doors.Count - 1; k >= 0; k--)
            {
                var (cell, d, _) = r.Doors[k];
                var o = (cell.Item1 + DgDirs[d].di, cell.Item2 + DgDirs[d].dj);
                if (!m.ContainsKey(o))
                {   // join the outside cell to a neighbouring corridor
                    int jd = -1;
                    for (int e = 0; e < 4 && jd < 0; e++) { var n = (o.Item1 + DgDirs[e].di, o.Item2 + DgDirs[e].dj); if (m.ContainsKey(n) && !roomCells.Contains(n)) jd = e; }
                    if (jd < 0) { r.Doors.RemoveAt(k); continue; }
                    m[o] = 1 << jd; var nb = (o.Item1 + DgDirs[jd].di, o.Item2 + DgDirs[jd].dj); m[nb] |= 1 << ((jd + 2) & 3);
                }
                m[o] |= 1 << ((d + 2) & 3);
                L.Sockets.Add((o, (d + 2) & 3));
            }
        // keep it one network: union-find over open sides, a room joins its door cells
        var par = m.Keys.ToDictionary(c => c, c => c);
        (int, int) F((int, int) c) { while (!par[c].Equals(c)) { par[c] = par[par[c]]; c = par[c]; } return c; }
        void U((int, int) a, (int, int) b) { a = F(a); b = F(b); if (!a.Equals(b)) par[a] = b; }
        foreach (var kv in m) for (int d = 0; d < 2; d++) if ((kv.Value & (1 << d)) != 0) { var n = (kv.Key.Item1 + DgDirs[d].di, kv.Key.Item2 + DgDirs[d].dj); if (par.ContainsKey(n)) U(kv.Key, n); }
        foreach (var r in L.Rooms)
        {
            var outs = r.Doors.Select(dd => (dd.cell.Item1 + DgDirs[dd.d].di, dd.cell.Item2 + DgDirs[dd.d].dj)).Where(par.ContainsKey).ToList();
            for (int i = 1; i < outs.Count; i++) U(outs[0], outs[i]);
        }
        foreach (var c in m.Keys.OrderBy(k => k.Item2).ThenBy(k => k.Item1).ToList())
            for (int d = 0; d < 2; d++)
            {
                var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj);
                if (!m.ContainsKey(n) || F(c).Equals(F(n))) continue;
                m[c] |= 1 << d; m[n] |= 1 << ((d + 2) & 3); U(c, n); L.Loops++;
            }
        var groups = m.Keys.GroupBy(F).OrderByDescending(g => g.Count()).ToList();
        foreach (var g in groups.Skip(1)) foreach (var c in g) m.Remove(c);
        foreach (var r in L.Rooms) r.Doors.RemoveAll(dd => !m.ContainsKey((dd.cell.Item1 + DgDirs[dd.d].di, dd.cell.Item2 + DgDirs[dd.d].dj)));
        L.Rooms.RemoveAll(r => r.Doors.Count == 0);
        L.Sockets.RemoveWhere(sk => !m.ContainsKey(sk.Item1));
    }

    static (int, int) DgRoomCell(DgRoom r, int a, int b)
    {
        var v = DgRotY(new Vector3(a, 0, b), r.K);
        return (r.Anchor.Item1 + Mathf.RoundToInt(v.X), r.Anchor.Item2 + Mathf.RoundToInt(v.Z));
    }

    // ---- ladders + depth (needs the terrain; runs before the plan's origin is taken) ----
    void DgPrepare(DgSettings s, DgLayout L)
    {
        DgStubReset(L); L.Ladders.Clear(); L.FloorY = null;
        if (s.Set != 2 || s.Ladders <= 0 || _heightRaw == null) return;
        float sp = DgSpacing(s.Set);
        var o = new Vector3(s.X - (L.W - 1) * sp * 0.5f, 0, s.Z - (L.H - 1) * sp * 0.5f);
        var cand = new List<DgLadder>();
        if (s.Levels > 0) DgStubCandidates(s, L, o, cand);
        else foreach (var kv in L.Mask.OrderBy(k => k.Key.Item2).ThenBy(k => k.Key.Item1))
        {
            if (kv.Value != (2 | 8) && kv.Value != (1 | 4)) continue;
            if (L.Sockets.Any(sk => sk.Item1.Equals(kv.Key))) continue;
            int k = kv.Value == (2 | 8) ? 0 : 1;   // tunnel_600 turn for this cell (DgPlan's first match)
            var cp = o + new Vector3(kv.Key.Item1, 0, kv.Key.Item2) * sp;
            var shaft = cp + DgRotY(new Vector3(1.5f, 0, 0), k);
            if (ManholeClearanceManholeWhy(shaft) != null) continue;   // clear50 (ManholeClearance.cs): manhole ground clear of paths, prefabs, water, steep ground
            if (L.Rooms.Any(r => r.Cells.Any(c => System.Math.Abs(c.Item1 - kv.Key.Item1) + System.Math.Abs(c.Item2 - kv.Key.Item2) <= 2))) continue;
            cand.Add(new DgLadder { Cell = kv.Key, K = k, Shaft = shaft, Ground = HeightAt(shaft.X, -shaft.Z) });
        }
        cand.RemoveAll(c => L.BadStubs.Contains(c.D >= 0 ? (c.Edge, c.D) : (c.Cell, -1)));   // gen35: routes that failed the safety check
        if (cand.Count == 0) return;
        var rnd = new System.Random(s.Seed * 31 + 7);
        var dry = cand.Where(c => c.Ground > 0.5f).ToList();
        var pool = dry.Count >= System.Math.Min(s.Ladders, cand.Count) ? dry : cand;
        var first = pool[rnd.Next(pool.Count)];
        L.Ladders.Add(first);
        while (L.Ladders.Count < s.Ladders)
        {
            DgLadder best = null; float bs = float.MinValue;
            foreach (var c in pool)
            {
                if (L.Ladders.Contains(c)) continue;
                float dist = L.Ladders.Min(l => new Vector2(l.Shaft.X - c.Shaft.X, l.Shaft.Z - c.Shaft.Z).Length());
                if (dist < sp * 2) continue;
                float sc = dist - 6f * Mathf.Abs(c.Ground - first.Ground);
                if (sc > bs) { bs = sc; best = c; }
            }
            if (best == null) break;
            L.Ladders.Add(best);
        }
        if (s.FitDepth) L.FloorY = L.Ladders.Min(l => l.Ground - DgLadderTop(l));
        DgSafeFloor(s, L);   // gen35
        DgStubFit(s, L, o);
    }

    // ---- plan extras: ladders replace straights, rooms, stubs, caps, trigger volumes ----
    void DgPlanExtras(DgSettings s, DgLayout L, Vector3 o, List<DgItem> items)
    {
        if (s.Set != 2) return;
        float sp = DgSpacing(s.Set);
        Vector3 Cell((int, int) c) => o + new Vector3(c.Item1, 0, c.Item2) * sp;
        // ladders: the 6 m straight becomes ladder (3 m, shaft) + 3 m tube
        foreach (var lad in L.Ladders)
        {
            if (lad.D >= 0) continue;
            var it = items.FirstOrDefault(i => i.Cell.Equals(lad.Cell) && i.Path == DgTube600);
            if (it == null) continue;
            int k = it.Yaw / 90;
            it.Path = DgLadderPath;
            items.Add(new DgItem { Path = DgTube300, Pos = it.Pos + DgRotY(new Vector3(-3, 0, 0), k), Yaw = it.Yaw, Cell = lad.Cell });
            lad.Shaft = it.Pos + DgRotY(new Vector3(-1.5f, 0, 0), k);
        }
        var cube = DgCubeBox();
        DgItem Box(string path, GAABB box, Vector3 centre, Vector3 size, (int, int) cell)
        {
            var sc = new Vector3(size.X / box.Size.X, size.Y / box.Size.Y, size.Z / box.Size.Z);
            return new DgItem { Path = path, Pos = centre - box.GetCenter() * sc, Scale = sc, Cell = cell };
        }
        DgItem Cap(Vector3 edge, int d, (int, int) cell)
        {
            var dir = new Vector3(DgDirs[d].di, 0, DgDirs[d].dj);
            var size = (d & 1) == 1 ? new Vector3(0.5f, 4.9f, 4.9f) : new Vector3(4.9f, 4.9f, 0.5f);
            return Box(DgCubePath, cube, edge + dir * 0.25f + new Vector3(0, 2.25f, 0), size, cell);
        }
        string matPath = s.RoomMat <= 0 || s.RoomMat > PngPalette.Length ? DgCubePath : PngPalette[s.RoomMat - 1].path;
        var matBox = DgBoxOf(matPath);
        var unit = new GAABB(new Vector3(-0.5f, -0.5f, -0.5f), Vector3.One);
        L.CellTop.Clear(); L.CellBottom.Clear();
        foreach (var c in L.Mask.Keys) { L.CellTop[c] = 4.5f; L.CellBottom[c] = -0.5f; }
        DgStubItems(L, o, items, Cap);
        foreach (var r in L.Rooms)
        {
            if (r.Def >= 0)
            {
                var D = DgBigRooms[r.Def];
                var pivot = Cell(r.Anchor) + DgRotY(new Vector3(-D.Cx0, 0, -D.Cz0), r.K);
                Vector3 W(Vector3 local) => pivot + DgRotY(local, r.K);
                items.Add(new DgItem { Path = D.Path, Pos = pivot, Yaw = r.K * 90, Cell = r.Anchor });
                var used = new HashSet<int>(r.Doors.Select(dd => dd.socket));
                for (int k = 0; k < D.Sockets.Length; k++)
                {
                    var sk = D.Sockets[k];
                    var face = new Vector3(sk.d == 1 ? 7.5f : -7.5f, 0, sk.b * 6 + D.Cz0);
                    if (!used.Contains(k)) { items.Add(Cap(W(face) - DgDirV((sk.d + r.K) & 3) * 0.5f, (sk.d + r.K) & 3, r.Anchor)); continue; }   // inside the opening: nothing sticks out of the room
                    if (sk.stub != null) items.Add(new DgItem { Path = sk.stub, Pos = W(sk.stubPos), Yaw = r.K * 90, Cell = r.Anchor });
                }
                foreach (var (p, d) in D.Caps) items.Add(Cap(W(p) - DgDirV((d + r.K) & 3) * 0.5f, (d + r.K) & 3, r.Anchor));
                if (D.Roof != null)
                    foreach (var (mn, mx) in D.Roof)
                    {
                        var a = DgRotY(mn, r.K); var b = DgRotY(mx, r.K);
                        var lo = new Vector3(Mathf.Min(a.X, b.X), Mathf.Min(a.Y, b.Y), Mathf.Min(a.Z, b.Z)); var hi = new Vector3(Mathf.Max(a.X, b.X), Mathf.Max(a.Y, b.Y), Mathf.Max(a.Z, b.Z));
                        items.Add(Box(DgCubePath, cube, pivot + (lo + hi) * 0.5f, hi - lo, r.Anchor));
                    }
                foreach (var c in r.Cells) { L.CellTop[c] = D.Top + 1f; L.CellBottom[c] = D.Bottom - 0.5f; }
            }
            else
            {
                float H = Mathf.Clamp(s.BuildH, DgDoorTop - DgSill + 0.3f, 30f);
                var c0 = Cell(r.Anchor); var c1 = Cell((r.Anchor.Item1 + r.W - 1, r.Anchor.Item2 + r.L - 1));
                float x0 = c0.X - 3, x1 = c1.X + 3, z0 = c0.Z - 3, z1 = c1.Z + 3, y0 = o.Y + DgSill, y1 = y0 + H, t = 0.5f;
                float cx = (x0 + x1) * 0.5f, cz = (z0 + z1) * 0.5f;
                items.Add(Box(matPath, matBox, new Vector3(cx, y0 - t * 0.5f, cz), new Vector3(x1 - x0 + 2 * t, t, z1 - z0 + 2 * t), r.Anchor));   // floor
                items.Add(Box(matPath, matBox, new Vector3(cx, y1 + t * 0.5f, cz), new Vector3(x1 - x0 + 2 * t, t, z1 - z0 + 2 * t), r.Anchor));   // ceiling
                items.Add(Box(DgInvisCol, unit, new Vector3(cx, y0 - t * 0.5f, cz), new Vector3(x1 - x0, t, z1 - z0), r.Anchor));                  // buildable ground
                for (int d = 0; d < 4; d++)
                {
                    bool alongX = (d & 1) == 0;   // north / south walls run along x
                    float fixedC = d == 0 ? z1 + t * 0.5f : d == 2 ? z0 - t * 0.5f : d == 1 ? x1 + t * 0.5f : x0 - t * 0.5f;
                    float u0 = alongX ? x0 - t : z0, u1 = alongX ? x1 + t : z1;   // x-walls cover the corners
                    var doors = r.Doors.Where(dd => dd.d == d).Select(dd => alongX ? Cell(dd.cell).X : Cell(dd.cell).Z).OrderBy(v => v).ToList();
                    void Seg(float a, float b, float ya, float yb)
                    {
                        if (b - a < 0.01f || yb - ya < 0.01f) return;
                        float mid = (a + b) * 0.5f;
                        var centre = alongX ? new Vector3(mid, (ya + yb) * 0.5f, fixedC) : new Vector3(fixedC, (ya + yb) * 0.5f, mid);
                        var size = alongX ? new Vector3(b - a, yb - ya, t) : new Vector3(t, yb - ya, b - a);
                        items.Add(Box(matPath, matBox, centre, size, r.Anchor));
                    }
                    float cur = u0, ya0 = y0 - t, yb0 = y1 + t;
                    foreach (var du in doors)
                    {
                        Seg(cur, du - DgDoorHalf, ya0, yb0);
                        Seg(du - DgDoorHalf, du + DgDoorHalf, o.Y + DgDoorTop, yb0);   // lintel
                        cur = du + DgDoorHalf;
                    }
                    Seg(cur, u1, ya0, yb0);
                }
                foreach (var c in r.Cells) { L.CellTop[c] = DgSill + H + 1f; L.CellBottom[c] = -0.5f; }
            }
        }
        // trigger volumes (terrain + water box pairs): per 4 × 4 cell tile, the cells grouped by their own floor and top
        // (tunnels, big rooms, buildable rooms), each group merged into as few rectangles as possible. A box covers only
        // cells of its own height. One box per tile, as high as the tile's highest cell and as wide as its bounding
        // rectangle, put a room's height over the plain tunnels and empty grid spots next to it: it reached above the
        // ground where the terrain dips (bugs.map at -792, -573: 1.9 m), and inside terrain_trigger_noenv the terrain has no
        // collision, so players fell through there.
        var trigBoxes = new List<(Vector3 centre, Vector3 size)>();
        if (s.Triggers)
            foreach (var g in L.CellTop.Keys.GroupBy(c => (c.Item1 >> 2, c.Item2 >> 2, L.CellBottom[c], L.CellTop[c])).OrderBy(g => g.Key.Item2).ThenBy(g => g.Key.Item1).ThenBy(g => g.Key.Item4))
            {
                var left = new HashSet<(int, int)>(g);
                while (left.Count > 0)
                {
                    var a = left.OrderBy(c => c.Item2).ThenBy(c => c.Item1).First();
                    int w = 1; while (left.Contains((a.Item1 + w, a.Item2))) w++;
                    int h = 1; while (Enumerable.Range(0, w).All(k => left.Contains((a.Item1 + k, a.Item2 + h)))) h++;
                    for (int dj = 0; dj < h; dj++) for (int di = 0; di < w; di++) left.Remove((a.Item1 + di, a.Item2 + dj));
                    var lo = Cell(a); var hi = Cell((a.Item1 + w - 1, a.Item2 + h - 1));
                    // 0.5 m overlap only towards other sewer cells (no gap between boxes); none over the ground beside the sewer
                    float M(bool next) => next ? 0.5f : 0f;
                    bool W_ = Enumerable.Range(0, h).Any(k => L.CellTop.ContainsKey((a.Item1 - 1, a.Item2 + k))), E_ = Enumerable.Range(0, h).Any(k => L.CellTop.ContainsKey((a.Item1 + w, a.Item2 + k)));
                    bool S_ = Enumerable.Range(0, w).Any(k => L.CellTop.ContainsKey((a.Item1 + k, a.Item2 - 1))), N_ = Enumerable.Range(0, w).Any(k => L.CellTop.ContainsKey((a.Item1 + k, a.Item2 + h)));
                    float x0 = lo.X - sp * 0.5f - M(W_), x1 = hi.X + sp * 0.5f + M(E_), z0 = lo.Z - sp * 0.5f - M(S_), z1 = hi.Z + sp * 0.5f + M(N_);
                    float y0 = o.Y + g.Key.Item3, y1 = o.Y + g.Key.Item4;
                    var centre = new Vector3((x0 + x1) * 0.5f, (y0 + y1) * 0.5f, (z0 + z1) * 0.5f); var size = new Vector3(x1 - x0, y1 - y0, z1 - z0);
                    items.Add(Box(DgTerrainTrig, unit, centre, size, a));
                    items.Add(Box(DgWaterTrig, unit, centre, size, a));
                    trigBoxes.Add((centre, size));
                }
            }
        if (s.Triggers) DgStubTriggers(L, o, items, unit, Box);
        DgManholePads(L, o, items);
        // checks: cells with too little ground over them, entrances under water / far from the ground
        L.Warnings.Clear(); L.Exposed = 0;
        if (_heightRaw != null)
        {
            foreach (var kv in L.CellTop)
            {
                var p = Cell(kv.Key);
                if (L.Ladders.Any(l => l.Cell.Equals(kv.Key))) continue;
                if (HeightAt(p.X, -p.Z) < o.Y + kv.Value + 0.3f) L.Exposed++;
            }
            L.Exposed += DgStubExposed(L, o);
            // a terrain trigger reaching the surface makes a hole players fall through (no terrain collision inside it):
            // check every box on a 1 m grid, ladder shafts excepted (they come out of the ground on purpose)
            int trigOut = 0; float trigWorst = 0f; Vector3 trigAt = default;
            var ladderCells = new HashSet<(int, int)>(L.Ladders.Select(l => l.Cell));
            foreach (var (c, sz) in trigBoxes)
            {
                float top = c.Y + sz.Y * 0.5f; bool hit = false;
                for (float x = c.X - sz.X * 0.5f; x <= c.X + sz.X * 0.5f + 0.01f; x += 1f)
                    for (float z = c.Z - sz.Z * 0.5f; z <= c.Z + sz.Z * 0.5f + 0.01f; z += 1f)
                    {
                        var cell = ((int)Mathf.Round((x - o.X) / sp), (int)Mathf.Round((z - o.Z) / sp));
                        if (ladderCells.Contains(cell)) continue;
                        float over = top + 0.3f - HeightAt(x, -z);
                        if (over <= 0f) continue;
                        hit = true;
                        if (over > trigWorst) { trigWorst = over; trigAt = new Vector3(x, 0, z); }   // map (Unity) coordinates, as the editor shows them
                    }
                if (hit) trigOut++;
            }
            if (trigOut > 0) L.Warnings.Add($"{trigOut} trigger volume(s) reach the ground surface (up to {trigWorst:0.0} m, e.g. at {trigAt.X:0}, {trigAt.Z:0}): players could fall through there - put the sewer deeper");
            for (int i = 0; i < L.Ladders.Count; i++)
            {
                var l = L.Ladders[i]; float top = o.Y + DgLadderTop(l);
                if (l.Ground < 0f) L.Warnings.Add($"entrance {i + 1} comes out under water ({-l.Ground:0.0} m deep)");
                else if (Mathf.Abs(l.Ground - top) > 3f) L.Warnings.Add($"ground at entrance {i + 1} is {(l.Ground > top ? "lowered" : "raised")} by {Mathf.Abs(l.Ground - top):0.0} m");
            }
        }
    }

    readonly Dictionary<string, GAABB> _dgBoxes = new();
    GAABB DgBoxOf(string path)
    {
        if (path == DgCubePath) return DgCubeBox();
        if (_dgBoxes.TryGetValue(path, out var b)) return b;
        var go = ResolveDataGo(path);
        var node = go == null ? null : PlacePrefabXf(go, path, GTransform.Identity);
        b = node != null ? LocalBounds(node) : new GAABB(new Vector3(-0.5f, -0.5f, -0.5f), Vector3.One);
        node?.QueueFree();
        if (b.Size.X < 0.01f || b.Size.Y < 0.01f || b.Size.Z < 0.01f) b = new GAABB(new Vector3(-0.5f, -0.5f, -0.5f), Vector3.One);
        b = new GAABB(new Vector3(b.Position.X, b.Position.Y, -b.End.Z), b.Size);
        return _dgBoxes[path] = b;
    }

    string DgExtrasSummary(DgLayout L)
    {
        var parts = new List<string>();
        if (L.Ladders.Count > 0) parts.Add($"{L.Ladders.Count} ladder entrances");
        int big = L.Rooms.Count(r => r.Def >= 0), bld = L.Rooms.Count(r => r.Def < 0);
        if (big > 0) parts.Add($"{big} big rooms");
        if (bld > 0) parts.Add($"{bld} buildable rooms");
        if (L.Exposed > 0) parts.Add($"{L.Exposed} cells with less than 0.3 m of ground above (go deeper)");
        parts.AddRange(L.Warnings);
        return parts.Count == 0 ? "" : ", " + string.Join(", ", parts);
    }

    List<DgItem> _dgLastPlan; DgLayout _dgLastLayout;
}
