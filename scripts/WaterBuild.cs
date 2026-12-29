using Godot;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Mesh = Godot.Mesh;

namespace RustBuild;

// The drawn water is worked out from plain data on all cores (WtCompute), so an edit can have it done in the background:
// letting go of the mouse after a stroke of Lake / River / Ocean topology rebuilt the whole map's water on the spot and
// stopped the editor for up to two seconds. What is drawn where: see WaterFixes.cs.
//  • BuildWaterMesh(): done when it returns (map load, generators, tools).
//  • BuildWaterMeshSoon(): the edit goes on, the new water is swapped in when it is ready. Edits made meanwhile are taken
//    together into one more pass.
//  • The game's frozen lakes (autospawn/monument/ice_lakes) carry Lake topology but hold no water: none is drawn there,
//    unless the map's own water map has water above the ground.
public partial class Main
{
    const float IceLakeRadius = 125f;   // the largest frozen lake reaches 111 m from its centre
    static bool IceLakePath(string p) => p != null && p.Contains("/ice_lakes/", StringComparison.OrdinalIgnoreCase);
    // prefabs that change where water is drawn: volumes that cut it and the frozen lakes
    static bool WaterPrefab(string p) => IsTriggerVolume(p) || IceLakePath(p);

    sealed class WtIn
    {
        public int[] Topo; public int Tr; public float Mps, Half;
        public List<(MeshInstance3D b, Vector3 top, bool shown, Transform3D inv, bool disc, Aabb box)> Bodies = new();
        public List<(RustPath path, float width, float scale)> Rivers = new();
        public List<(float x, float z, float r)> Ice = new();
        public byte[] Water; public int WaterRes;
        public bool Native, Map;
    }
    sealed class WtOut
    {
        public bool[] Ocean, Inland, Covered;
        public (Vector3[] v, int[] i) OceanMesh, InlandMesh;
        public byte[] Depth, Shore, Mini, Mask; public int MaskRes;
        public float[] Surf; public int[] SurfRow;
        public int OceanTexels, InlandTexels; public string Log;
    }

    int _wtGen; bool _wtDirty; Task<WtOut> _wtTask; int _wtTaskGen; WtIn _wtTaskIn;
    float[] _envSurf; int[] _envSurfRow;   // surface height of every inland water cell, in cell order (rows start at _envSurfRow)

    void BuildWaterMesh()
    {
        if (_waterSpreadDbg) { BuildWaterMeshLegacy(); return; }   // DebugLakeFlatten instrumentation lives there
        if (_waterNode == null) return;
        _wtGen++; _wtDirty = false;   // a pass still running is out of date
        var a = WtPrepare();
        WtApply(a, a == null ? null : WtCompute(a));
    }

    void BuildWaterMeshSoon()
    {
        if (_waterNode == null) return;
        _wtGen++; _wtDirty = true;
    }

    // Every frame (WaterViewsTick).
    void WaterBuildTick()
    {
        if (_wtTask != null)
        {
            if (!_wtTask.IsCompleted) return;
            var t = _wtTask; var a = _wtTaskIn; _wtTask = null; _wtTaskIn = null;
            // an edit made meanwhile only delays the finished pass when the map itself is another one
            if (ReferenceEquals(a.Topo, _topo) && a.Tr == _topoRes && _waterNode != null && (_wtTaskGen == _wtGen || _wtDirty))
            {
                if (t.IsCompletedSuccessfully) WtApply(a, t.Result);
                else { GD.Print("[water] background pass failed, again on the spot: " + t.Exception?.GetBaseException().Message); BuildWaterMesh(); }
            }
        }
        if (!_wtDirty || _painting || _waterNode == null) return;   // during a stroke: once, when it ends
        _wtDirty = false;
        _wtTaskIn = WtPrepare(); _wtTaskGen = _wtGen;
        if (_wtTaskIn == null) { WtApply(null, null); return; }
        var inp = _wtTaskIn;
        _wtTask = Task.Run(() => WtCompute(inp));
    }

