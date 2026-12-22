using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GQuat = Godot.Quaternion;
using GTransform = Godot.Transform3D;
using Node = Godot.Node;

namespace RustBuild;

// Manhole fit for the sewer ladder entrances, and clearance around buildable rooms.
//   • sewer_tunnel_300_high_ladder (measured): the road_ground_layer surface is the manhole's ground patch, a ring
//     around the shaft at local (-1.5, 0) from r ≈ 1.1 (the opening) to r ≈ 3.5, y 8.93 … 9.21 (higher towards the collar).
//     The ground is fitted to that ring's own height profile (was flat 0.15 m under 8.9, so the patch floated and the
//     manhole looked sunk), kept at the rim height a little past the ring, then eased into the natural ground.
//   • Alpha: the editor (and the game's terrain shader) samples the alpha map bilinearly at texel centres, so the hole is
//     roughly the union of the cleared texels' squares. Only texels whose square touches the opening are cleared; with
//     coarse alpha maps (2–3 m texels on big maps) those squares still reach past the ground patch, so a ring of
//     terrain_blend_cube slabs pads the gap between the patch's rim and the hole's outer edge.
//   • Topology: Building is painted under the patch and the padding (as monuments do), so nothing spawns on it.
//   • Buildable rooms: sewer pieces' environment volumes (Underground) fill their cells up to the cell edge (the 6 m end
//     piece overshoots its cell by 0.43 m, its volume by 0.87 m), and caps stick 0.5 m into the next cell, i.e. through
//     the room wall. The ring of cells around a buildable room is left empty except the door cell, which runs straight
//     out from the doorway; caps / end pieces backing onto a big room are pulled inside their own cell.
public partial class Main
{
    const string DgBlendPath = "assets/bundled/prefabs/modding/cubes/terrain_blend_cube.prefab";
    const int DgTopoBuilding = 1 << 21;
    static bool _dgRoomRules = true;   // DebugDungeonRooms compares with the old rules
    sealed partial class DgLayout { public int RoomsPlaced; }

    sealed class DgManhole
    {
        public float RIn = 1.1f, ROut = 3.5f; public Vector2[] Prof;   // (radius, top y) of the patch, by radius
        public float Y(float r)
        {
            if (Prof == null || Prof.Length == 0) return DgDiscY;
            if (r <= Prof[0].X) return Prof[0].Y;
            for (int i = 1; i < Prof.Length; i++) if (r <= Prof[i].X) return Mathf.Lerp(Prof[i - 1].Y, Prof[i].Y, (r - Prof[i - 1].X) / Mathf.Max(1e-3f, Prof[i].X - Prof[i - 1].X));
            return Prof[^1].Y;
        }
        public float Rim => Y(ROut);
    }
    DgManhole _dgManhole;

