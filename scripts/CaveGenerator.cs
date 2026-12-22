using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Cave generator (Tools ▸ Generation ▸ Cave Generator). Builds big underground cave networks from the pieces the
// game's cave monuments (cave_small/medium/large_*) are made of: assets/bundled/prefabs/caves. Findings:
//   • the pieces have no socket components; the monuments join them by hand on a 1.5 m lattice in 90° turns. Every
//     piece's rock shell (cave_blend_a mesh, Terrain layer 16) is an open tube; its openings (CavePieceEnds.cs) are all
//     the same 3 × 3 m square, centred 1.5 m above the piece's floor, so two ends that meet join without a gap.
//   • tunnel pieces carry a "<name>_Hull" collider on layer 29 (Prevent Building); the building pockets
//     (cave_building_pocket_*) have none (only small prevent boxes in their doorways) and floors on the Terrain layer,
//     which is what foundations need (SocketMod_TerrainCheck) — players can build in the pockets, not in the tunnels.
//   • the monuments open the terrain with their own TerrainPlacement alpha texture; on a loaded map (World.Cached)
//     the server applies no prefab terrain stamps, so the generator writes the alpha holes itself. The entrance
//     pieces' TerrainCollisionTrigger volumes switch terrain collision off in the game, so players can walk in.
// Layout: the dungeon generator's growing-tree maze (DgGenerate) on a 15 m grid (junction / T / corner pieces are
// 15 m cells with their ends on the cell edges), dead ends joined into loops (no piece closes a tunnel); straight
// cells are 15 m runs of straights or a 3 m slope; 2×2-cell blocks become building pockets with measured connectors;
// entrances leave the grid edge and climb to the surface with slopes and a sinkhole entrance piece.
// Maths in Unity space (x east, y up, z north); DgRotY / DgUnityYaw / DgPlaceItems are shared with the dungeon code.
public partial class Main
{
    const string CvRoot = "assets/bundled/prefabs/caves/";
    const float CvCell = 15f, CvHoleShrink = 0.93f, CvFitMargin = 10f;
    static readonly string[] CvPocketSizes = { "Small", "Medium", "Large", "Mixed" };
    static readonly string[][] CvPocketPieces = { new[] { "cave_building_pocket_2x2x2_a" }, new[] { "cave_building_pocket_3x3x2_b" }, new[] { "cave_building_pocket_4x4x3_a" },
                                                   new[] { "cave_building_pocket_2x2x2_a", "cave_building_pocket_3x3x2_b", "cave_building_pocket_4x4x3_a" } };
    static readonly string[] CvEntranceStyles = { "Sinkhole (smaller)", "Sinkhole (large)", "Mixed" };
    static readonly string[] CvEntrancePieces = { "cave_entrance_a", "cave_entrance_b" };

    sealed class CvSettings
    {
        public int W = 8, H = 8, Seed = 4242, Pockets = 3, PocketSize = 3, Entrances = 2, EntranceStyle = 2, Levels = 2;
        public float Density = 0.8f, Branching = 0.5f, Loops = 0.3f, Slopes = 0.35f, Depth = 30f, X, Z;
        public bool Group = true, OpenTerrain = true, Rocks = true;
        public float MinCover = 1f, EntranceOffset = -10f;   // gen41: sinkhole height against the ground (was 0: rim centred on the ground)
        public CvSettings Clone() => (CvSettings)MemberwiseClone();
    }
    sealed class CvPiece { public string Name, Path; public List<CvEnd> Ends, Tubes; public CvEnd Mouth; public GAABB Bb; }
    sealed class CvPlaced { public DgItem It; public CvPiece P; public int K; public string Kind; }   // Kind: tunnel, slope, pocket, connector, entrance
    sealed class CvFit { public int K, B; public Vector2 P; public (int d, int ci, int cj, int shifts, float straight)[] Ends; }
    sealed class CvPocket { public int Id; public (int, int) Block; public CvPiece P; public CvFit Fit; public int Level; public ((int, int) outside, int d)[] Portals; }
    sealed class CvLayout
    {
        public DgLayout L; public readonly List<CvPocket> Pockets = new(); public readonly HashSet<(int, int)> Blocked = new();
        public readonly Dictionary<((int, int), int), int> SideH = new();   // floor level (3 m steps) of each open cell side
        public readonly Dictionary<(int, int), int> EntranceH = new();
        public int Slopes, Flattened;
    }
    sealed class CvPlan
    {
        public readonly List<CvPlaced> Items = new(); public readonly List<(List<Vector2> hull, Vector3 mouth)> Holes = new(); public readonly List<List<Vector3>> Rims = new(), RimLoops = new();
        public int Above, PocketsWanted; public float Base; public Vector3 Origin;
        public readonly List<string> BadSites = new();   // gen28 (CaveEntranceGround.cs): entrances with no safe spot
    }

    readonly Dictionary<string, CvPiece> _cvPieces = new();
    readonly Dictionary<string, List<CvFit>> _cvFits = new();

    static int CvDir(Vector3 n) { int best = 0; float bd = -2; for (int d = 0; d < 4; d++) { float v = n.X * DgDirs[d].di + n.Z * DgDirs[d].dj; if (v > bd) { bd = v; best = d; } } return best; }
    static Vector3 CvDirV(int d) => new(DgDirs[d & 3].di, 0, DgDirs[d & 3].dj);
    static bool CvTube(CvEnd e) => e.W < 4f && Mathf.Abs(e.N.Y) < 0.5f;

    CvPiece CvGet(string name)
    {
        if (_cvPieces.TryGetValue(name, out var have)) return have;
        string path = CvRoot + name + ".prefab";
        var go = ResolveDataGo(path);
        if (go == null) return null;
        var ends = CvMeasureEnds(go, out _, out var bb);
        // snap to the 1.5 m lattice the pieces are modelled on (removes float noise from the mesh)
        foreach (var e in ends) if (CvTube(e)) { e.C = new Vector3(Mathf.Round(e.C.X / 1.5f) * 1.5f, Mathf.Round(e.C.Y / 1.5f) * 1.5f, Mathf.Round(e.C.Z / 1.5f) * 1.5f); e.N = CvDirV(CvDir(e.N)); }
        var pc = new CvPiece { Name = name, Path = path, Ends = ends, Tubes = ends.Where(CvTube).ToList(), Mouth = ends.Where(e => e.W > 8f).OrderByDescending(e => e.W).FirstOrDefault(), Bb = bb };
        _cvPieces[name] = pc;
        return pc;
    }

