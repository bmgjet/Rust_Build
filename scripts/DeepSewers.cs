using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Deep sewers: "Depth below ground" adds ramp levels between the sewer and its ladder entrances.
// sewer_tunnel_1500up600 (measured): a tube running from its origin along -X for 15 m whose floor rises from 0 to 6 m;
// both ends are the standard 4.5 m tube ring (low end x 0 y 0..4.5, high end x -15 y 6..10.49), so ramps chain end to end
// and meet the 3 m ladder piece. With levels > 0 every ladder entrance is a stub leaving the grid at an edge cell:
// edge cell side → n ramps (15 m along, 6 m up each) → sewer_tunnel_300_high_ladder → concrete cap. Stubs run outside the
// grid in straight lines away from it, so they never cross the maze, rooms or each other. The deepest-fitting entrance uses
// the set levels; every other one gets the level count that brings its manhole closest to its own ground.
public partial class Main
{
    const string DgRampPath = DgSewerRoot + "sewer_tunnel_1500up600.prefab";
    const float DgRampLen = 15f, DgRampRise = 6f;

    sealed partial class DgSettings { public int Levels; }
    sealed partial class DgLayout
    {
        public readonly Dictionary<(int, int), (float bottom, float top, bool shaft)> StubCells = new();
        public bool StubSide((int, int) c, int d) => Ladders.Any(l => l.D == d && l.Edge.Equals(c));
    }

    static float DgLadderTop(DgLadder l) => DgDiscY + DgRampRise * l.Levels;
    static Vector3 DgDirV(int d) => new Vector3(DgDirs[d].di, 0, DgDirs[d].dj);

    // stub sides are part of the mask while the plan is made; a new prepare starts from the plain maze
    static void DgStubReset(DgLayout L)
    {
        foreach (var l in L.Ladders) if (l.D >= 0 && L.Mask.ContainsKey(l.Edge)) L.Mask[l.Edge] &= ~(1 << l.D);
        L.StubCells.Clear();
    }

    // ladder for a stub of n levels from edge cell c towards d (o = grid origin, y unused)
    DgLadder DgStubAt(Vector3 o, (int, int) c, int d, int n)
    {
        float t = 3f + DgRampLen * n + 1.5f;   // cell centre → shaft along the stub
        var shaft = o + new Vector3(c.Item1, 0, c.Item2) * 6f + DgDirV(d) * t;
        int j = (int)((t - 3f) / 6f) + 1;
        return new DgLadder { Edge = c, D = d, Levels = n, K = (d + 1) & 3, Shaft = shaft, Cell = (c.Item1 + DgDirs[d].di * j, c.Item2 + DgDirs[d].dj * j), Ground = HeightAt(shaft.X, -shaft.Z) };
    }

    void DgStubCandidates(DgSettings s, DgLayout L, Vector3 o, List<DgLadder> cand)
    {
        float lim = _heightSize * 0.5f - 12f;
        int n = System.Math.Clamp(s.Levels, 1, 20);
        foreach (var kv in L.Mask.OrderBy(k => k.Key.Item2).ThenBy(k => k.Key.Item1))
            for (int d = 0; d < 4; d++)
            {
                int ni = kv.Key.Item1 + DgDirs[d].di, nj = kv.Key.Item2 + DgDirs[d].dj;
                if (ni >= 0 && nj >= 0 && ni < L.W && nj < L.H) continue;
                var l = DgStubAt(o, kv.Key, d, n);
                if (Mathf.Abs(l.Shaft.X) > lim || Mathf.Abs(l.Shaft.Z) > lim) continue;
                if (!ManholeClearanceStubAnyOk(o, kv.Key, d)) continue;   // clear50: no level count gives this edge a clear manhole
                cand.Add(l);
            }
    }

    // after the floor is known: level count per stub (closest manhole to its ground), open the edge cell's side
    void DgStubFit(DgSettings s, DgLayout L, Vector3 o)
    {
        if (!L.Ladders.Any(l => l.D >= 0)) return;
        float floor = L.FloorY ?? (s.HeightAbsolute ? s.Height : SampleTerrain(s.X, -s.Z) + s.Height);
        for (int i = 0; i < L.Ladders.Count; i++)
        {
            var l = L.Ladders[i];
            if (l.D < 0) continue;
            DgLadder best = l; float be = Mathf.Abs(l.Ground - floor - DgLadderTop(l)) + DgStubPenalty(l, floor, o);   // gen35: DgStubPenalty (DungeonUnderground.cs)
            for (int n = 1; n <= 20; n++)
            {
                if (n == l.Levels) continue;
                var c = DgStubAt(o, l.Edge, l.D, n);
                float e = Mathf.Abs(c.Ground - floor - DgLadderTop(c)) + DgStubPenalty(c, floor, o);
                if (e < be - 0.01f) { be = e; best = c; }
            }
            L.Ladders[i] = best;
        }
        foreach (var l in L.Ladders) if (l.D >= 0) L.Mask[l.Edge] |= 1 << l.D;
    }