    // ground patch of the ladder prefab: inner / outer radius around the shaft and its top height per 0.25 m ring
    DgManhole DgManholeShape()
    {
        if (_dgManhole != null) return _dgManhole;
        var mh = new DgManhole();
        var go = ResolveDataGo(DgLadderPath);
        var node = go == null ? null : PlacePrefabXf(go, DgLadderPath, GTransform.Identity);
        var pts = new List<Vector2>();   // (radius, y)
        void Walk(Node n, GTransform xf)
        {
            foreach (var c in n.GetChildren())
            {
                if (c is not Node3D c3) continue;
                var cxf = xf * c3.Transform;
                string nm = c3.Name.ToString();
                if (c3 is MeshInstance3D mi && mi.Mesh is Godot.Mesh m && nm.IndexOf("LOD1") < 0 && nm.IndexOf("LOD2") < 0)
                    for (int s = 0; s < m.GetSurfaceCount(); s++)
                    {
                        var mat = mi.GetActiveMaterial(s) ?? m.SurfaceGetMaterial(s);
                        if ((mat?.ResourceName ?? "").IndexOf("ground_layer", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                        foreach (var v0 in m.SurfaceGetArrays(s)[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array())
                        {
                            var v = cxf * v0;
                            pts.Add(new Vector2(new Vector2(v.X + 1.5f, v.Z).Length(), v.Y));
                        }
                    }
                Walk(c3, cxf);
            }
        }
        if (node != null) { Walk(node, GTransform.Identity); node.QueueFree(); }
        if (pts.Count > 8)
        {
            mh.RIn = pts.Min(p => p.X); mh.ROut = pts.Max(p => p.X);
            var prof = pts.GroupBy(p => Mathf.Round(p.X * 10f) / 10f).Select(g => new Vector2(g.Key, g.Max(p => p.Y))).OrderBy(p => p.X).ToArray();
            mh.Prof = prof;
        }
        GD.Print($"[dungeon] manhole patch r {mh.RIn:0.00}..{mh.ROut:0.00}, y {mh.Y(mh.RIn):0.00}..{mh.Rim:0.00}");
        return _dgManhole = mh;
    }

    // Alpha texels to clear for a manhole (runtime indices) and how far the visible hole reaches from the shaft.
    List<int> DgHoleTexels(Vector3 shaft, out float reach)
    {
        var res = new List<int>(); reach = 0f;
        if (_alphaMap?.data == null || _alphaRes < 2) return res;
        var mh = DgManholeShape();
        int n = _alphaRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)n, ro = mh.RIn + 0.05f;
        var c = new Vector2(shaft.X, -shaft.Z);   // Godot x/z
        int c0 = System.Math.Max(0, (int)((c.X - ro - mps + half) / mps)), c1 = System.Math.Min(n - 1, (int)((c.X + ro + mps + half) / mps));
        int r0 = System.Math.Max(0, (int)((c.Y - ro - mps + half) / mps)), r1 = System.Math.Min(n - 1, (int)((c.Y + ro + mps + half) / mps));
        for (int r = r0; r <= r1; r++)
            for (int col = c0; col <= c1; col++)
            {
                float x0 = -half + col * mps, y0 = -half + r * mps;   // texel square (its sample sits in the middle)
                float nx = Mathf.Clamp(c.X, x0, x0 + mps) - c.X, ny = Mathf.Clamp(c.Y, y0, y0 + mps) - c.Y;
                if (nx * nx + ny * ny > ro * ro) continue;
                res.Add(r * n + col);
                float fx = Mathf.Max(Mathf.Abs(x0 - c.X), Mathf.Abs(x0 + mps - c.X)), fy = Mathf.Max(Mathf.Abs(y0 - c.Y), Mathf.Abs(y0 + mps - c.Y));
                reach = Mathf.Max(reach, Mathf.Sqrt(fx * fx + fy * fy));
            }
        reach += mps * 0.5f;   // margin: a renderer sampling at texel corners shifts the hole by half a texel
        return res;
    }

    // Blend-cube ring for each manhole whose hole reaches past the ground patch (plan items, Unity space).
    void DgManholePads(DgLayout L, Vector3 o, List<DgItem> items)
    {
        if (L.Ladders.Count == 0 || _alphaMap?.data == null || _alphaRes < 2 || ResolveDataGo(DgBlendPath) == null) return;
        var mh = DgManholeShape();
        foreach (var l in L.Ladders)
        {
            DgHoleTexels(l.Shaft, out float reach);
            // gen28: always, from just outside the opening (under the patch's solid collar; flat inner edges, so between two
            // slabs the edge is rIn / cos 15° out) to past the hole: the patch's outer ring fades into the terrain, so a hole
            // under it showed through. Raised to just under the patch (above the ground fitted 3 cm under it); slabs that
            // stay inside the patch end under it (no edge showing), only holes reaching past the patch need them outside
            float rIn = DgPadIn(mh) * Mathf.Cos(Mathf.Pi / 12f) - 0.03f, rOut = DgPadOuter(mh, reach), top = o.Y + DgRampRise * l.Levels + DgPadTop(mh, rOut), th = 0.45f;
            const int N = 12;
            float w = 2f * rOut * Mathf.Tan(Mathf.Pi / N) + 0.05f, mid = (rIn + rOut) * 0.5f;
            for (int k = 0; k < N; k++)
            {
                float a = k * Mathf.Tau / N;
                var dir = new Vector3(Mathf.Sin(a), 0, Mathf.Cos(a));   // Unity: yaw a turns +Z towards +X
                var centre = l.Shaft + dir * mid; centre.Y = top - th * 0.5f;
                float h = a * 0.5f;
                items.Add(new DgItem { Path = DgBlendPath, Pos = centre, URot = new GQuat(0, Mathf.Sin(h), 0, Mathf.Cos(h)), Scale = new Vector3(w, th, rOut - rIn), Cell = l.Cell });
            }
        }
    }

    static float DgPadIn(DgManhole mh) => mh.RIn + 0.45f;
    static float DgPadOuter(DgManhole mh, float reach) => reach + 0.35f <= mh.ROut - 0.15f ? Mathf.Max(reach + 0.35f, DgPadIn(mh) + 0.6f) : Mathf.Max(reach, mh.ROut) + 0.35f;
    static float DgPadTop(DgManhole mh, float rOut) => rOut < mh.ROut ? mh.Y(rOut / Mathf.Cos(Mathf.Pi / 12f)) - 0.01f : mh.Rim + 0.03f;   // the ground is 3 cm under the patch

    float DgPadReach(DgLadder l) { DgHoleTexels(l.Shaft, out float reach); return reach; }

    // ---- terrain: fit the ground to each manhole's patch, clear the hole, paint Building topology ----
    void DgTerrainOps(DgLayout L, Vector3 o, List<IUndoable> ops)
    {
        if (L.Ladders.Count == 0 || _heightRaw == null) return;
        var mh = DgManholeShape();
        var reach = L.Ladders.Select(DgPadReach).ToList();
        float Flat(int i) => Mathf.Max(mh.ROut, reach[i] + 0.5f);   // rim height out to here, then the falloff
        {
            int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
            var idx = new List<int>(); var olds = new List<short>(); var news = new List<short>(); var seen = new HashSet<int>();
            int mi = int.MaxValue, ma = int.MinValue, mj = int.MaxValue, mb = int.MinValue;
            for (int li = 0; li < L.Ladders.Count; li++)
            {
                var l = L.Ladders[li];
                float y0 = o.Y + DgRampRise * l.Levels, flat = Flat(li), R = flat + DgFlatFall;
                int c0 = System.Math.Max(0, (int)((l.Shaft.X - R + half) / mps)), c1 = System.Math.Min(res - 1, (int)((l.Shaft.X + R + half) / mps) + 1);
                int r0 = System.Math.Max(0, (int)((-l.Shaft.Z - R + half) / mps)), r1 = System.Math.Min(res - 1, (int)((-l.Shaft.Z + R + half) / mps) + 1);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        var u = new Vector2(-half + c * mps, -(-half + r * mps));
                        float d = (u - new Vector2(l.Shaft.X, l.Shaft.Z)).Length();
                        if (d >= R) continue;
                        int i = r * res + c;
                        if (!seen.Add(i)) continue;
                        float cur = YOff + _heightRaw[i] / 32766f * MaxH;
                        float tt = d <= flat ? 1f : 1f - (d - flat) / DgFlatFall, w = tt * tt * (3 - 2 * tt);
                        float target = y0 + (d < mh.ROut ? mh.Y(d) : mh.Rim) - 0.03f;
                        short nv = (short)System.Math.Clamp((Mathf.Lerp(cur, target, w) - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
                        if (nv == _heightRaw[i]) continue;
                        idx.Add(i); olds.Add(_heightRaw[i]); news.Add(nv);
                        mi = System.Math.Min(mi, r); ma = System.Math.Max(ma, r); mj = System.Math.Min(mj, c); mb = System.Math.Max(mb, c);
                    }
            }
            if (idx.Count > 0)
            {
                int sc = Step * Chunk, m2 = 2 * Step;
                int imin = System.Math.Clamp((mi - m2) / sc, 0, _chunksX - 1), imax = System.Math.Clamp((ma + m2) / sc, 0, _chunksX - 1);
                int jmin = System.Math.Clamp((mj - m2) / sc, 0, _chunksX - 1), jmax = System.Math.Clamp((mb + m2) / sc, 0, _chunksX - 1);
                var op = new SculptOp(this, idx.ToArray(), olds.ToArray(), news.ToArray(), imin, imax, jmin, jmax);
                op.DoRedo(); ops.Add(op);
            }
        }
        if (_alphaMap?.data != null && _alphaRes >= 2)
        {
            var idx = new List<int>(); var olds = new List<byte>(); var seen = new HashSet<int>();
            foreach (var l in L.Ladders)
                foreach (int i in DgHoleTexels(l.Shaft, out _))
                    if (_alphaMap.data[i] != 0 && seen.Add(i)) { idx.Add(i); olds.Add(_alphaMap.data[i]); }
            if (idx.Count > 0) { var op = new PlanePaintOp(this, _alphaMap, "sewer entrance holes", idx.ToArray(), olds.ToArray(), new byte[idx.Count], _alphaRes); op.DoRedo(); ops.Add(op); }
        }
        if (_topo != null && _topoMap?.data != null && _topoRes >= 2)
        {
            int n = _topoRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)n;
            var idx = new List<int>(); var olds = new List<int>(); var news = new List<int>(); var seen = new HashSet<int>();
            for (int li = 0; li < L.Ladders.Count; li++)
            {
                var l = L.Ladders[li]; float R = Flat(li) + 1f + mps * 0.71f;   // whole texels past the padding
                int c0 = System.Math.Max(0, (int)((l.Shaft.X - R + half) / mps)), c1 = System.Math.Min(n - 1, (int)((l.Shaft.X + R + half) / mps));
                int r0 = System.Math.Max(0, (int)((-l.Shaft.Z - R + half) / mps)), r1 = System.Math.Min(n - 1, (int)((-l.Shaft.Z + R + half) / mps));
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        var u = new Vector2(-half + (c + 0.5f) * mps, -(-half + (r + 0.5f) * mps));
                        if ((u - new Vector2(l.Shaft.X, l.Shaft.Z)).Length() > R) continue;
                        int i = r * n + c;
                        if ((_topo[i] & DgTopoBuilding) != 0 || !seen.Add(i)) continue;
                        idx.Add(i); olds.Add(_topo[i]); news.Add(_topo[i] | DgTopoBuilding);
                    }
            }
            if (idx.Count > 0) { var op = new TopoPaintOp(this, idx.ToArray(), olds.ToArray(), news.ToArray()); op.DoRedo(); ops.Add(op); }
        }
    }

    int DgTopoAt(Vector3 u)
    {
        if (_topo == null || _topoRes < 2) return -1;
        float half = _heightSize * 0.5f, mps = _heightSize / (float)_topoRes;
        int c = Mathf.Clamp((int)((u.X + half) / mps), 0, _topoRes - 1), r = Mathf.Clamp((int)((-u.Z + half) / mps), 0, _topoRes - 1);
        return _topo[r * _topoRes + c];
    }

    // ---- buildable rooms: empty ring of cells around each one, the door cell runs straight out (static; DgCarveRooms) ----
    // A buildable room's ring (cells next to it) is emptied and its door cell runs straight out to a continuation cell:
    // that continuation may not be another room's cell, and no buildable room's continuation may fall in another
    // buildable room's ring. Other rooms' door cells may sit in the ring (they are kept). doors = the candidate's sockets.
    static bool DgBuildRoomClear(DgLayout L, DgRoom r, IEnumerable<((int, int) cell, int d)> doors)
    {
        if (!_dgRoomRules) return true;
        static (int, int) Step((int, int) c, int d, int n) => (c.Item1 + DgDirs[d].di * n, c.Item2 + DgDirs[d].dj * n);
        static int Cheb((int, int) x, List<(int, int)> b) => b.Min(y => System.Math.Max(System.Math.Abs(x.Item1 - y.Item1), System.Math.Abs(x.Item2 - y.Item2)));
        var rc = r.Def < 0 ? doors.Select(x => Step(x.cell, x.d, 2)).ToList() : new List<(int, int)>();
        foreach (var q in L.Rooms)
        {
            if (rc.Any(c => q.Cells.Contains(c) || q.Def < 0 && Cheb(c, q.Cells) < 2)) return false;
            if (q.Def < 0 && r.Def < 0 && q.Doors.Any(x => Cheb(Step(x.cell, x.d, 2), r.Cells) < 2)) return false;
            if (q.Def < 0 && q.Doors.Any(x => r.Cells.Contains(Step(x.cell, x.d, 2)))) return false;
        }
        return true;
    }

    static bool DgRoomSide(DgLayout L, (int, int) c, int d)
    {
        var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj);
        return L.Rooms.Count > 0 && L.Rooms.Any(r => r.Cells.Contains(n));
    }