    // Mask (N E S W bits) of a 15 m cell piece placed at the cell centre, unrotated; -1 if its ends are not on the cell edges.
    static int CvCellMask(CvPiece pc)
    {
        if (pc == null || pc.Tubes.Count == 0) return -1;
        int m = 0;
        foreach (var e in pc.Tubes)
        {
            int d = CvDir(e.N);
            var want = CvDirV(d) * (CvCell * 0.5f) + new Vector3(0, 1.5f, 0);
            if ((e.C - want).Length() > 0.05f) return -1;
            m |= 1 << d;
        }
        return m;
    }

    static GAABB CvRotBox(GAABB b, int k, Vector3 pos)
    {
        Vector3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn;
        for (int c = 0; c < 8; c++)
        {
            var p = DgRotY(new Vector3((c & 1) == 0 ? b.Position.X : b.End.X, (c & 2) == 0 ? b.Position.Y : b.End.Y, (c & 4) == 0 ? b.Position.Z : b.End.Z), k) + pos;
            mn = mn.Min(p); mx = mx.Max(p);
        }
        return new GAABB(mn, mx - mn);
    }

    // ---- chain builder: joins a piece to an open end; returns the piece's far end ----
    // p = end centre we leave from, d = travel direction; rise -1 / +1 picks the in-end so the piece goes down / up.
    (Vector3 p, int d) CvChain(CvPlan plan, Vector3 p, int d, string name, int rise, string kind, (int, int) cell, int turn = 0)
    {
        var pc = CvGet(name);
        if (pc == null || pc.Tubes.Count == 0) return (p, d);
        CvEnd inE = null, outE = null;
        foreach (var a in pc.Tubes)
        {
            var other = pc.Tubes.FirstOrDefault(o => o != a);
            float dy = other == null ? 0 : other.C.Y - a.C.Y;
            bool ok = rise == 0 || (rise > 0 ? dy > 0.1f : dy < -0.1f);
            if (turn != 0 && other != null)
            {   // turn -1 left / +1 right: the far end's direction after the rotation that joins this end
                int kk = (((d + 2) & 3) - CvDir(a.N)) & 3;
                ok &= CvDir(DgRotY(other.N, kk)) == ((d + turn) & 3);
            }
            if (!ok) continue;
            if (inE == null || (rise == 0 && CvDir(a.N) == 2 && CvDir(inE.N) != 2)) { inE = a; outE = other; }
        }
        if (inE == null) { inE = pc.Tubes[0]; outE = pc.Tubes.Skip(1).FirstOrDefault(); }
        int k = (((d + 2) & 3) - CvDir(inE.N)) & 3;
        var pivot = p - DgRotY(inE.C, k);
        plan.Items.Add(new CvPlaced { It = new DgItem { Path = pc.Path, Pos = pivot, Yaw = k * 90, Cell = cell }, P = pc, K = k, Kind = kind });
        if (outE == null) return (p, d);
        return (pivot + DgRotY(outE.C, k), CvDir(DgRotY(outE.N, k)));
    }

    (Vector3 p, int d) CvStraight(CvPlan plan, Vector3 p, int d, float len, string kind, (int, int) cell)
    {
        int n3 = (int)Mathf.Round(len / 3f);
        while (n3 > 0)
        {
            string nm = n3 >= 3 ? "cave_straight_900" : n3 == 2 ? "cave_straight_600" : "cave_straight_300";
            n3 -= n3 >= 3 ? 3 : n3;
            (p, d) = CvChain(plan, p, d, nm, 0, kind, cell);
        }
        return (p, d);
    }

    // ---- pocket fits: where a pocket sits in a block of B × B cells so both its ends reach block edge cells ----
    // Each end runs straight out (3 m steps); a sideways offset to the right is made with cave_s_right (3 m per 9 m
    // piece), one to the left with a jog of two cave_corner_600 bends (9 m forward, 9 m + 3 m steps sideways).
    // shifts > 0 = s_right count, < 0 = jog of -shifts × 3 m.
    static float CvConnLen((int d, int ci, int cj, int shifts, float straight) e) => e.straight + (e.shifts >= 0 ? 9f * e.shifts : 9f - 3f * e.shifts);
    List<CvFit> CvPocketFits(CvPiece pc)
    {
        if (_cvFits.TryGetValue(pc.Name, out var have)) return have;
        var res = new List<CvFit>();
        bool haveSr = CvGet("cave_s_right") != null, haveJog = CvGet("cave_corner_600") != null;
        // the smallest block (2×2 cells, else 3×3) the pocket and its connectors fit in
        for (int B = 2; B <= 3 && res.Count == 0; B++)
        {
            float S = B * CvCell;
            for (int k = 0; k < 4 && pc.Tubes.Count >= 2; k++)
            {
                var bb = CvRotBox(pc.Bb, k, Vector3.Zero);
                for (float px = 0; px <= S; px += 1.5f)
                    for (float pz = 0; pz <= S; pz += 1.5f)
                    {
                        var P = new Vector3(px, 0, pz);
                        if (bb.Position.X + px < 0.2f || bb.End.X + px > S - 0.2f || bb.Position.Z + pz < 0.2f || bb.End.Z + pz > S - 0.2f) continue;
                        var ends = new List<(int d, int ci, int cj, int shifts, float straight)>();
                        var inner = new GAABB(bb.Position + P + new Vector3(0.75f, -100, 0.75f), bb.Size - new Vector3(1.5f, -200, 1.5f));
                        foreach (var e in pc.Tubes)
                        {
                            var q = DgRotY(e.C, k) + P; q.Y = 0; int d = CvDir(DgRotY(e.N, k));
                            var fw = CvDirV(d); var right = DgRotY(new Vector3(1, 0, 0), d);
                            float F = d == 0 ? S - q.Z : d == 1 ? S - q.X : d == 2 ? q.Z : q.X;
                            (int d, int ci, int cj, int shifts, float straight)? best = null;
                            for (int ti = 0; ti < B; ti++)
                            {
                                float t = CvCell * (ti + 0.5f);
                                float L = d == 0 || d == 2 ? (t - q.X) * right.X : (t - q.Z) * right.Z;
                                int n = (int)Mathf.Round(L / 3f);
                                if (Mathf.Abs(L - n * 3f) > 0.01f) continue;
                                float fwdUsed;
                                if (n >= 0) { if (n > 3 || (n > 0 && !haveSr)) continue; fwdUsed = 9f * n; }
                                else { if (!haveJog || L > -8.99f) continue; fwdUsed = 9f; }
                                float rest = F - fwdUsed;
                                if (rest < -0.01f || Mathf.Abs(rest / 3f - Mathf.Round(rest / 3f)) > 0.01f) continue;
                                // the connector must not run back through the pocket's own rock
                                bool hit = false;
                                bool Inside(Vector3 sp) => inner.HasPoint(sp);
                                if (n >= 0) { for (float a = 1.5f; a < F && !hit; a += 1.5f) hit = Inside(q + fw * a + right * Mathf.Min(L, a / 3f)); }
                                else
                                {
                                    for (float a = 0; a <= -L && !hit; a += 1.5f) hit = Inside(q + fw * 4.5f + right * -a);
                                    for (float a = 1.5f; a <= 4.5f && !hit; a += 1.5f) hit = Inside(q + fw * a);
                                    for (float a = 4.5f; a < F && !hit; a += 1.5f) hit = Inside(q + fw * a + right * L);
                                }
                                if (hit) continue;
                                int ci = d == 1 ? B - 1 : d == 3 ? 0 : ti, cj = d == 0 ? B - 1 : d == 2 ? 0 : ti;
                                var cand = (d, ci, cj, n, Mathf.Round(rest / 3f) * 3f);
                                if (best == null || CvConnLen(cand) < CvConnLen(best.Value)) best = cand;
                            }
                            if (best == null) break;
                            ends.Add(best.Value);
                        }
                        if (ends.Count != pc.Tubes.Count) continue;
                        if (ends.Select(e => (e.d, e.ci, e.cj)).Distinct().Count() != ends.Count) continue;
                        res.Add(new CvFit { K = k, B = B, P = new Vector2(px, pz), Ends = ends.ToArray() });
                    }
            }
        }
        // shortest connectors first
        res = res.OrderBy(f => f.Ends.Sum(CvConnLen)).ToList();
        _cvFits[pc.Name] = res;
        return res;
    }

