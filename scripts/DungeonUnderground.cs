using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// gen35: sewers / dungeons always stay under the ground and clear of other prefabs (Dungeon Generator window and the
// procedural step). The plan is checked piece by piece (each prefab's bounds, not the cell centre):
//   • ground: the terrain over the piece's whole footprint (+1 m) must be at least DgCover above its top. Pieces in the
//     grid move with the floor, so the floor is lowered until all fit; a piece that would need the sewer more than
//     DgMaxExtra deeper than asked (a deep valley) is dropped instead and the rest kept as one network.
//   • ladder stubs (ramps + ladder) climb to their manhole, so lowering does not help: each stub is checked along its
//     whole length, a stub that comes out of the ground, ends under water or hits a prefab is replaced by another one
//     (another level count, then another edge cell). Only the manhole itself (ladder shaft + cap) reaches the surface.
//   • other prefabs: every map prefab's bounds near the sewer (monuments, road / train tunnels, caves, labs, other
//     dungeons, rocks and cliffs; not trees, bushes or pickups); grid pieces / rooms that touch one are dropped,
//     stubs replaced. In-grid ladders (no ramp levels) that would end up in a pit become ramp stubs.
public partial class Main
{
    const float DgCover = 3f, DgStubCover = 2f, DgMaxExtra = 24f;   // dungeon47: 3 m of ground over every piece (was 2); entrance routes climb to their levelled manhole

    sealed partial class DgLayout
    {
        public float? MaxFloor; public readonly HashSet<((int, int), int)> BadStubs = new();
        public int SafeDropped, SafeStubs, SafeRooms, SafeValley, SafeTouch, SafeFinal; public float SafeLowered; public bool SafeLevels; public readonly List<string> SafeHits = new();
    }

    sealed class DgObs { public Vector3 Min, Max; public string Name; public Inst Ins; public bool Rock; public float[] Bot; public int BW, BH; public float Bx, Bz; }
    const float DgRockCell = 2f;