    // Pictures and checks that must show the current water.
    void WaterFlush() { if (_wtDirty || _wtTask != null) BuildWaterMesh(); }

    // Main thread: everything the pass needs from the scene and the map's lists.
    WtIn WtPrepare()
    {
        if (_topo == null || _topoRes < 2 || _heightSize <= 0 || _topo.Length != _topoRes * _topoRes) return null;
        var a = new WtIn { Topo = _topo, Tr = _topoRes, Mps = (float)_heightSize / _topoRes, Half = _heightSize * 0.5f, Native = _nwActive && _nwWaterOf == _waterNode, Map = _minimapImg != null && _minimapTex != null };
        _waterBodies.RemoveAll(b => !GodotObject.IsInstanceValid(b));
        foreach (var b in _waterBodies)
        {
            if (!b.IsInsideTree()) continue;
            var g = b.GlobalTransform; var box = b.Mesh.GetAabb();
            a.Bodies.Add((b, g * new Vector3(0, box.End.Y, 0), b.GetParent() is Node3D pn && pn.IsVisibleInTree(), g.AffineInverse(), (string)b.GetMeta("water_body", "") == "Cylinder", box));
        }
        if (_world?.paths != null)
            foreach (var p in _world.paths)
            {
                if (p?.nodes == null || p.nodes.Length < 2 || p.name == null || !p.name.StartsWith("River", StringComparison.OrdinalIgnoreCase)) continue;
                var path = RustPathOf(p);
                if (path != null && path.Length >= 1f) a.Rivers.Add((path, p.width, p.randomScale));
            }
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !IceLakePath(PathOf(ins)) || !ins.Node.IsInsideTree()) continue;
            var o = ins.Node.GlobalPosition; var s = ins.Node.Scale;
            a.Ice.Add((o.X, o.Z, IceLakeRadius * Mathf.Max(0.1f, Mathf.Max(Mathf.Abs(s.X), Mathf.Abs(s.Z)))));
        }
        if (a.Ice.Count > 0) { a.Water = WmData(out int wr); a.WaterRes = wr; }
        return a;
    }

    // Any thread: reads the map's arrays only.
    WtOut WtCompute(WtIn a)
    {
        var o = new WtOut(); int tr = a.Tr; float mps = a.Mps, half = a.Half;
        var ocean = o.Ocean = WtOcean(a, out int nBuf, out int nStray);
        o.Covered = new bool[a.Bodies.Count];
        var feet = new List<(Transform3D inv, bool disc, Aabb aabb)>();
        for (int k = 0; k < o.Covered.Length; k++)
        {
            var (_, top, shown, inv, disc, box) = a.Bodies[k];
            if (Mathf.Abs(top.Y) < 0.5f)
            {
                int col = Math.Clamp((int)((top.X + half) / mps), 0, tr - 1), row = Math.Clamp((int)((top.Z + half) / mps), 0, tr - 1);
                o.Covered[k] = ocean[row * tr + col];
            }
            if (!o.Covered[k] && shown) feet.Add((inv, disc, box));
        }
        Task mask = a.Native ? Task.Run(() => o.Mask = NwMaskData(ocean, tr, out o.MaskRes)) : Task.CompletedTask;
        var depth = Task.Run(() => o.Depth = WtDepth(ocean, tr));
        o.OceanMesh = WtOceanQuads(a, ocean, out o.OceanTexels);
        var inl = o.Inland = WtInland(a, ocean, feet, out int nIce, out int nDrop);
        o.InlandMesh = WtInlandQuads(a, inl, o);
        o.Shore = WtShore(inl, tr);
        if (a.Map) o.Mini = WtMini(ocean, inl, tr);
        Task.WaitAll(mask, depth);
        o.Log = $"[water] ocean texels={o.OceanTexels} (buffer +{nBuf}, stray -{nStray}) quads={o.OceanMesh.i.Length / 6}; lake / river texels={o.InlandTexels} (frozen lakes -{nIce}, small -{nDrop}) topoRes={tr} cell={mps:F1}m";
        return o;
    }

    // Main thread: the new meshes, textures and masks.
    void WtApply(WtIn a, WtOut o)
    {
        var om = new ArrayMesh(); var im = new ArrayMesh();
        _oceanFinal = o?.Ocean; _inlandFinal = o?.Inland; _envSurf = o?.Surf; _envSurfRow = o?.SurfRow;
        if (o != null)
        {
            WtSurface(om, o.OceanMesh); WtSurface(im, o.InlandMesh);
            _oceanTexels = o.OceanTexels; _inlandTexels = o.InlandTexels;
            for (int k = 0; k < o.Covered.Length; k++)
            {
                var b = a.Bodies[k].b;
                if (!GodotObject.IsInstanceValid(b)) continue;
                if ((bool)b.GetMeta("ocean_covered", false) != o.Covered[k] || !b.HasMeta("ocean_covered")) b.SetMeta("ocean_covered", o.Covered[k]);
                bool vis = !o.Covered[k] && (!GodotObject.IsInstanceValid(_waterNode) || _waterNode.Visible);
                if (b.Visible != vis) b.Visible = vis;
            }
            _waterDepthTex = WtTex(_waterDepthTex, WtDepthRes, Image.Format.R8, o.Depth);
            _inlandShoreTex = o.Shore == null ? WtTex(_inlandShoreTex, 1, Image.Format.Rg8, new byte[2]) : WtTex(_inlandShoreTex, a.Tr, Image.Format.Rg8, o.Shore);
            (_waterNode.MaterialOverride as ShaderMaterial)?.SetShaderParameter("water_depth", _waterDepthTex);
            (_inlandWaterNode?.MaterialOverride as ShaderMaterial)?.SetShaderParameter("water_depth", _inlandShoreTex);
            GD.Print(o.Log);
        }
        else GD.Print("[water] no topology blob — no water rendered");
        MeshSwap(_waterNode, om);
        if (_inlandWaterNode != null)
        {
            MeshSwap(_inlandWaterNode, im);
            if (_inlandWaterNode.MaterialOverride is ShaderMaterial m) m.SetShaderParameter("bob", 0.0f);   // a bobbing sheet cuts through flat ground in moving blobs
        }
        if (o?.Mini != null && _minimapImg != null && _minimapTex != null && _minimapImg.GetWidth() == MinimapSize)
        {
            _minimapImg.SetData(MinimapSize, MinimapSize, false, Image.Format.Rgba8, o.Mini);
            _minimapTex.Update(_minimapImg);
        }
        CoopTopologyWaterSnap();   // CoopTopologyWater.cs
        NativeWaterRebuilt(o?.Mask, o?.MaskRes ?? 0);   // NativeWater.cs: sea mask + inland shore of the native water
    }

    static ImageTexture WtTex(ImageTexture t, int res, Image.Format f, byte[] data)
    {
        using var img = Image.CreateFromData(res, res, false, f, data);
        if (t != null && GodotObject.IsInstanceValid(t) && t.GetWidth() == res && t.GetHeight() == res && t.GetFormat() == f && !t.HasMipmaps()) { t.Update(img); return t; }
        return ImageTexture.CreateFromImage(img);
    }

    static void WtSurface(ArrayMesh mesh, (Vector3[] v, int[] i) q)
    {
        if (q.v == null || q.v.Length == 0) return;
        var nrm = new Vector3[q.v.Length]; Array.Fill(nrm, Vector3.Up);
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = q.v; arr[(int)Mesh.ArrayType.Normal] = nrm; arr[(int)Mesh.ArrayType.Index] = q.i;
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
    }

    // ---- cells ------------------------------------------------------------------------------------------------------
    // 4-connected parts of a mask as runs of cells per row (a flood over every ocean cell of an 8 km map took 60 ms).
    sealed class WtRuns
    {
        public int[] Row, A, B, Of;   // runs of row r: Row[r] .. Row[r + 1]; cells A..B (B exclusive); Of = part (its first run)
        public int Find(int k) { while (Of[k] != k) k = Of[k] = Of[Of[k]]; return k; }
        public WtRuns(int tr, Func<int, bool> on)
        {
            var rows = new List<int>[tr];
            Parallel.For(0, tr, r =>
            {
                List<int> l = null; int o = r * tr, c = 0;
                while (c < tr)
                {
                    while (c < tr && !on(o + c)) c++;
                    if (c >= tr) break;
                    (l ??= new()).Add(c); while (c < tr && on(o + c)) c++; l.Add(c);
                }
                rows[r] = l;
            });
            Row = new int[tr + 1]; for (int r = 0; r < tr; r++) Row[r + 1] = Row[r] + (rows[r]?.Count ?? 0) / 2;
            int n = Row[tr]; A = new int[n]; B = new int[n]; Of = new int[n];
            for (int r = 0; r < tr; r++) for (int k = Row[r], i = 0; k < Row[r + 1]; k++, i += 2) { A[k] = rows[r][i]; B[k] = rows[r][i + 1]; Of[k] = k; }
            for (int r = 1; r < tr; r++)
                for (int p = Row[r - 1], q = Row[r]; p < Row[r] && q < Row[r + 1];)
                {
                    if (A[p] < B[q] && A[q] < B[p]) { int x = Find(p), y = Find(q); if (x < y) Of[y] = x; else if (y < x) Of[x] = y; }
                    if (B[p] < B[q]) p++; else q++;
                }
        }
    }

    // Clears 4-connected parts smaller than minCells; returns the number of cells removed.
    static int WtDropSmall(bool[] mask, int tr, int minCells)
    {
        var u = new WtRuns(tr, i => mask[i]); var size = new int[u.A.Length]; int dropped = 0;
        for (int k = 0; k < size.Length; k++) size[u.Find(k)] += u.B[k] - u.A[k];
        for (int r = 0; r < tr; r++)
            for (int k = u.Row[r]; k < u.Row[r + 1]; k++)
                if (size[u.Find(k)] < minCells) { Array.Clear(mask, r * tr + u.A[k], u.B[k] - u.A[k]); dropped += u.B[k] - u.A[k]; }
        return dropped;
    }

    // Ocean topology + a buffer ring (sliding-window dilation) kept only where the seabed is below 0.
    bool[] WtOcean(WtIn a, out int nBuf, out int nStray)
    {
        int tr = a.Tr, n = tr * tr, r = Math.Clamp((int)Math.Ceiling(OceanBufferM / a.Mps), 1, 64); var topo = a.Topo; float mps = a.Mps, half = a.Half;
        var src = new bool[n]; var tmp = new bool[n]; int any = 0, buf = 0;
        Parallel.For(0, tr, row =>
        {
            int b = row * tr, cnt = 0; bool hit = false;
            for (int c = 0; c < tr; c++) if ((topo[b + c] & OceanMask) != 0) { src[b + c] = true; hit = true; }
            if (!hit) return;
            System.Threading.Volatile.Write(ref any, 1);
            for (int c = 0; c < Math.Min(r, tr); c++) if (src[b + c]) cnt++;
            for (int c = 0; c < tr; c++)
            {
                int add = c + r, rem = c - r - 1;
                if (add < tr && src[b + add]) cnt++;
                if (rem >= 0 && src[b + rem]) cnt--;
                tmp[b + c] = cnt > 0;
            }
        });
        if (any != 0)
        {
            const int S = 128;   // strips of columns, row by row inside
            Parallel.For(0, (tr + S - 1) / S, s =>
            {
                int c0 = s * S, w = Math.Min(S, tr - c0), found = 0; var cnt = new int[w];
                for (int row = 0; row < Math.Min(r, tr); row++) for (int c = 0; c < w; c++) if (tmp[row * tr + c0 + c]) cnt[c]++;
                for (int row = 0; row < tr; row++)
                {
                    int add = row + r, rem = row - r - 1;
                    if (add < tr) for (int c = 0, k = add * tr + c0; c < w; c++) if (tmp[k + c]) cnt[c]++;
                    if (rem >= 0) for (int c = 0, k = rem * tr + c0; c < w; c++) if (tmp[k + c]) cnt[c]--;
                    for (int c = 0; c < w; c++)
                    {
                        int i = row * tr + c0 + c;
                        if (cnt[c] <= 0 || src[i]) continue;
                        float x0 = (c0 + c) * mps - half, z0 = row * mps - half;
                        float lo = Mathf.Min(Mathf.Min(SampleTerrain(x0, z0), SampleTerrain(x0 + mps, z0)), Mathf.Min(SampleTerrain(x0, z0 + mps), SampleTerrain(x0 + mps, z0 + mps)));
                        if (Mathf.Min(lo, SampleTerrain(x0 + mps * 0.5f, z0 + mps * 0.5f)) < 0f) { src[i] = true; found++; }
                    }
                }
                System.Threading.Interlocked.Add(ref buf, found);
            });
        }
        nBuf = buf;
        nStray = WtDropSmall(src, tr, Math.Max(4, (int)(MinInlandAreaM2 / (mps * mps))));   // stray ocean texels in inland dips
        return src;
    }

    (Vector3[], int[]) WtOceanQuads(WtIn a, bool[] ocean, out int texels)
    {
        int tr = a.Tr; float mps = a.Mps, half = a.Half; bool cull = _waterCullVolumes.Count > 0;
        var u = new WtRuns(tr, cull ? i => ocean[i] && !InsideCull((i % tr + 0.5f) * mps - half, 0f, (i / tr + 0.5f) * mps - half) : i => ocean[i]);
        int n = u.A.Length; var v = new Vector3[n * 4]; var idx = new int[n * 6]; int cells = 0;
        for (int row = 0; row < tr; row++)
        {
            float z0 = row * mps - half, z1 = z0 + mps;
            for (int k = u.Row[row]; k < u.Row[row + 1]; k++)
            {
                float x0 = u.A[k] * mps - half, x1 = u.B[k] * mps - half; int p = k * 4; cells += u.B[k] - u.A[k];
                v[p] = new Vector3(x0, 0f, z0); v[p + 1] = new Vector3(x1, 0f, z0); v[p + 2] = new Vector3(x1, 0f, z1); v[p + 3] = new Vector3(x0, 0f, z1);
                WtQuad(idx, k * 6, p);
            }
        }
        texels = cells;
        return (v, idx);
    }

    static void WtQuad(int[] idx, int at, int v) { idx[at] = v; idx[at + 1] = v + 2; idx[at + 2] = v + 1; idx[at + 3] = v; idx[at + 4] = v + 3; idx[at + 5] = v + 2; }

    // Lake / River topology that is real standing water: not the ocean, not under a river's own mesh or a prefab's water, not frozen.
    bool[] WtInland(WtIn a, bool[] ocean, List<(Transform3D inv, bool disc, Aabb aabb)> feet, out int nIce, out int dropped)
    {
        int tr = a.Tr; float mps = a.Mps, half = a.Half; var topo = a.Topo; var inl = new bool[tr * tr];
        var river = WtRiverCells(a); var ice = WtIceCells(a);
        Parallel.For(0, tr, row =>
        {
            for (int col = 0; col < tr; col++)
            {
                int i = row * tr + col, bits = topo[i];
                if ((bits & (RiverBit | LakeBit)) == 0 || ocean[i]) continue;
                if (river != null && river[i] && (bits & LakeBit) == 0) continue;
                if (ice != null && ice.Contains(i)) continue;
                if (feet.Count > 0 && InsideWaterBody(feet, (col + 0.5f) * mps - half, (row + 0.5f) * mps - half)) continue;
                inl[i] = true;
            }
        });
        nIce = ice?.Count ?? 0;
        dropped = WtDropSmall(inl, tr, Math.Max(4, (int)(MinInlandAreaM2 / (mps * mps))));
        return inl;
    }

    // Lake cells of the game's frozen lakes: joined to the prefab's middle and within its reach. Water the map stores there
    // above the ground is real water and stays.
    HashSet<int> WtIceCells(WtIn a)
    {
        if (a.Ice.Count == 0) return null;
        int tr = a.Tr, wr = a.WaterRes; float mps = a.Mps, half = a.Half; var topo = a.Topo; var all = new HashSet<int>();
        bool Stored(int i)
        {
            if (a.Water == null || wr < 2) return false;
            float x = (i % tr + 0.5f) * mps - half, z = (i / tr + 0.5f) * mps - half, wm = 2f * half / (wr - 1f);
            int c = Math.Clamp((int)MathF.Round((x + half) / wm), 0, wr - 1), r = Math.Clamp((int)MathF.Round((half - z) / wm), 0, wr - 1);
            short v = WmS(a.Water)[r * wr + c];
            return v != 0 && WmH(v) > SampleTerrain(x, z) + 0.05f;
        }
        foreach (var (px, pz, rad) in a.Ice)
        {
            var seen = new HashSet<int>(); var st = new Stack<int>(); float near = Math.Max(12f, mps * 1.5f);
            void Try(int c, int r, float lim)
            {
                if (c < 0 || r < 0 || c >= tr || r >= tr) return;
                float dx = (c + 0.5f) * mps - half - px, dz = (r + 0.5f) * mps - half - pz; int i = r * tr + c;
                if (dx * dx + dz * dz <= lim * lim && (topo[i] & LakeBit) != 0 && seen.Add(i)) st.Push(i);
            }
            int c0 = (int)((px + half) / mps), r0 = (int)((pz + half) / mps), n = (int)Math.Ceiling(near / mps);
            for (int r = r0 - n; r <= r0 + n; r++) for (int c = c0 - n; c <= c0 + n; c++) Try(c, r, near);
            while (st.Count > 0) { int i = st.Pop(), c = i % tr, r = i / tr; Try(c - 1, r, rad); Try(c + 1, r, rad); Try(c, r - 1, rad); Try(c, r + 1, rad); }
            foreach (int i in seen) if (!Stored(i)) all.Add(i);
        }
        return all;
    }

    // River path meshes (Rust's river_mesh template) already draw the river: their footprint is not re-drawn from topology.
    static bool[] WtRiverCells(WtIn a)
    {
        if (a.Rivers.Count == 0) return null;
        int tr = a.Tr; float mps = a.Mps, half = a.Half; var topo = a.Topo; var cov = new bool[tr * tr];
        Parallel.ForEach(a.Rivers, p =>
        {
            // the drawn mesh's own spline and width: a river gets wider downstream (RustPathRadius)
            int steps = Math.Max(1, (int)(p.path.Length / (mps * 0.75f)));
            for (int s = 0; s <= steps; s++)
            {
                float at = p.path.Length * s / steps;
                var u = p.path.Hermite(at); float qx = u.X, qz = -u.Z;
                float rad = Mathf.Max(2f, RustPathRadius(at, p.path.Length, p.width * 0.5f, p.scale, true)) + 2f;
                int rt = (int)Math.Ceiling(rad / mps), c0 = (int)((qx + half) / mps), r0 = (int)((qz + half) / mps);
                for (int dr = -rt; dr <= rt; dr++)
                    for (int dc = -rt; dc <= rt; dc++)
                    {
                        int rr = r0 + dr, cc = c0 + dc;
                        if (rr < 0 || cc < 0 || rr >= tr || cc >= tr || (dr * dr + dc * dc) * mps * mps > rad * rad) continue;
                        cov[rr * tr + cc] = true;
                    }
            }
        });
        // River topology is painted a little wider than the mesh. A strip of it left over along the bank drew a second sheet up to
        // a metre above the river, with straight edges, that hid the river under it: rectangular gaps in the water. Topology
        // that touches a river belongs to it for RiverBankM.
        var cur = new List<int>(); var next = new List<int>();
        for (int i = 0; i < cov.Length; i++) if (cov[i]) cur.Add(i);
        for (int step = (int)Math.Ceiling(RiverBankM / mps); step > 0 && cur.Count > 0; step--)
        {
            next.Clear();
            foreach (int t in cur)
            {
                int rr = t / tr, cc = t % tr;
                if (cc > 0) Take(t - 1);
                if (cc < tr - 1) Take(t + 1);
                if (rr > 0) Take(t - tr);
                if (rr < tr - 1) Take(t + tr);
            }
            (cur, next) = (next, cur);
            void Take(int i) { if (!cov[i] && (topo[i] & (RiverBit | LakeBit)) == RiverBit) { cov[i] = true; next.Add(i); } }
        }
        return cov;
    }

    (Vector3[], int[]) WtInlandQuads(WtIn a, bool[] inl, WtOut o)
    {
        int tr = a.Tr; float mps = a.Mps, half = a.Half; var topo = a.Topo; const float off = 0.25f;
        // surface per cell: the ground, a lake's mean ground height over the whole lake
        var first = o.SurfRow = new int[tr + 1];
        for (int r = 0; r < tr; r++) { int c = 0; foreach (bool b in new ReadOnlySpan<bool>(inl, r * tr, tr)) if (b) c++; first[r + 1] = first[r] + c; }
        int total = first[tr];
        if (total == 0) { o.Surf = Array.Empty<float>(); return (Array.Empty<Vector3>(), Array.Empty<int>()); }
        var surf = new float[tr * tr];
        Parallel.For(0, tr, r => { if (first[r] == first[r + 1]) return; for (int c = 0; c < tr; c++) if (inl[r * tr + c]) surf[r * tr + c] = SampleTerrain((c + 0.5f) * mps - half, (r + 0.5f) * mps - half); });
        if (FlattenLakes)
        {
            var u = new WtRuns(tr, i => inl[i] && (topo[i] & LakeBit) != 0); var sum = new double[u.A.Length]; var cnt = new int[u.A.Length];
            for (int r = 0; r < tr; r++) for (int k = u.Row[r]; k < u.Row[r + 1]; k++) { int f = u.Find(k); for (int c = u.A[k]; c < u.B[k]; c++) sum[f] += surf[r * tr + c]; cnt[f] += u.B[k] - u.A[k]; }
            for (int r = 0; r < tr; r++) for (int k = u.Row[r]; k < u.Row[r + 1]; k++) { int f = u.Find(k); Array.Fill(surf, (float)(sum[f] / cnt[f]), r * tr + u.A[k], u.B[k] - u.A[k]); }
        }
        var keep = o.Surf = new float[total];
        float CornerH(int row, int col)
        {
            float s = 0f; int n = 0;
            for (int dr = -1; dr <= 0; dr++)
                for (int dc = -1; dc <= 0; dc++)
                {
                    int rr = row + dr, cc = col + dc;
                    if (rr < 0 || cc < 0 || rr >= tr || cc >= tr || !inl[rr * tr + cc]) continue;
                    s += surf[rr * tr + cc]; n++;
                }
            return s / n;   // a corner of a water cell: at least one
        }
        var rows = new List<Vector3>[tr]; bool cull = _waterCullVolumes.Count > 0;
        Parallel.For(0, tr, row =>
        {
            int w = first[row]; if (w == first[row + 1]) return;
            var v = new List<Vector3>((first[row + 1] - w) * 4); float z0 = row * mps - half, z1 = z0 + mps;
            for (int col = 0; col < tr; col++)
            {
                int i = row * tr + col;
                if (!inl[i]) continue;
                keep[w++] = surf[i];
                if (cull && InsideCull((col + 0.5f) * mps - half, surf[i] + off, (row + 0.5f) * mps - half)) continue;
                float x0 = col * mps - half, x1 = x0 + mps;
                v.Add(new Vector3(x0, CornerH(row, col) + off, z0)); v.Add(new Vector3(x1, CornerH(row, col + 1) + off, z0));
                v.Add(new Vector3(x1, CornerH(row + 1, col + 1) + off, z1)); v.Add(new Vector3(x0, CornerH(row + 1, col) + off, z1));
            }
            rows[row] = v;
        });
        int nv = 0; foreach (var l in rows) nv += l?.Count ?? 0;
        var verts = new Vector3[nv]; int at = 0;
        foreach (var l in rows) if (l != null) { l.CopyTo(verts, at); at += l.Count; }
        var idx = new int[nv / 4 * 6]; for (int k = 0; k < nv / 4; k++) WtQuad(idx, k * 6, k * 4);
        o.InlandTexels = nv / 4;
        return (verts, idx);
    }

    // Inland water surface at a topology cell with inland water.
    float EnvInlandSurf(int i)
    {
        int tr = _topoRes, r = i / tr, k = _envSurfRow[r];
        for (int q = r * tr; q < i; q++) if (_inlandFinal[q]) k++;
        return _envSurf[k];
    }

    // ---- textures ---------------------------------------------------------------------------------------------------
    const int WtDepthRes = 512;
    byte[] WtDepth(bool[] ocean, int tr)   // R = sea floor depth / 30 m
    {
        const int res = WtDepthRes; const float fade = 30f; float half = _heightSize * 0.5f; var px = new byte[res * res];
        Parallel.For(0, res, py =>
        {
            float wz = -half + (py + 0.5f) / res * _heightSize; int row = Math.Clamp((int)((wz + half) / _heightSize * tr), 0, tr - 1);
            for (int x = 0; x < res; x++)
            {
                float wx = -half + (x + 0.5f) / res * _heightSize;
                if (ocean[row * tr + Math.Clamp((int)((wx + half) / _heightSize * tr), 0, tr - 1)]) px[py * res + x] = (byte)(Mathf.Clamp(-SampleTerrain(wx, wz) / fade, 0f, 1f) * 255f);
            }
        });
        return px;
    }

    // G = interior ramp over 3 texels from the inland-water edge (softens the per-texel stair-step silhouette); null = no inland water
    static byte[] WtShore(bool[] inl, int tr)
    {
        if (Array.IndexOf(inl, true) < 0) return null;
        var px = new byte[tr * tr * 2];
        bool In(int r, int c) => r >= 0 && c >= 0 && r < tr && c < tr && inl[r * tr + c];
        bool Ring(int r, int c, int rad)
        {
            for (int d = -rad; d <= rad; d++)
                if (!In(r - rad, c + d) || !In(r + rad, c + d) || !In(r + d, c - rad) || !In(r + d, c + rad)) return false;
            return true;
        }
        Parallel.For(0, tr, r =>
        {
            for (int c = 0; c < tr; c++)
                if (inl[r * tr + c]) px[(r * tr + c) * 2 + 1] = (byte)((!Ring(r, c, 1) ? 0.3f : !Ring(r, c, 2) ? 0.55f : !Ring(r, c, 3) ? 0.8f : 1f) * 255f);
        });
        return px;
    }

    byte[] WtMini(bool[] ocean, bool[] inl, int tr)
    {
        int mm = MinimapSize; float half = _heightSize * 0.5f; var px = new byte[mm * mm * 4];
        Parallel.For(0, mm, py =>
        {
            float wz = -half + (py + 0.5f) / mm * _heightSize;
            for (int x = 0; x < mm; x++)
            {
                var c = MinimapColorOf(-half + (x + 0.5f) / mm * _heightSize, wz, ocean, inl, tr); int o = (py * mm + x) * 4;
                px[o] = (byte)Math.Clamp(c.R * 255f, 0f, 255f); px[o + 1] = (byte)Math.Clamp(c.G * 255f, 0f, 255f); px[o + 2] = (byte)Math.Clamp(c.B * 255f, 0f, 255f); px[o + 3] = 255;
            }
        });
        return px;
    }
}