    // ---- layout: maze + pocket blocks + floor levels ----
    CvLayout CvGenerate(CvSettings s)
    {
        var dg = new DgSettings { W = System.Math.Clamp(s.W, 2, 80), H = System.Math.Clamp(s.H, 2, 80), Seed = s.Seed, Density = s.Density, Branching = s.Branching, Loops = s.Loops, DeadEnds = 1f, Entrances = System.Math.Clamp(s.Entrances, 0, 12) };
        var C = new CvLayout { L = DgGenerate(dg) };
        var L = C.L; var m = L.Mask;
        var rnd = new System.Random(s.Seed * 7919 + 13);
        bool In((int, int) c) => c.Item1 >= 0 && c.Item2 >= 0 && c.Item1 < L.W && c.Item2 < L.H;
        (int, int) Nb((int, int) c, int d) => (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj);
        void Unlink((int, int) a, int d) { var b = Nb(a, d); if (m.ContainsKey(a)) m[a] &= ~(1 << d); if (m.ContainsKey(b)) m[b] &= ~(1 << ((d + 2) & 3)); }
        void Link((int, int) a, int d) { var b = Nb(a, d); m[a] |= 1 << d; m[b] |= 1 << ((d + 2) & 3); }
        var portalOf = new Dictionary<((int, int), int), CvPocket>();   // (outside cell, side towards the pocket)
        // 1. pockets: 2×2 blocks of fully used cells, away from entrances and other pockets
        var kinds = CvPocketPieces[System.Math.Clamp(s.PocketSize, 0, 3)];
        if (s.Pockets > 0 && bundles != null)
        {
            var cand = new List<(int, int)>();
            for (int i = 0; i < L.W; i++) for (int j = 0; j < L.H; j++) cand.Add((i, j));
            cand = cand.OrderBy(_ => rnd.Next()).ToList();
            foreach (var bc in cand)
            {
                if (C.Pockets.Count >= s.Pockets) break;
                var pc = CvGet(kinds[C.Pockets.Count % kinds.Length]);
                var fits = pc == null ? null : CvPocketFits(pc);
                if (fits == null || fits.Count == 0) continue;
                int B = fits[0].B;
                if (bc.Item1 + B > L.W || bc.Item2 + B > L.H) continue;
                var cells = new List<(int, int)>();
                for (int a = 0; a < B; a++) for (int b = 0; b < B; b++) cells.Add((bc.Item1 + a, bc.Item2 + b));
                if (cells.Any(c => C.Blocked.Contains(c) || L.Entrance.Contains(c)) || cells.Count(m.ContainsKey) < cells.Count / 2) continue;
                // keep one cell of normal tunnel between blocks and around entrances
                bool near = false;
                foreach (var c in cells) for (int d = 0; d < 4; d++) { var n = Nb(c, d); if (cells.Contains(n)) continue; if (C.Blocked.Contains(n) || L.Entrance.Contains(n)) near = true; }
                if (near) continue;
                // the shortest connectors, a random one among equals
                float best = fits[0].Ends.Sum(CvConnLen);
                var pool = fits.Where(f => f.Ends.Sum(CvConnLen) <= best + 6.01f).ToList();
                CvFit fit = null;
                foreach (var f in pool.OrderBy(_ => rnd.Next()))
                {
                    bool ok = true;
                    foreach (var e in f.Ends) { var o = Nb((bc.Item1 + e.ci, bc.Item2 + e.cj), e.d); if (!In(o) || !m.ContainsKey(o) || C.Blocked.Contains(o) || cells.Contains(o)) ok = false; }
                    if (ok) { fit = f; break; }
                }
                if (fit == null) continue;
                var pk = new CvPocket { Id = C.Pockets.Count, Block = bc, P = pc, Fit = fit, Portals = fit.Ends.Select(e => (Nb((bc.Item1 + e.ci, bc.Item2 + e.cj), e.d), (e.d + 2) & 3)).ToArray() };
                foreach (var c in cells) { if (m.ContainsKey(c)) for (int d = 0; d < 4; d++) Unlink(c, d); m.Remove(c); C.Blocked.Add(c); }
                foreach (var (o, d) in pk.Portals) { m[o] |= 1 << d; portalOf[(o, d)] = pk; }
                C.Pockets.Add(pk);
            }
        }
        // 2. repair: one connected network, no dead ends (a pocket joins its two portal cells)
        int Links((int, int) c) => DgBits(m[c]);
        List<(int, int)> Reach()
        {
            var start = m.Keys.Where(k => !L.Entrance.Contains(k)).OrderBy(k => System.Math.Abs(k.Item1 - L.W / 2) + System.Math.Abs(k.Item2 - L.H / 2)).FirstOrDefault();
            var seen = new HashSet<(int, int)> { start }; var q = new Queue<(int, int)>(); q.Enqueue(start);
            while (q.Count > 0)
            {
                var c = q.Dequeue();
                for (int d = 0; d < 4; d++)
                {
                    if ((m[c] & (1 << d)) == 0) continue;
                    if (portalOf.TryGetValue((c, d), out var pk)) { foreach (var (o, _) in pk.Portals) if (m.ContainsKey(o) && seen.Add(o)) q.Enqueue(o); continue; }
                    var n = Nb(c, d); if (m.ContainsKey(n) && seen.Add(n)) q.Enqueue(n);
                }
            }
            return seen.ToList();
        }
        for (int pass = 0; pass < 400 && m.Count > 0; pass++)
        {
            bool changed = false;
            // dead ends join a neighbour (a loop), else are cut back
            foreach (var c in m.Keys.OrderBy(k => k.Item2).ThenBy(k => k.Item1).ToList())
            {
                if (!m.ContainsKey(c) || L.Entrance.Contains(c) || Links(c) > 1) continue;
                var opts = Enumerable.Range(0, 4).Where(d => (m[c] & (1 << d)) == 0 && In(Nb(c, d)) && m.ContainsKey(Nb(c, d)) && !L.Entrance.Contains(Nb(c, d))).ToList();
                if (opts.Count > 0) { Link(c, opts[rnd.Next(opts.Count)]); changed = true; continue; }
                for (int d = 0; d < 4; d++) { if (portalOf.ContainsKey((c, d))) { m[c] &= ~(1 << d); } else Unlink(c, d); }
                m.Remove(c); changed = true;
            }
            // pockets whose portal cell vanished lose the other portal too
            foreach (var pk in C.Pockets.ToList())
                if (pk.Portals.Any(pp => !m.ContainsKey(pp.outside) || (m[pp.outside] & (1 << pp.d)) == 0))
                {
                    foreach (var (o, d) in pk.Portals) { if (m.ContainsKey(o)) m[o] &= ~(1 << d); portalOf.Remove((o, d)); }
                    C.Pockets.Remove(pk); changed = true;
                }
            // separate parts are joined to the main network where they touch it, or dropped
            var reach = Reach().ToHashSet();
            var rest = m.Keys.Where(k => !reach.Contains(k)).ToList();
            if (rest.Count > 0)
            {
                bool joined = false;
                foreach (var c in rest.OrderBy(k => k.Item2).ThenBy(k => k.Item1))
                {
                    if (L.Entrance.Contains(c)) continue;
                    for (int d = 0; d < 4 && !joined; d++) { var n = Nb(c, d); if (reach.Contains(n) && !L.Entrance.Contains(n) && In(n)) { Link(c, d); joined = true; } }
                    if (joined) break;
                }
                if (!joined) foreach (var c in rest) { for (int d = 0; d < 4; d++) if (!portalOf.ContainsKey((c, d))) Unlink(c, d); m.Remove(c); L.Entrance.Remove(c); }
                changed = true;
            }
            if (!changed) break;
        }
        foreach (var c in m.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList()) { m.Remove(c); L.Entrance.Remove(c); }
        L.DeadEnds = m.Count(kv => !L.Entrance.Contains(kv.Key) && DgBits(kv.Value) == 1);
        L.Junctions = m.Count(kv => !L.Entrance.Contains(kv.Key) && DgBits(kv.Value) >= 3);
        // 3. floor levels. Junction / T / corner cells and pockets are flat "nodes"; runs of straight cells between two
        //    nodes may climb or drop 3 m per cell. Node levels start as a random walk, then every run is made
        //    possible (|level difference| <= its straight cells) by lowering the higher end — loops always close.
        int lv = System.Math.Clamp(s.Levels, 0, 8);
        bool Straight((int, int) c) => !L.Entrance.Contains(c) && (m[c] == 5 || m[c] == 10);
        var rs = new System.Random(s.Seed * 31 + 7);
        // node keys: cells, pockets as (-1 - id, int.MinValue)
        (int, int) PKey(CvPocket pk) => (-1 - pk.Id, int.MinValue);
        var runs = new List<((int, int) a, int sideA, List<((int, int) cell, int inSide)> cells, (int, int) b, bool toEntrance)>();
        var seenRun = new HashSet<((int, int), int)>();
        void Trace((int, int) node, (int, int) startCell, int side)
        {
            // leaves node through cell startCell's side
            if (!seenRun.Add((startCell, side))) return;
            var cells = new List<((int, int), int)>();
            var cur = startCell; int d = side;
            for (int guard = 0; guard < 100000; guard++)
            {
                if (portalOf.TryGetValue((cur, d), out var pk)) { runs.Add((node, side, cells, PKey(pk), false)); MarkEnd(cells, cur, d); return; }
                var n = Nb(cur, d);
                if (!m.ContainsKey(n)) return;
                if (L.Entrance.Contains(n)) { runs.Add((node, side, cells, n, true)); return; }
                if (!Straight(n)) { runs.Add((node, side, cells, n, false)); seenRun.Add((n, (d + 2) & 3)); return; }
                cells.Add((n, (d + 2) & 3));
                cur = n;   // straight: carry on out of the opposite side
            }
        }
        void MarkEnd(List<((int, int), int)> cells, (int, int) cur, int d) { seenRun.Add((cur, d)); }
        foreach (var c in m.Keys.Where(k => !L.Entrance.Contains(k) && !Straight(k)))
            for (int d = 0; d < 4; d++) if ((m[c] & (1 << d)) != 0) Trace(c, c, d);
        // pocket portals: runs leave a pocket through its portal cells
        foreach (var pk in C.Pockets)
            foreach (var (o, od) in pk.Portals)
            {
                if (!m.ContainsKey(o)) continue;
                if (!Straight(o)) { if (!seenRun.Contains((o, od))) { seenRun.Add((o, od)); runs.Add((o, od, new List<((int, int), int)>(), PKey(pk), false)); } continue; }
                // straight portal cell: trace from the pocket through it
                var cells = new List<((int, int), int)> { (o, od) };
                var cur = o; int d = (od + 2) & 3; bool done = false;
                for (int guard = 0; guard < 100000 && !done; guard++)
                {
                    if (portalOf.TryGetValue((cur, d), out var pk2)) { if (pk2 != pk || cur != o) runs.Add((PKey(pk), -1, cells, PKey(pk2), false)); done = true; break; }
                    var n = Nb(cur, d);
                    if (!m.ContainsKey(n)) { done = true; break; }
                    if (L.Entrance.Contains(n)) { runs.Add((PKey(pk), -1, cells, n, true)); done = true; break; }
                    if (!Straight(n)) { if (seenRun.Add((n, (d + 2) & 3))) runs.Add((PKey(pk), -1, cells, n, false)); done = true; break; }
                    cells.Add((n, (d + 2) & 3)); cur = n;
                }
            }
        var level = new Dictionary<(int, int), int>();
        var nodes = m.Keys.Where(k => !L.Entrance.Contains(k) && !Straight(k)).Concat(C.Pockets.Select(PKey)).ToList();
        if (nodes.Count > 0 && lv > 0 && s.Slopes > 0)
        {
            // random walk over the run graph from the centre node
            var adj = new Dictionary<(int, int), List<((int, int) to, int k)>>();
            foreach (var r in runs) { if (r.toEntrance) continue; (adj.TryGetValue(r.a, out var la) ? la : adj[r.a] = new()).Add((r.b, r.cells.Count)); (adj.TryGetValue(r.b, out var lb) ? lb : adj[r.b] = new()).Add((r.a, r.cells.Count)); }
            var q = new Queue<(int, int)>(); level[nodes[0]] = 0; q.Enqueue(nodes[0]);
            while (q.Count > 0)
            {
                var c = q.Dequeue();
                if (!adj.TryGetValue(c, out var nb)) continue;
                foreach (var (to, k) in nb)
                {
                    if (level.ContainsKey(to)) continue;
                    int step = 0;
                    for (int i = 0; i < k; i++) if (rs.NextDouble() < s.Slopes) step += rs.Next(2) == 0 ? -1 : 1;
                    level[to] = System.Math.Clamp(level[c] + step, -lv, lv);
                    q.Enqueue(to);
                }
            }
            for (int it = 0; it < 100000; it++)
            {
                bool any = false;
                foreach (var r in runs)
                {
                    if (r.toEntrance) continue;
                    int la = level.TryGetValue(r.a, out var x) ? x : 0, lb = level.TryGetValue(r.b, out var y) ? y : 0;
                    if (System.Math.Abs(la - lb) <= r.cells.Count) continue;
                    if (la > lb) level[r.a] = lb + r.cells.Count; else level[r.b] = la + r.cells.Count;
                    any = true; C.Flattened++;
                }
                if (!any) break;
            }
        }
        int Lv((int, int) n) => level.TryGetValue(n, out var v) ? v : 0;
        foreach (var n in nodes)
        {
            if (n.Item2 == int.MinValue) { C.Pockets.First(pk => PKey(pk) == n).Level = Lv(n); continue; }
            for (int d = 0; d < 4; d++) if ((m[n] & (1 << d)) != 0) C.SideH[(n, d)] = Lv(n);
        }
        C.Slopes = 0;
        foreach (var r in runs)
        {
            int ha = Lv(r.a), hb = r.toEntrance ? ha : Lv(r.b);
            int diff = hb - ha, k = r.cells.Count;
            var slopeAt = new HashSet<int>(Enumerable.Range(0, k).OrderBy(_ => rs.Next()).Take(System.Math.Abs(diff)));
            int h = ha;
            for (int i = 0; i < k; i++)
            {
                var (cell, inSide) = r.cells[i];
                C.SideH[(cell, inSide)] = h;
                if (slopeAt.Contains(i)) { h += System.Math.Sign(diff); C.Slopes++; }
                C.SideH[(cell, (inSide + 2) & 3)] = h;
            }
            if (r.toEntrance) C.EntranceH[r.b] = h;
        }
        // entrances joined straight to a node / straight cell side
        foreach (var e in L.Entrance)
        {
            if (C.EntranceH.ContainsKey(e) || !m.TryGetValue(e, out int em) || em == 0) continue;
            int din = System.Numerics.BitOperations.TrailingZeroCount(em);
            var inner = Nb(e, din);
            C.EntranceH[e] = C.SideH.TryGetValue((inner, (din + 2) & 3), out var hh) ? hh : 0;
        }
        return C;
    }