    // rocks / cliffs: their box reaches deep under the ground, the rock itself does not. Lowest point of the rock's
    // triangles per 2 m column (Unity x / z), built on the first box hit.
    void DgRockRaster(DgObs o)
    {
        o.Bx = o.Min.X; o.Bz = o.Min.Z;
        o.BW = System.Math.Max(1, Mathf.CeilToInt((o.Max.X - o.Min.X) / DgRockCell) + 1); o.BH = System.Math.Max(1, Mathf.CeilToInt((o.Max.Z - o.Min.Z) / DgRockCell) + 1);
        o.Bot = new float[o.BW * o.BH]; System.Array.Fill(o.Bot, float.MaxValue);
        int tris = 0;
        foreach (var n in o.Ins.Node.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (n is not MeshInstance3D mi || mi.Mesh == null || !mi.IsVisibleInTree()) continue;
            string nm = mi.Name.ToString();
            if (nm.Contains("LOD1") || nm.Contains("LOD2") || nm.Contains("LOD3")) continue;
            var xf = mi.GlobalTransform;
            for (int sfc = 0; sfc < mi.Mesh.GetSurfaceCount(); sfc++)
            {
                var arr = MeshArrays(mi.Mesh, sfc);
                if (arr.Count < (int)Mesh.ArrayType.Max) continue;   // GPU refused buffers (Vram.cs MeshArrays)
                var vs = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                var ix = arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Index].AsInt32Array();
                var w = new Vector3[vs.Length];
                for (int k = 0; k < vs.Length; k++) { var g = xf * vs[k]; w[k] = new Vector3(g.X, g.Y, -g.Z); }
                int nt = ix != null ? ix.Length / 3 : vs.Length / 3;
                for (int t = 0; t < nt; t++)
                {
                    var a = w[ix != null ? ix[3 * t] : 3 * t]; var b = w[ix != null ? ix[3 * t + 1] : 3 * t + 1]; var c = w[ix != null ? ix[3 * t + 2] : 3 * t + 2];
                    float y = Mathf.Min(a.Y, Mathf.Min(b.Y, c.Y));
                    int c0 = System.Math.Clamp((int)((Mathf.Min(a.X, Mathf.Min(b.X, c.X)) - o.Bx) / DgRockCell), 0, o.BW - 1), c1 = System.Math.Clamp((int)((Mathf.Max(a.X, Mathf.Max(b.X, c.X)) - o.Bx) / DgRockCell), 0, o.BW - 1);
                    int r0 = System.Math.Clamp((int)((Mathf.Min(a.Z, Mathf.Min(b.Z, c.Z)) - o.Bz) / DgRockCell), 0, o.BH - 1), r1 = System.Math.Clamp((int)((Mathf.Max(a.Z, Mathf.Max(b.Z, c.Z)) - o.Bz) / DgRockCell), 0, o.BH - 1);
                    for (int r = r0; r <= r1; r++) for (int cc = c0; cc <= c1; cc++) { int i = r * o.BW + cc; if (y < o.Bot[i]) o.Bot[i] = y; }
                    tris++;
                }
            }
        }
        if (tris == 0) o.Rock = false;   // no mesh to read: the box stands
    }

    float DgRockBottom(DgObs o, Vector3 mn, Vector3 mx)
    {
        float b = float.MaxValue;
        int c0 = System.Math.Clamp((int)((mn.X - 0.3f - o.Bx) / DgRockCell), 0, o.BW - 1), c1 = System.Math.Clamp((int)((mx.X + 0.3f - o.Bx) / DgRockCell), 0, o.BW - 1);
        int r0 = System.Math.Clamp((int)((mn.Z - 0.3f - o.Bz) / DgRockCell), 0, o.BH - 1), r1 = System.Math.Clamp((int)((mx.Z + 0.3f - o.Bz) / DgRockCell), 0, o.BH - 1);
        for (int r = r0; r <= r1; r++) for (int c = c0; c <= c1; c++) b = Mathf.Min(b, o.Bot[r * o.BW + c]);
        return b;
    }

    bool DgRockHits(DgObs o, Vector3 mn, Vector3 mx)
    {
        if (o.Bot == null) DgRockRaster(o);
        if (!o.Rock) return true;
        int c0 = System.Math.Clamp((int)((mn.X - 0.3f - o.Bx) / DgRockCell), 0, o.BW - 1), c1 = System.Math.Clamp((int)((mx.X + 0.3f - o.Bx) / DgRockCell), 0, o.BW - 1);
        int r0 = System.Math.Clamp((int)((mn.Z - 0.3f - o.Bz) / DgRockCell), 0, o.BH - 1), r1 = System.Math.Clamp((int)((mx.Z + 0.3f - o.Bz) / DgRockCell), 0, o.BH - 1);
        for (int r = r0; r <= r1; r++) for (int c = c0; c <= c1; c++) if (o.Bot[r * o.BW + c] < mx.Y + 0.3f) return true;
        return false;
    }
    List<DgObs> _dgObs;

    static float DgClampY(DgLayout L, float y) => L.MaxFloor is float mf && y > mf ? mf : y;

    // hook (DgPrepare, before the stubs are fitted): the floor never above the safe floor
    void DgSafeFloor(DgSettings s, DgLayout L)
    {
        if (L.MaxFloor is not float mf) return;
        float y = L.FloorY ?? (s.HeightAbsolute ? s.Height : SampleTerrain(s.X, -s.Z) + s.Height);
        if (y > mf) L.FloorY = mf;
    }

    static bool DgInGrid(DgLayout L, (int, int) c) => c.Item1 >= 0 && c.Item2 >= 0 && c.Item1 < L.W && c.Item2 < L.H;

    // map prefabs near the dungeon (Unity-space boxes); trees, bushes, pickups and resource nodes are left out
    static bool DgObsSkip(string p)
    {
        if (p == null) return true;
        p = p.ToLowerInvariant();
        return p.Contains("/autospawn/resource/") || p.Contains("/autospawn/collectable/") || p.Contains("/foliage/") || p.Contains("bush") || p.Contains("/trees/")
            || p.Contains("clutter") || p.Contains("/content/nature/plants") || p.Contains("/volumes_and_triggers/");
    }

    void DgGatherObs(DgSettings s, DgLayout L)
    {
        float sp = DgSpacing(s.Set), reach = 30f + (s.Set == 2 ? DgRampLen * 20 + 12f : 0f);
        float hx = L.W * sp * 0.5f + reach, hz = L.H * sp * 0.5f + reach;
        _dgObs = new List<DgObs>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            if (DgObsSkip(p)) continue;
            if (!InstanceAabb(ins, out var g) || g.Size.X > 1500f || g.Size.Z > 1500f) continue;
            var mn = new Vector3(g.Position.X, g.Position.Y, -g.End.Z); var mx = new Vector3(g.End.X, g.End.Y, -g.Position.Z);
            if (mx.X < s.X - hx || mn.X > s.X + hx || mx.Z < s.Z - hz || mn.Z > s.Z + hz) continue;
            string lp = p.ToLowerInvariant();
            _dgObs.Add(new DgObs { Min = mn, Max = mx, Name = System.IO.Path.GetFileNameWithoutExtension(p), Ins = ins, Rock = lp.Contains("cliff") || lp.Contains("rock") || lp.Contains("/nature/") || lp.Contains("formation") });
        }
        ManholeClearanceDgGather();   // clear50 (ManholeClearance.cs): underground parts kept 20 m away, manhole spots
    }

    // Unity-space bounds of a planned piece (null = not checked: trigger volumes, the manhole pads)
    (Vector3 min, Vector3 max)? DgItemBox(DgItem it)
    {
        if (it.Path == DgTerrainTrig || it.Path == DgWaterTrig || it.Path == DgBlendPath) return null;
        var b = DgBoxOf(it.Path);
        var lo = b.Position; var hi = b.End;
        if (it.Path == DgLadderPath) hi.Y = Mathf.Min(hi.Y, 4.9f);   // the tube part: the shaft and its ground patch are the manhole
        var q = it.URot ?? DgUnityYaw(it.Yaw);
        Vector3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn;
        for (int k = 0; k < 8; k++)
        {
            var c = new Vector3((k & 1) == 0 ? lo.X : hi.X, (k & 2) == 0 ? lo.Y : hi.Y, (k & 4) == 0 ? lo.Z : hi.Z) * it.Scale;
            var w = it.Pos + q * c;
            mn = mn.Min(w); mx = mx.Max(w);
        }
        return (mn, mx);
    }

    // lowest ground over a box's footprint (+ margin), Unity x / z
    float DgMinGround(Vector3 mn, Vector3 mx, float margin)
    {
        float step = Mathf.Clamp(_heightSize / (float)(_heightRes - 1), 0.75f, 2f);
        float x0 = mn.X - margin, x1 = mx.X + margin, z0 = mn.Z - margin, z1 = mx.Z + margin, g = float.MaxValue;
        int nx = System.Math.Max(1, Mathf.CeilToInt((x1 - x0) / step)), nz = System.Math.Max(1, Mathf.CeilToInt((z1 - z0) / step));
        for (int i = 0; i <= nx; i++) for (int j = 0; j <= nz; j++) g = Mathf.Min(g, HeightAt(x0 + (x1 - x0) * i / nx, -(z0 + (z1 - z0) * j / nz)));
        return g;
    }

    DgObs DgHitObs(Vector3 mn, Vector3 mx)
    {
        if (_dgObs == null) return null;
        if (ManholeClearanceDgHit(mn, mx) is DgObs u) return u;   // clear50: tunnels, caves, other sewers, labs, monuments within 20 m
        foreach (var o in _dgObs)
            if (mn.X < o.Max.X + 0.3f && mx.X > o.Min.X - 0.3f && mn.Y < o.Max.Y + 0.3f && mx.Y > o.Min.Y - 0.3f && mn.Z < o.Max.Z + 0.3f && mx.Z > o.Min.Z - 0.3f && (!o.Rock || DgRockHits(o, mn, mx))) return o;
        return null;
    }

    // hook (DgStubFit): a stub that leaves the ground, ends under water or hits a prefab scores badly
    float DgStubPenalty(DgLadder l, float floor, Vector3 o)
    {
        if (l.D < 0 || _heightRaw == null) return 0f;
        float pen = l.Ground < 0.5f ? 500f : 0f;
        var dir = DgDirV(l.D); var side = new Vector3(dir.Z, 0, -dir.X);
        var e = o + new Vector3(l.Edge.Item1, 0, l.Edge.Item2) * 6f + dir * 3f;
        float len = DgRampLen * l.Levels;
        for (float t = 0; t <= len; t += 1.5f)
        {
            float top = floor + DgStubFloorHi(Mathf.Min(len, t + 1.5f), l.Levels) + 4.9f;
            for (float w = -3.5f; w <= 3.51f; w += 1.75f)
            {
                var p = e + dir * t + side * w;
                if (HeightAt(p.X, -p.Z) < top + DgStubCover) return pen + 1000f;
            }
        }
        if (_dgObs != null)
        {
            var a = e; var b = e + dir * (len + 3.5f);
            var mn = new Vector3(Mathf.Min(a.X, b.X), floor - 0.6f, Mathf.Min(a.Z, b.Z)) - new Vector3(2.5f, 0, 2.5f);
            var mx = new Vector3(Mathf.Max(a.X, b.X), floor + DgRampRise * l.Levels + 5f, Mathf.Max(a.Z, b.Z)) + new Vector3(2.5f, 0, 2.5f);
            if (DgHitObs(mn, mx) != null) pen += 1000f;
        }
        pen += ManholeClearanceStubPen(l);   // clear50: the manhole's ground clear of paths, prefabs, water, steep ground
        return pen;
    }

    // remove cells / rooms from the layout and keep the biggest connected network
    static void DgDropCells(DgLayout L, HashSet<(int, int)> cells, HashSet<DgRoom> rooms)
    {
        var m = L.Mask;
        foreach (var r in rooms)
        {
            L.Rooms.Remove(r);
            foreach (var (cell, d, _) in r.Doors)
            {
                var o = (cell.Item1 + DgDirs[d].di, cell.Item2 + DgDirs[d].dj); int od = (d + 2) & 3;
                L.Sockets.Remove((o, od));
                if (m.ContainsKey(o)) m[o] &= ~(1 << od);
            }
        }
        foreach (var c in cells)
        {
            if (!m.Remove(c)) continue;
            L.Entrance.Remove(c);
            for (int d = 0; d < 4; d++) { var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj); if (m.ContainsKey(n)) m[n] &= ~(1 << ((d + 2) & 3)); }
        }
        // rooms whose door cell went: the door goes; a room without doors goes
        foreach (var r in L.Rooms.ToList())
        {
            r.Doors.RemoveAll(dd => !m.ContainsKey((dd.cell.Item1 + DgDirs[dd.d].di, dd.cell.Item2 + DgDirs[dd.d].dj)));
            if (r.Doors.Count == 0) L.Rooms.Remove(r);
        }
        // components over open sides (+ a room joins its door cells)
        var comp = new Dictionary<(int, int), int>(); int nc = 0;
        foreach (var start in m.Keys.OrderBy(k => k.Item2).ThenBy(k => k.Item1))
        {
            if (comp.ContainsKey(start)) continue;
            var q = new Queue<(int, int)>(); q.Enqueue(start); comp[start] = nc;
            while (q.Count > 0)
            {
                var c = q.Dequeue();
                for (int d = 0; d < 4; d++)
                {
                    if ((m[c] & (1 << d)) == 0) continue;
                    var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj);
                    if (m.ContainsKey(n) && !comp.ContainsKey(n)) { comp[n] = nc; q.Enqueue(n); }
                }
                foreach (var r in L.Rooms)
                {
                    var outs = r.Doors.Select(dd => (dd.cell.Item1 + DgDirs[dd.d].di, dd.cell.Item2 + DgDirs[dd.d].dj)).ToList();
                    if (!outs.Contains(c)) continue;
                    foreach (var o in outs) if (m.ContainsKey(o) && !comp.ContainsKey(o)) { comp[o] = nc; q.Enqueue(o); }
                }
            }
            nc++;
        }
        if (nc > 1)
        {
            int keep = comp.GroupBy(kv => kv.Value).OrderByDescending(g => g.Count()).First().Key;
            foreach (var kv in comp) if (kv.Value != keep) { m.Remove(kv.Key); L.Entrance.Remove(kv.Key); }
            foreach (var r in L.Rooms.ToList())
            {
                r.Doors.RemoveAll(dd => !m.ContainsKey((dd.cell.Item1 + DgDirs[dd.d].di, dd.cell.Item2 + DgDirs[dd.d].dj)));
                if (r.Doors.Count == 0) L.Rooms.Remove(r);
            }
        }
        L.Sockets.RemoveWhere(sk => !m.ContainsKey(sk.Item1));
        // a socket whose room went: the outside cell keeps no side towards it
        foreach (var c in m.Keys.ToList())
            for (int d = 0; d < 4; d++)
            {
                if ((m[c] & (1 << d)) == 0) continue;
                var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj);
                if (!m.ContainsKey(n) && DgInGrid(L, n) && !L.Sockets.Contains((c, d))) m[c] &= ~(1 << d);
            }
        foreach (var c in m.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList()) if (m.Count > 1) m.Remove(c);
        L.DeadEnds = L.Junctions = 0;
        foreach (var kv in m) { if (L.Entrance.Contains(kv.Key)) continue; int b = DgBits(kv.Value); if (b == 1) L.DeadEnds++; else if (b >= 3) L.Junctions++; }
    }

    // The plan, made safe: floor lowered / pieces dropped / stubs replaced until every piece is under the ground and clear
    // of other prefabs. s may be changed (in-grid ladders → ramp levels); pass a copy.
    // dungeon47: the plan that is returned is always the one that was checked last (a plan rebuilt after the last check,
    // e.g. when every cell was dropped or entrances moved, used to be placed unchecked, at the asked height); ground cover
    // is measured on the ground as it will be after the manholes are levelled; a last pass leaves out whatever still pokes
    // out instead of placing it.
    List<DgItem> DgSafePlan(DgSettings s, DgLayout L, out int missing)
    {
        L.MaxFloor = null; L.BadStubs.Clear(); L.SafeHits.Clear(); L.SafeDropped = L.SafeStubs = L.SafeRooms = L.SafeValley = L.SafeTouch = 0; L.SafeLowered = 0; L.SafeLevels = false; L.SafeFinal = 0;
        List<DgItem> items = null; missing = 0;
        if (_heightRaw == null) return DgPlan(s, L, out missing);
        DgGatherObs(s, L);
        float? asked = null;
        for (int pass = 0; pass < 4 && L.Mask.Count > 0; pass++)
        {
            bool clean = false;
            for (int iter = 0; iter < 30; iter++)
            {
                items = DgPlan(s, L, out missing);
                var o = DgOrigin(s, L);
                asked ??= o.Y;
                // in-grid ladders that would sit in a pit once the floor went down: ramp levels instead
                if (s.Set == 2 && s.Levels == 0 && L.MaxFloor != null && L.Ladders.Any(l => l.D < 0 && l.Ground - (o.Y + DgDiscY) > 3f))
                {
                    float diff = L.Ladders.Where(l => l.D < 0).Max(l => l.Ground - (o.Y + DgDiscY));
                    s.Levels = System.Math.Clamp(Mathf.CeilToInt(diff / DgRampRise), 1, 20); L.SafeLevels = true; L.BadStubs.Clear();
                    continue;
                }
                float need = float.MaxValue;
                var badCells = new HashSet<(int, int)>(); var badRooms = new HashSet<DgRoom>(); var badStubs = new HashSet<DgLadder>();
                var deep = new List<((int, int) cell, DgRoom room, float need)>();
                DgCheckItems(s, L, items, o, badCells, badRooms, badStubs, deep);
                float floorLim = asked.Value - DgMaxExtra;
                foreach (var (cell, room, nd) in deep)
                {
                    if (nd < floorLim) { if (room != null) badRooms.Add(room); else if (badCells.Add(cell)) L.SafeValley++; }
                    else need = Mathf.Min(need, nd);
                }
                bool changed = DgApplyBad(L, badCells, badRooms, badStubs);
                if (need < o.Y - 0.01f) { L.MaxFloor = need; changed = true; }
                if (L.Mask.Count == 0) break;
                if (!changed) { clean = true; break; }
            }
            if (L.Mask.Count == 0) break;
            if (!clean) items = DgPlan(s, L, out missing);
            // entrances whose ground would have to move a lot (a crater or a mound) or whose route still fails: left out
            bool moved = false;
            for (int k = 0; k < 6 && s.Set == 2; k++)
            {
                var o = DgOrigin(s, L);
                var bad = L.Ladders.Where(l => Mathf.Abs(l.Ground - (o.Y + DgLadderTop(l))) > 6f || l.Ground < 0.5f || (l.D >= 0 && DgStubPenalty(l, o.Y, new Vector3(o.X, 0, o.Z)) >= 1000f) || ManholeClearanceLadderBad(l)).ToList();
                if (bad.Count == 0) break;
                foreach (var l in bad) if (L.BadStubs.Add(l.D >= 0 ? (l.Edge, l.D) : (l.Cell, -1))) L.SafeStubs++;
                items = DgPlan(s, L, out missing); moved = true;
            }
            if (clean && !moved) break;   // the plan in hand is the checked one
        }
        // last word on the plan that is placed: anything still out of the ground or touching a prefab is left out, no more lowering
        for (int g = 0; g < 12 && L.Mask.Count > 0; g++)
        {
            items ??= DgPlan(s, L, out missing);
            var o = DgOrigin(s, L);
            var badCells = new HashSet<(int, int)>(); var badRooms = new HashSet<DgRoom>(); var badStubs = new HashSet<DgLadder>();
            var deep = new List<((int, int) cell, DgRoom room, float need)>();
            DgCheckItems(s, L, items, o, badCells, badRooms, badStubs, deep);
            foreach (var (cell, room, _) in deep) if (room != null) badRooms.Add(room); else badCells.Add(cell);
            if (s.Set == 2) foreach (var l in L.Ladders.Where(l => Mathf.Abs(l.Ground - (o.Y + DgLadderTop(l))) > 6f || l.Ground < 0.5f || ManholeClearanceLadderBad(l))) badStubs.Add(l);
            int before = L.Mask.Count;
            if (!DgApplyBad(L, badCells, badRooms, badStubs)) break;
            L.SafeFinal += before - L.Mask.Count + badRooms.Count + badStubs.Count;
            items = DgPlan(s, L, out missing);
        }
        if (L.Mask.Count == 0) { items = new List<DgItem>(); missing = 0; }
        items ??= new List<DgItem>();
        if (s.Set == 2 && s.Ladders > 0 && L.Ladders.Count < s.Ladders && L.Mask.Count > 0) L.Warnings.Add($"{L.Ladders.Count} of {s.Ladders} ladder entrances fit (no other spot keeps its route under the ground, its manhole out of the water and near the ground)");
        _dgObs = null; _manholeClearanceDg = null;
        var fo = DgOrigin(s, L);
        L.SafeLowered = asked is float a0 && L.Mask.Count > 0 ? Mathf.Max(0f, a0 - fo.Y) : 0f;
        if (L.Mask.Count == 0) L.Warnings.Add($"no part of it fits here: every cell would be out of the ground, under a valley or rock more than {DgMaxExtra:0} m below the set floor, or touching {(L.SafeHits.Count > 0 ? string.Join(", ", L.SafeHits.Take(3)) : "other prefabs")}; pick another spot");
        if (L.SafeLowered > 0.05f) L.Warnings.Add($"floor {L.SafeLowered:0.0} m deeper than set so every piece has {DgCover:0} m of ground above it");
        if (L.SafeDropped > 0 && L.Mask.Count > 0) L.Warnings.Add($"{L.SafeDropped} cells left out ({L.SafeValley} under valleys or rocks more than {DgMaxExtra:0} m below the set floor, {L.SafeTouch} touching {(L.SafeHits.Count > 0 ? string.Join(", ", L.SafeHits.Take(3)) : "other prefabs")}, the rest cut off from the network)");
        if (L.SafeRooms > 0) L.Warnings.Add($"{L.SafeRooms} rooms left out");
        if (L.SafeStubs > 0) L.Warnings.Add($"{L.SafeStubs} entrance routes moved (they came out of the ground, under water or into a prefab)");
        if (L.SafeLevels) L.Warnings.Add($"entrances now climb {s.Levels} ramp level{(s.Levels == 1 ? "" : "s")} so the sewer stays under the ground");
        ManholeClearanceDgNote(L);   // clear50
        return items;
    }

    // drops bad cells / rooms and marks bad entrance routes; true when anything changed
    static bool DgApplyBad(DgLayout L, HashSet<(int, int)> badCells, HashSet<DgRoom> badRooms, HashSet<DgLadder> badStubs)
    {
        bool changed = false;
        if (badCells.Count > 0 || badRooms.Count > 0)
        {
            int before = L.Mask.Count;
            DgDropCells(L, badCells, badRooms);
            L.SafeDropped += System.Math.Max(0, before - L.Mask.Count); L.SafeRooms += badRooms.Count;
            changed = true;
        }
        foreach (var l in badStubs)
        {
            var key = l.D >= 0 ? (l.Edge, l.D) : (l.Cell, -1);
            if (L.BadStubs.Add(key)) { L.SafeStubs++; changed = true; }
        }
        return changed;
    }

    // one look at a plan: pieces touching other prefabs (bad), pieces short of ground cover (deep: the floor they need),
    // entrance routes that fail. Cover is measured over each piece's whole turned box on the ground as it will be once
    // the manholes are levelled (dungeon47).
    void DgCheckItems(DgSettings s, DgLayout L, List<DgItem> items, Vector3 o, HashSet<(int, int)> badCells, HashSet<DgRoom> badRooms, HashSet<DgLadder> badStubs, List<((int, int) cell, DgRoom room, float need)> deep)
    {
        var pads = DgPads(L, o);
        foreach (var it in items)
        {
            var bx = DgItemBox(it);
            if (bx == null) continue;
            var (mn, mx) = bx.Value;
            bool inGrid = DgInGrid(L, it.Cell);
            var lad = inGrid ? null : L.Ladders.FirstOrDefault(l => l.D >= 0 && l.Cell.Equals(it.Cell));
            var room = inGrid && !L.Mask.ContainsKey(it.Cell) ? L.Rooms.FirstOrDefault(r => r.Cells.Contains(it.Cell)) : null;
            var hit = DgHitObs(mn, mx);
            if (hit != null)
            {
                if (hit.Rock && hit.Bot != null && lad == null && inGrid)
                {   // a rock or cliff reaching under the ground: go under it
                    float rb = DgRockBottom(hit, mn, mx);
                    if (rb < float.MaxValue) { deep.Add((it.Cell, room, o.Y - (mx.Y + 0.5f - rb) - 0.05f)); continue; }
                }
                if (L.SafeHits.Count < 6 && !L.SafeHits.Contains(hit.Name)) L.SafeHits.Add(hit.Name);
                if (lad != null) badStubs.Add(lad); else if (room != null) badRooms.Add(room); else if (inGrid && badCells.Add(it.Cell)) L.SafeTouch++;
                continue;
            }
            if (lad != null || s.Set != 2) continue;   // stubs: DgStubPenalty checks them along their length; event tunnels are open-topped (built on or above the ground on purpose)
            float g = DungeonUndergroundDgMinGround(mn, mx, 1f, pads);
            float lack = mx.Y + DgCover - g;
            if (lack <= 0f) continue;
            if (!inGrid) { var l2 = L.Ladders.FirstOrDefault(l => l.Cell.Equals(it.Cell)); if (l2 != null) badStubs.Add(l2); continue; }
            deep.Add((it.Cell, room, o.Y - lack - 0.05f));
        }
        // stubs still bad after DgStubFit (no level count fits): another edge
        foreach (var l in L.Ladders.Where(l => l.D >= 0 && DgStubPenalty(l, o.Y, new Vector3(o.X, 0, o.Z)) >= 1000f)) badStubs.Add(l);
    }

    // manhole levelling (DgTerrainOps): shaft, the level it sits on, flat radius
    List<(Vector3 shaft, float y0, float flat)> DgPads(DgLayout L, Vector3 o)
    {
        var res = new List<(Vector3, float, float)>();
        if (L.Ladders.Count == 0) return res;
        var mh = DgManholeShape();
        foreach (var l in L.Ladders) res.Add((l.Shaft, o.Y + DgRampRise * l.Levels, Mathf.Max(mh.ROut, DgPadReach(l) + 0.5f)));
        return res;
    }

    // ground at Unity x / z after the manholes are levelled (first manhole in reach wins, as in DgTerrainOps)
    float DgGround(List<(Vector3 shaft, float y0, float flat)> pads, float x, float z)
    {
        float h = HeightAt(x, -z);
        foreach (var (sh, y0, flat) in pads)
        {
            float d = new Vector2(x - sh.X, z - sh.Z).Length();
            if (d >= flat + DgFlatFall) continue;
            var mh = DgManholeShape();
            float tt = d <= flat ? 1f : 1f - (d - flat) / DgFlatFall, w = tt * tt * (3 - 2 * tt);
            return Mathf.Lerp(h, y0 + (d < mh.ROut ? mh.Y(d) : mh.Rim) - 0.03f, w);
        }
        return h;
    }

    float DungeonUndergroundDgMinGround(Vector3 mn, Vector3 mx, float margin, List<(Vector3 shaft, float y0, float flat)> pads)
    {
        bool near = false;
        foreach (var (sh, _, flat) in pads)
        {
            float r = margin + flat + DgFlatFall;
            if (sh.X > mn.X - r && sh.X < mx.X + r && sh.Z > mn.Z - r && sh.Z < mx.Z + r) { near = true; break; }
        }
        if (!near) return DgMinGround(mn, mx, margin);
        float step = Mathf.Clamp(_heightSize / (float)(_heightRes - 1), 0.75f, 2f);
        float x0 = mn.X - margin, x1 = mx.X + margin, z0 = mn.Z - margin, z1 = mx.Z + margin, g = float.MaxValue;
        int nx = System.Math.Max(1, Mathf.CeilToInt((x1 - x0) / step)), nz = System.Math.Max(1, Mathf.CeilToInt((z1 - z0) / step));
        for (int i = 0; i <= nx; i++) for (int j = 0; j <= nz; j++) g = Mathf.Min(g, DgGround(pads, x0 + (x1 - x0) * i / nx, z0 + (z1 - z0) * j / nz));
        return g;
    }

    // ---------------------------------------------------------------- checks on placed pieces (verifier + build report)
    // every placed piece of a sewer / dungeon: ground over its footprint vs its top, other prefabs' boxes it touches
    List<string> DgCheckPlaced(List<Inst> made, float cover)
    {
        var bad = new List<string>();
        var mine = new HashSet<Inst>(made);
        var others = new List<DgObs>();
        if (made.Count == 0) return bad;
        GAABBU(made, out var amn, out var amx);
        foreach (var ins in instances)
        {
            if (mine.Contains(ins) || !InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            if (DgObsSkip(p) || !InstanceAabb(ins, out var g) || g.Size.X > 1500f || g.Size.Z > 1500f) continue;
            var mn = new Vector3(g.Position.X, g.Position.Y, -g.End.Z); var mx = new Vector3(g.End.X, g.End.Y, -g.Position.Z);
            if (mx.X < amn.X || mn.X > amx.X || mx.Z < amn.Z || mn.Z > amx.Z || mx.Y < amn.Y || mn.Y > amx.Y) continue;
            string lp = p.ToLowerInvariant();
            others.Add(new DgObs { Min = mn, Max = mx, Name = System.IO.Path.GetFileNameWithoutExtension(p), Ins = ins, Rock = lp.Contains("cliff") || lp.Contains("rock") || lp.Contains("/nature/") || lp.Contains("formation") });
        }
        foreach (var ins in made)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins);
            if (p == DgTerrainTrig || p == DgWaterTrig || p == DgBlendPath) continue;
            var xf = ins.Node.GlobalTransform;
            // the piece's own Unity box (from the same local bounds the plan uses), placed by the node's transform
            var b = DgBoxOf(p); var lo = b.Position; var hi = b.End;
            if (p == DgLadderPath) hi.Y = Mathf.Min(hi.Y, 4.9f);
            Vector3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn;
            for (int k = 0; k < 8; k++)
            {
                var c = new Vector3((k & 1) == 0 ? lo.X : hi.X, (k & 2) == 0 ? lo.Y : hi.Y, (k & 4) == 0 ? lo.Z : hi.Z);
                var w = xf * new Vector3(c.X, c.Y, -c.Z); var u = new Vector3(w.X, w.Y, -w.Z);
                mn = mn.Min(u); mx = mx.Max(u);
            }
            if (p == DgRampPath)
            {   // a ramp climbs 6 m over its 15 m: its top follows the floor, not its box
                float worst = float.MaxValue; Vector3 wp = default;
                for (float t = 0; t <= DgRampLen; t += 1f)
                    for (float w = -2.5f; w <= 2.51f; w += 1.25f)
                    {
                        var top = xf * new Vector3(-t, DgStubFloorHi(Mathf.Min(DgRampLen, t + 1f), 1) + 4.9f, -w);
                        float lack = HeightAt(top.X, top.Z) - top.Y;
                        if (lack < worst) { worst = lack; wp = top; }
                    }
                if (worst < cover) bad.Add($"ramp at ({wp.X:0},{-wp.Z:0}) only {worst:0.0} m under the ground");
            }
            else
            {
            float gnd = cover < -100f ? float.MaxValue : DgMinGround(mn, mx, 0.5f);
            if (gnd < mx.Y + cover) bad.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} at ({(mn.X + mx.X) * 0.5f:0},{(mn.Z + mx.Z) * 0.5f:0}) top {mx.Y:0.0} ground {gnd:0.0}");
            }
            var keep = _dgObs; _dgObs = others;
            var hit = DgHitObs(mn + new Vector3(0.3f, 0.3f, 0.3f), mx - new Vector3(0.3f, 0.3f, 0.3f));   // exact touch, not the plan's 0.3 m margin
            _dgObs = keep;
            if (hit != null) bad.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} touches {hit.Name}");
        }
        return bad;
    }

    void GAABBU(List<Inst> made, out Vector3 mn, out Vector3 mx)
    {
        mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); mx = -mn;
        foreach (var ins in made)
        {
            if (!InstAlive(ins) || !InstanceAabb(ins, out var g)) continue;
            mn = mn.Min(new Vector3(g.Position.X, g.Position.Y, -g.End.Z)); mx = mx.Max(new Vector3(g.End.X, g.End.Y, -g.Position.Z));
        }
    }
}