    // a dead end's back (side d) may not get the end piece: a room, or another dead end backing onto it (both overshoot)
    static bool DgEndBlocked(DgLayout L, (int, int) c, int d)
    {
        if (DgRoomSide(L, c, d)) return true;
        var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj);
        return L.Mask.TryGetValue(n, out var m) && m == 1 << d;
    }

    static void DgClearRoomRings(DgLayout L)
    {
        L.RoomsPlaced = L.Rooms.Count;
        if (!_dgRoomRules) return;
        var m = L.Mask;
        foreach (var r in L.Rooms.Where(r => r.Def < 0))
        {
            var cells = new HashSet<(int, int)>(r.Cells);
            var doors = r.Doors.Select(dd => ((dd.cell.Item1 + DgDirs[dd.d].di, dd.cell.Item2 + DgDirs[dd.d].dj), dd.d)).ToList();
            var anyDoor = L.Rooms.SelectMany(q => q.Doors.Select(dd => (dd.cell.Item1 + DgDirs[dd.d].di, dd.cell.Item2 + DgDirs[dd.d].dj))).ToHashSet();
            var ring = new HashSet<(int, int)>();
            foreach (var c in cells) for (int di = -1; di <= 1; di++) for (int dj = -1; dj <= 1; dj++) { var n = (c.Item1 + di, c.Item2 + dj); if (!cells.Contains(n)) ring.Add(n); }
            void Unlink((int, int) c)
            {
                for (int d = 0; d < 4; d++) { var n = (c.Item1 + DgDirs[d].di, c.Item2 + DgDirs[d].dj); if (m.ContainsKey(n)) m[n] &= ~(1 << ((d + 2) & 3)); }
            }
            foreach (var c in ring)
            {
                if (!m.ContainsKey(c) || anyDoor.Contains(c)) continue;   // other rooms' door cells stay: their tubes keep 0.75 m off the wall
                Unlink(c); m.Remove(c);
            }
            foreach (var (o, d) in doors)
            {
                var o2 = (o.Item1 + DgDirs[d].di, o.Item2 + DgDirs[d].dj);
                if (o2.Item1 < 0 || o2.Item2 < 0 || o2.Item1 >= L.W || o2.Item2 >= L.H) continue;   // dropped later with the door
                m[o] = (1 << ((d + 2) & 3)) | (1 << d);   // straight: doorway ↔ outwards
                m[o2] = (m.TryGetValue(o2, out var v) ? v : 0) | (1 << ((d + 2) & 3));
            }
        }
    }
}