    Vector3 CvOrigin(CvSettings s, CvLayout C, out float baseY)
    {
        float g = SampleTerrain(s.X, -s.Z);
        baseY = g - s.Depth;
        return new Vector3(s.X - (C.L.W - 1) * CvCell * 0.5f, baseY, s.Z - (C.L.H - 1) * CvCell * 0.5f);
    }

    // ---- plan: every piece (Unity pivot + yaw) ----
    CvPlan CvMakePlan(CvSettings s, CvLayout C)
    {
        var plan = new CvPlan { PocketsWanted = s.Pockets };
        var L = C.L; var m = L.Mask;
        var o = CvOrigin(s, C, out float baseY);
        plan.Base = baseY; plan.Origin = o;
        if (bundles == null) return plan;
        var rnd = new System.Random(s.Seed * 104729 + 3);
        Vector3 Centre((int, int) c) => o + new Vector3(c.Item1 * CvCell, 0, c.Item2 * CvCell);
        Vector3 Edge((int, int) c, int d, int h) => Centre(c) + CvDirV(d) * (CvCell * 0.5f) + new Vector3(0, 1.5f + 3f * h, 0);
        // cell pieces by their measured masks
        var cellPieces = new[] { "cave_junction", "cave_tjunction", "cave_corner" }.Select(CvGet).Where(p => p != null).Select(p => (p, mask: CvCellMask(p))).Where(t => t.mask > 0).ToList();
        foreach (var kv in m.OrderBy(k => k.Key.Item2).ThenBy(k => k.Key.Item1))
        {
            var c = kv.Key; int mask = kv.Value;
            if (L.Entrance.Contains(c)) continue;
            if (mask == 5 || mask == 10)
            {
                int s0 = mask == 5 ? 2 : 3, s1 = (s0 + 2) & 3;   // run from S to N / W to E
                int h0 = C.SideH.TryGetValue((c, s0), out var a) ? a : 0, h1 = C.SideH.TryGetValue((c, s1), out var b) ? b : 0;
                if (h0 < h1) { (s0, s1) = (s1, s0); (h0, h1) = (h1, h0); }   // slopes are built going down
                var p = Edge(c, s0, h0); int d = s1;
                if (h0 == h1)
                {
                    var opts = new[] { new[] { 9f, 6f }, new[] { 6f, 9f }, new[] { 3f, 9f, 3f }, new[] { 6f, 3f, 6f } };
                    foreach (var len in opts[rnd.Next(opts.Length)]) (p, d) = CvStraight(plan, p, d, len, "tunnel", c);
                }
                else
                {
                    int v = rnd.Next(3);
                    if (v == 1) (p, d) = CvStraight(plan, p, d, 6f, "tunnel", c);
                    if (v == 2) (p, d) = CvStraight(plan, p, d, 3f, "tunnel", c);
                    (p, d) = CvChain(plan, p, d, "cave_slope_300", -1, "slope", c);
                    if (v == 0) (p, d) = CvStraight(plan, p, d, 6f, "tunnel", c);
                    if (v == 2) (p, d) = CvStraight(plan, p, d, 3f, "tunnel", c);
                }
                continue;
            }
            int h = C.SideH.TryGetValue((c, System.Numerics.BitOperations.TrailingZeroCount(mask)), out var hh) ? hh : 0;
            bool placed = false;
            foreach (var (pc, pm) in cellPieces)
            {
                for (int k = 0; k < 4 && !placed; k++)
                    if (DgRotMask(pm, k) == mask)
                    {
                        plan.Items.Add(new CvPlaced { It = new DgItem { Path = pc.Path, Pos = Centre(c) + new Vector3(0, 3f * h, 0), Yaw = k * 90, Cell = c }, P = pc, K = k, Kind = "tunnel" });
                        placed = true;
                    }
                if (placed) break;
            }
        }
        // pockets + their connectors
        foreach (var pk in C.Pockets)
        {
            var corner = Centre(pk.Block) - new Vector3(CvCell * 0.5f, 0, CvCell * 0.5f) + new Vector3(0, 3f * pk.Level, 0);
            var pos = corner + new Vector3(pk.Fit.P.X, 0, pk.Fit.P.Y);
            plan.Items.Add(new CvPlaced { It = new DgItem { Path = pk.P.Path, Pos = pos, Yaw = pk.Fit.K * 90, Cell = pk.Block }, P = pk.P, K = pk.Fit.K, Kind = "pocket" });
            for (int i = 0; i < pk.P.Tubes.Count; i++)
            {
                var e = pk.P.Tubes[i]; var fe = pk.Fit.Ends[i];
                var p = pos + DgRotY(e.C, pk.Fit.K); int d = fe.d;
                for (int n = 0; n < fe.shifts; n++) (p, d) = CvChain(plan, p, d, "cave_s_right", 0, "connector", pk.Block);
                if (fe.shifts < 0)
                {   // left jog: bend left, sideways run, bend right
                    (p, d) = CvChain(plan, p, d, "cave_corner_600", 0, "connector", pk.Block, -1);
                    (p, d) = CvStraight(plan, p, d, -3f * fe.shifts - 9f, "connector", pk.Block);
                    (p, d) = CvChain(plan, p, d, "cave_corner_600", 0, "connector", pk.Block, 1);
                }
                (p, d) = CvStraight(plan, p, d, fe.straight, "connector", pk.Block);
            }
        }
        // entrances: out of the grid edge, up to the surface
        int ei = 0;
        var gridBoxes = plan.Items.Select(it => CvRotBox(it.P.Bb, it.K, it.It.Pos)).ToList();
        foreach (var ec in L.Entrance.OrderBy(k => k.Item2).ThenBy(k => k.Item1))
        {
            if (!m.TryGetValue(ec, out int em) || em == 0) continue;
            int din = System.Numerics.BitOperations.TrailingZeroCount(em);   // side of the entrance cell towards the cave
            var inner = (ec.Item1 + DgDirs[din].di, ec.Item2 + DgDirs[din].dj);
            int h = C.EntranceH.TryGetValue(ec, out var eh) ? eh : 0;
            int dOut = (din + 2) & 3;
            var start = Edge(inner, dOut, h);
            var pcE = CvGet(CvEntrancePieces[s.EntranceStyle == 2 ? ei % 2 : System.Math.Clamp(s.EntranceStyle, 0, 1)]);
            ei++;
            if (pcE?.Mouth == null) continue;
            var eIn = pcE.Tubes.FirstOrDefault();
            if (eIn == null) continue;
            float rise = pcE.Mouth.C.Y - eIn.C.Y;
            CvPlan best = null; string badWhy = null;
            for (int lead = 2; lead <= 8; lead++)
            {
                int nSl = 0; float miss = 0;
                CvPlan tmp = null;
                for (int it = 0; it < 6; it++)
                {
                    tmp = new CvPlan();
                    var (p, d) = CvStraight(tmp, start, dOut, 9f * lead, "entrance", ec);
                    for (int k2 = 0; k2 < System.Math.Abs(nSl); k2++) (p, d) = CvChain(tmp, p, d, "cave_slope_300", nSl > 0 ? 1 : -1, "entrance", ec);
                    CvChain(tmp, p, d, pcE.Name, 0, "entrance", ec);
                    var last = tmp.Items[^1];
                    var mouth = last.It.Pos + DgRotY(pcE.Mouth.C, last.K);
                    float ground = HeightAt(mouth.X, -mouth.Z) + s.EntranceOffset;   // gen41: lower = hidden in a hollow (exact ground, was the coarse mesh sample)
                    // the sinkhole's rim (its big, tilted shell opening) is centred on the ground; the terrain is then fitted to it
                    miss = ground - mouth.Y;
                    int want = (int)Mathf.Round(miss / 3f) + nSl;
                    if (want == nSl) break;
                    nSl = want;
                }
                if (Mathf.Abs(miss) > 2.5f) { badWhy = "where the entrance tunnel can't reach the surface (steep ground)"; continue; }   // gen41: the slope count never settled (one ended 45 m under a hill)
                if (CvEntranceSiteBad(pcE, tmp.Items[^1], CvFitExtra(s)) is string bw) { badWhy = bw; continue; }   // gen28: water, roads, monuments, steep
                if (ManholeClearanceCaveUnderWhy(tmp.Items) is string uw) { badWhy = uw; continue; }   // clear50 (ManholeClearance.cs): 20 m from tunnels, sewers, other caves, labs, monuments
                // clear of the cave network (the sinkhole pieces reach far back over their tunnel)
                var boxes = tmp.Items.Select(t => CvRotBox(t.P.Bb, t.K, t.It.Pos)).ToList();
                bool clash = false;
                for (int bi = 1; bi < boxes.Count && !clash; bi++)
                    foreach (var gb in gridBoxes) if (gb.Grow(-0.5f).Intersects(boxes[bi].Grow(-0.5f))) { clash = true; break; }
                best = tmp;
                if (!clash) break;
            }
            if (best == null) { plan.BadSites.Add(badWhy ?? "no room"); continue; }
            plan.Items.AddRange(best.Items);
            gridBoxes.AddRange(best.Items.Select(t => CvRotBox(t.P.Bb, t.K, t.It.Pos)));
            var lp = best.Items[^1];
            // the rim loop itself (not its convex hull: the sinkhole rims are not convex seen from above, the hull cut gaps)
            var hull = (pcE.Mouth.Loop ?? pcE.Mouth.Pts).Select(pt => { var w = lp.It.Pos + DgRotY(pt, lp.K); return new Vector2(w.X, w.Z); }).ToList();
            if (pcE.Mouth.Loop == null) hull = CvHull(hull);
            plan.Holes.Add((hull, lp.It.Pos + DgRotY(pcE.Mouth.C, lp.K)));
            plan.Rims.Add(pcE.Mouth.Pts.Select(pt => lp.It.Pos + DgRotY(pt, lp.K)).ToList());
            plan.RimLoops.Add(pcE.Mouth.Loop?.Select(pt => lp.It.Pos + DgRotY(pt, lp.K)).ToList());
        }
        ManholeClearanceCaveGrid(plan);   // clear50: the cave's own tunnels and pockets 20 m from other underground parts
        // pieces reaching above the ground (not the entrances)
        foreach (var it in plan.Items)
        {
            if (it.Kind == "entrance") continue;
            var bb = CvRotBox(it.P.Bb, it.K, it.It.Pos);
            float top = bb.End.Y;
            float g = Mathf.Min(Mathf.Min(SampleTerrain(bb.Position.X, -bb.Position.Z), SampleTerrain(bb.End.X, -bb.End.Z)), Mathf.Min(SampleTerrain(bb.Position.X, -bb.End.Z), SampleTerrain(bb.End.X, -bb.Position.Z)));
            if (top > g) plan.Above++;
        }
        return plan;
    }