    // Floor height (above the sewer floor) along a stub at distance t from the edge: lower / upper bound of the ramp's
    // floor (it rises a little faster than linear and is flat over its last ~2 m).
    static float DgStubFloorLo(float t, int n) => t >= DgRampLen * n ? DgRampRise * n : DgRampRise * (int)(t / DgRampLen) + DgRampRise * (t % DgRampLen) / DgRampLen;
    static float DgStubFloorHi(float t, int n) => t >= DgRampLen * n ? DgRampRise * n : DgRampRise * (int)(t / DgRampLen) + DgRampRise * Mathf.Min(1f, (t % DgRampLen) / 12.5f);

    void DgStubItems(DgLayout L, Vector3 o, List<DgItem> items, System.Func<Vector3, int, (int, int), DgItem> cap)
    {
        foreach (var l in L.Ladders)
        {
            if (l.D < 0) continue;
            var dir = DgDirV(l.D); var up = new Vector3(0, DgRampRise, 0);
            var e = o + new Vector3(l.Edge.Item1, 0, l.Edge.Item2) * 6f + dir * 3f;
            for (int i = 0; i < l.Levels; i++) items.Add(new DgItem { Path = DgRampPath, Pos = e + dir * (DgRampLen * i) + up * i, Yaw = l.K * 90, Cell = l.Cell });
            var p = e + dir * (DgRampLen * l.Levels) + up * l.Levels;
            items.Add(new DgItem { Path = DgLadderPath, Pos = p, Yaw = l.K * 90, Cell = l.Cell });
            items.Add(cap(p + dir * 3f, l.D, l.Cell));
            l.Shaft = p + dir * 1.5f;
            float len = DgRampLen * l.Levels + 3f;
            for (int j = 0; j * 6f < len; j++)
            {
                float t0 = j * 6f, t1 = Mathf.Min(len, t0 + 6f);
                var c = (l.Edge.Item1 + DgDirs[l.D].di * (j + 1), l.Edge.Item2 + DgDirs[l.D].dj * (j + 1));
                L.StubCells[c] = (DgStubFloorLo(t0, l.Levels) - 0.5f, DgStubFloorHi(t1, l.Levels) + 4.5f + 1f, c.Equals(l.Cell));
            }
        }
    }

    // one terrain + water box per stub cell (stubs climb, so they get their own boxes instead of the 4 × 4 tiles)
    void DgStubTriggers(DgLayout L, Vector3 o, List<DgItem> items, GAABB unit, System.Func<string, GAABB, Vector3, Vector3, (int, int), DgItem> box)
    {
        foreach (var kv in L.StubCells.OrderBy(k => k.Key.Item2).ThenBy(k => k.Key.Item1))
        {
            var c = o + new Vector3(kv.Key.Item1, 0, kv.Key.Item2) * 6f;
            var (lo, hi, _) = kv.Value;
            var centre = new Vector3(c.X, o.Y + (lo + hi) * 0.5f, c.Z); var size = new Vector3(7f, hi - lo, 7f);
            items.Add(box(DgTerrainTrig, unit, centre, size, kv.Key));
            items.Add(box(DgWaterTrig, unit, centre, size, kv.Key));
        }
    }

    int DgStubExposed(DgLayout L, Vector3 o)
    {
        int n = 0;
        foreach (var kv in L.StubCells)
        {
            if (kv.Value.shaft) continue;
            var c = o + new Vector3(kv.Key.Item1, 0, kv.Key.Item2) * 6f;
            if (HeightAt(c.X, -c.Z) < o.Y + kv.Value.top + 0.3f) n++;
        }
        return n;
    }

    // preview: the stubs as cyan ribbons from the edge cell to the shaft
    void DgPreviewStubs(DgLayout L, Vector3 o, System.Action<Vector3, Vector3, Vector3, Vector3, Color> quad)
    {
        foreach (var l in L.Ladders)
        {
            if (l.D < 0) continue;
            var dir = DgDirV(l.D); var side = new Vector3(dir.Z, 0, -dir.X) * 0.9f;
            var a = o + new Vector3(l.Edge.Item1, 0, l.Edge.Item2) * 6f + dir * 3f; var b = new Vector3(l.Shaft.X, o.Y, l.Shaft.Z);
            a.Y = b.Y = o.Y;
            quad(a - side, b - side, b + side, a + side, new Color(0.25f, 0.9f, 1f, 0.85f));
        }
    }
}