    static List<Vector2> CvHull(List<Vector2> pts)
    {
        var p = pts.Distinct().OrderBy(v => v.X).ThenBy(v => v.Y).ToList();
        if (p.Count < 3) return p;
        float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var h = new List<Vector2>();
        foreach (var v in p) { while (h.Count >= 2 && Cross(h[^2], h[^1], v) <= 0) h.RemoveAt(h.Count - 1); h.Add(v); }
        int lo = h.Count + 1;
        for (int i = p.Count - 2; i >= 0; i--) { var v = p[i]; while (h.Count >= lo && Cross(h[^2], h[^1], v) <= 0) h.RemoveAt(h.Count - 1); h.Add(v); }
        h.RemoveAt(h.Count - 1);
        return h;
    }

    static bool CvInHull(List<Vector2> h, Vector2 p)
    {
        if (h.Count < 3) return false;
        for (int i = 0; i < h.Count; i++) { var a = h[i]; var b = h[(i + 1) % h.Count]; if ((b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X) < 0) return false; }
        return true;
    }

    // terrain fitted to each sinkhole rim (like the cave monuments' own height texture): inside the rim and up to
    // CvFitMargin metres around it the ground blends to the rim height (inverse-distance weighted rim points)
    SculptOp CvHeightOp(CvPlan plan)
    {
        if (_heightRaw == null || plan.Rims.Count == 0) return null;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        var idx = new List<int>(); var olds = new List<short>(); var news = new List<short>();
        var seen = new HashSet<int>();
        int mi = int.MaxValue, ma = int.MinValue, mj = int.MaxValue, mb = int.MinValue;
        for (int ri = 0; ri < plan.Rims.Count; ri++)
        {
            var rim = plan.Rims[ri]; var loop = ri < plan.RimLoops.Count ? plan.RimLoops[ri] : null;
            var hull = CvHull(rim.Select(p => new Vector2(p.X, p.Z)).ToList());
            if (hull.Count < 3) continue;
            float margin = CvFitMarginFor(rim, hull);   // gen41: a sunk rim gets a longer, gentler slope down to it
            float x0 = hull.Min(v => v.X) - margin, x1 = hull.Max(v => v.X) + margin, z0 = hull.Min(v => v.Y) - margin, z1 = hull.Max(v => v.Y) + margin;
            int c0 = System.Math.Max(0, (int)((x0 + half) / mps)), c1 = System.Math.Min(res - 1, (int)((x1 + half) / mps) + 1);
            int r0 = System.Math.Max(0, (int)((-z1 + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-z0 + half) / mps) + 1);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    var u = new Vector2(-half + c * mps, -(-half + r * mps));
                    float dist = CvInHull(hull, u) ? 0f : Enumerable.Range(0, hull.Count).Min(i => CvSegDist(u, hull[i], hull[(i + 1) % hull.Count]));
                    if (dist >= margin) continue;
                    float target, w;
                    var (rd, ry) = loop != null ? CvRimNearest(loop, u) : (99f, 0f);
                    if (rd < CvRimBand)
                    {   // at the rim the ground meets the shell's edge exactly (just above it): no lip showing, no slot under the terrain edge
                        target = ry + 0.15f; w = 1f;
                        if (!CvInPoly(loop.Select(p => new Vector2(p.X, p.Z)).ToList(), u)) dist = 0f;
                    }
                    else
                    {
                        double ws = 0, hs = 0;
                        foreach (var p in rim) { float d2 = (new Vector2(p.X, p.Z) - u).LengthSquared() + 0.25f; ws += 1.0 / (d2 * d2); hs += p.Y / (d2 * d2); }
                        target = (float)(hs / ws) + 0.2f;
                        if (loop != null && dist > 0) { target = ry + 0.15f; dist = Mathf.Max(0, rd - CvRimBand); }
                        float t = 1f - dist / (margin - CvRimBand), tt = Mathf.Clamp(t, 0, 1); w = tt * tt * (3 - 2 * tt);
                    }
                    int i = r * res + c;
                    if (!seen.Add(i)) continue;
                    float cur = YOff + _heightRaw[i] / 32766f * MaxH;
                    short nv = (short)System.Math.Clamp((Mathf.Lerp(cur, target, w) - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
                    if (nv == _heightRaw[i]) continue;
                    idx.Add(i); olds.Add(_heightRaw[i]); news.Add(nv);
                    mi = System.Math.Min(mi, r); ma = System.Math.Max(ma, r); mj = System.Math.Min(mj, c); mb = System.Math.Max(mb, c);
                }
        }
        if (idx.Count == 0) return null;
        int sc = Step * Chunk, m2 = 2 * Step;
        int imin = System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), imax = System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1);
        int jmin = System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), jmax = System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1);
        return new SculptOp(this, idx.ToArray(), olds.ToArray(), news.ToArray(), imin, imax, jmin, jmax);
    }

    // gen41: blend distance round a rim: 10 m, plus 1.5 m per metre the rim sits below the natural ground ring around it (max 40 m)
    float CvFitMarginFor(List<Vector3> rim, List<Vector2> hull)
    {
        float ry = rim.Average(p => p.Y);
        var c = hull.Aggregate(Vector2.Zero, (a, b) => a + b) / hull.Count;
        float rad = hull.Max(v => (v - c).Length()) + CvFitMargin, g = 0;
        for (int k = 0; k < 16; k++) { float a = k * Mathf.Tau / 16f; g += HeightAt(c.X + Mathf.Cos(a) * rad, -(c.Y + Mathf.Sin(a) * rad)); }
        return CvFitMargin + Mathf.Clamp((g / 16f - ry) * 1.5f, 0f, 30f);
    }
    static float CvFitExtra(CvSettings s) => Mathf.Clamp(-s.EntranceOffset * 1.5f, 0f, 30f);

    static float CvSegDist(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a; float l2 = ab.LengthSquared();
        float t = l2 < 1e-6f ? 0 : Mathf.Clamp((p - a).Dot(ab) / l2, 0, 1);
        return (a + ab * t - p).Length();
    }

    // alpha texels (editor layout) inside the entrance mouths → 0 = terrain hole
    PlanePaintOp CvAlphaOp(CvPlan plan)
    {
        if (_alphaMap?.data == null || _alphaRes < 2 || plan.Holes.Count == 0) return null;
        int res = _alphaRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)res;
        var idx = new List<int>(); var olds = new List<byte>(); var news = new List<byte>();
        var seen = new HashSet<int>();
        // texels cut only well inside the rim: the shader's bilinear 0.5 edge then stays inside the rock shell (no gap)
        float inset = CvHoleInset(mps);
        foreach (var (hull, _) in plan.Holes)
        {
            if (hull.Count < 3) continue;
            float x0 = hull.Min(v => v.X), x1 = hull.Max(v => v.X), z0 = hull.Min(v => v.Y), z1 = hull.Max(v => v.Y);
            // editor rows run along Godot z = -Unity z
            int c0 = System.Math.Max(0, (int)((x0 + half) / mps)), c1 = System.Math.Min(res - 1, (int)((x1 + half) / mps));
            int r0 = System.Math.Max(0, (int)((-z1 + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-z0 + half) / mps));
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    var u = new Vector2(-half + (c + 0.5f) * mps, -(-half + (r + 0.5f) * mps));
                    if (!CvInPoly(hull, u) || CvPolyDist(hull, u) < inset) continue;
                    int i = r * res + c;
                    if (_alphaMap.data[i] == 0 || !seen.Add(i)) continue;
                    idx.Add(i); olds.Add(_alphaMap.data[i]); news.Add(0);
                }
        }
        return idx.Count == 0 ? null : new PlanePaintOp(this, _alphaMap, "cave entrance holes", idx.ToArray(), olds.ToArray(), news.ToArray(), res);
    }

    async Task<string> CvBuild(CvSettings s, bool ui)
    {
        if (world == null || bundles == null) return "no map";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (MapLoading) return CvLoadingWhy;   // gen41: building while a map loads read the game files at the same time as the loader (runaway memory)
        CvMemStart();   // gen41: CaveMemory.cs
        var C = CvGenerate(s);
        var plan = CvMakePlan(s, C);
        CvMemMark("plan");
        if (CvRetrySafe(ref s, ref C, ref plan) is string unsafeWhy) return unsafeWhy;   // CaveEntranceGround.cs
        CvMemMark("seeds");
        if (plan.Items.Count == 0) return "nothing to place (cave pieces not found in the game files)";
        var ops = new List<IUndoable>();
        var made = new List<Inst>();
        int gid = s.Group ? ++_groupCounter : 0;
        Busy b = ui ? BusyBegin($"Building cave ({plan.Items.Count} prefabs)", true) : null;
        int holes = 0, rocks = 0; TsSnap snap = null; (int del, int mov) settled = (0, 0); int cleared = 0;
        try
        {
            CvMemArm();
            if (!await DgPlaceItems(plan.Items.Select(i => i.It).ToList(), gid, b, ui, ops, made)) return _placeMemHit ? CvMemWhy() : "cancelled — nothing placed";
            CvMemMark("pieces");
            if (s.OpenTerrain)
            {
                snap = TsBeginAround(plan.Rims.SelectMany(r => r), CvFitMargin + 32f);   // gen41 (TerrainSettle.cs)
                var hop = CvHeightOp(plan);
                if (hop != null) { hop.DoRedo(); ops.Add(hop); }
                var aop = CvAlphaOp(plan);
                if (aop != null) { aop.DoRedo(); ops.Add(aop); holes = plan.Holes.Count; }
            }
            if (s.Rocks)
            {
                var rops = new List<IUndoable>(); var rmade = new List<Inst>();
                CvMemMark("terrain");
                var ritems = CvPlanRocks(plan, s);
                CvMemMark("rock plan");
                if (ritems.Count > 0 && await DgPlaceItems(ritems, gid, b, ui, rops, rmade)) { ops.AddRange(rops); made.AddRange(rmade); rocks = rmade.Count; }
                CvMemMark("rocks");
            }
            if (snap != null) settled = TsSettle(snap, made.ToHashSet(), ops);
            cleared = EntranceClearanceClear(made, made.Where(i => !DcIsRock(InstPath(i) ?? "")).ToHashSet(), ops);   // gen45 (EntranceClearance.cs): nothing left over the entrances
            CvMemMark("settle");
            if (CvMemOver())
            {   // undo everything this build did (terrain, prefabs) and say why
                for (int i = ops.Count - 1; i >= 0; i--) ops[i].DoUndo();
                return CvMemWhy();
            }
            if (gid != 0 && made.Count > 1) _customGroupNames[gid] = "cave";
            if (ops.Count > 0) Push(new CompositeOp($"cave ({made.Count} prefabs)", ops));
            _cvLastBuilt = made; _cvLastPlan = plan; _cvLastSettings = s; _cvLastUndo = _undoTop;
        }
        finally { CvMemEnd(); if (ui) { PerfWarmDone(); BusyEnd(b); } }
        string r = $"placed {made.Count} prefabs: {C.L.Mask.Count - C.L.Entrance.Count} cells, {C.Pockets.Count} building pockets{(C.Pockets.Count < s.Pockets ? $" (of {s.Pockets} asked; no more room)" : "")}, {C.L.Junctions} junctions, {C.Slopes} slopes, {holes} entrances{(rocks > 0 ? $" with {rocks} rocks" : "")}"
                 + (plan.Above > 0 ? $", {plan.Above} pieces reach above the ground (more depth needed)" : "")
                 + (settled.del + settled.mov > 0 ? $", {settled.del} prefabs left floating or buried removed{(settled.mov > 0 ? $", {settled.mov} moved with the ground" : "")}" : "") + (cleared > 0 ? $", {cleared} rocks / plants cleared from the entrances" : "") + $" in {sw.ElapsedMilliseconds} ms" + CvSeedNote();
        GD.Print("[cave] " + r);
        CvMemLast = CvMemSummary(); GD.Print("[cave] mem " + CvMemLast);
        return r;
    }

    List<Inst> _cvLastBuilt = new();
    CvPlan _cvLastPlan;
}
