using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Cargo ship path generation ("Generate new cargo ship path" in Path Tools ▸ Cargo):
//   • Game mode = BaseBoat.GenerateOceanPatrolPath(minDistanceFromShore) (server decompile; WorldSetup calls it with 200,
//     mapgenny exposes it as height.cargoshore): a circle of radius = map size around the origin, a node every 30 m at
//     y = 0; every pass moves each node 4 m towards the centre unless that puts it > 200 m from a neighbour, or one of 16
//     horizontal 3 m sphere casts of length minDistanceFromShore from the node hits terrain / Default / Deployed / World /
//     Construction / Tree colliders (the game lets oil-rig colliders through; here they block, link42); repeat until nothing moves (cap
//     ai.ocean_patrol_path_iterations = 100000), then LineUtility.Simplify(5 m).
//     Sphere casts run against a 2 m grid: terrain blocks where its surface comes within 3 m of the y = 0 cast line, and
//     colliders of the masked layers (Terrain-layer icebergs / rocks too) that reach into y ∈ [-3, 3] block their footprint (dilated by the 3 m radius).
//     The game's minWaterDepth argument is unused by the game, so it is not offered.
//   • Fast mode = mapgenny height.cargofast: 4 corners at ±size/1.8 around (10, 10).
// The result replaces the map's cargo path (oceanpathpoints) as one undo step.
public partial class Main
{
    const int CargoLayerMask = 1084293377;
    const float CargoCell = 2f;

    sealed class CargoGrid
    {
        public float Origin, Cell; public int N; public bool[] Block; public float[] Dist;
        public bool At(float gx, float gz)
        {
            int j = (int)((gx - Origin) / Cell), i = (int)((gz - Origin) / Cell);
            return j >= 0 && i >= 0 && j < N && i < N && Block[i * N + j];
        }
        // lower bound of the distance (m) from Godot (x, z) to the nearest blocked cell
        public float Near(float gx, float gz)
        {
            float lo = Origin, hi = Origin + N * Cell;
            float ox = gx < lo ? lo - gx : gx > hi ? gx - hi : 0f, oz = gz < lo ? lo - gz : gz > hi ? gz - hi : 0f;
            if (ox > 0f || oz > 0f) return Mathf.Sqrt(ox * ox + oz * oz);
            int j = System.Math.Clamp((int)((gx - Origin) / Cell), 0, N - 1), i = System.Math.Clamp((int)((gz - Origin) / Cell), 0, N - 1);
            return Dist[i * N + j];
        }
    }

    // Grid build in three parts so the async generator can run the pure ones on a worker thread (perf2):
    // CargoGridBegin (heights, pure) -> CargoGridColliders (scene reads, main thread, yields) -> CargoMarkColliders + CargoGridEnd (pure).
    sealed class CargoGridState { public CargoGrid G; public float[] T; public bool[] C; public int ColliderCells, Total; public List<CargoCol> Cols; }

    CargoGrid BuildCargoGrid(out int colliderCellsOut)
    {
        var st = CargoGridBegin();
        foreach (var _ in CargoGridColliders(st)) { }
        CargoMarkColliders(st);
        return CargoGridEnd(st, out colliderCellsOut);
    }

    CargoGridState CargoGridBegin()
    {
        float half = _heightSize * 0.5f + 8f;
        var g = new CargoGrid { Origin = -half, Cell = CargoCell, N = Mathf.CeilToInt(2f * half / CargoCell) };
        int n = g.N; var T = new float[n * n]; var C = new bool[n * n];
        System.Threading.Tasks.Parallel.For(0, n, i =>
        {
            for (int j = 0; j < n; j++) T[i * n + j] = HeightAt(g.Origin + (j + 0.5f) * g.Cell, g.Origin + (i + 0.5f) * g.Cell);
        });
        return new CargoGridState { G = g, T = T, C = C };
    }

    // Main thread, cheap: which colliders reach into the cast band (transforms, visibility, oil-rig test). Mesh collider
    // triangles come from a cache or are read from the bundle mesh on the worker (CargoMarkColliders): the old pass built a
    // Godot mesh per collider and read its faces back from the GPU every run (4–9 s).
    sealed class CargoCol { public GTransform Xf; public Aabb Box; public bool IsMesh; public Vector3[] Faces; public AssetStudio.Mesh Asm; public Aabb? Fallback; }   // Fallback: render mesh box when the collider mesh can't be read (link42)

    IEnumerable<int> CargoGridColliders(CargoGridState st)
    {
        var specs = _volSpecs.ToArray();   // the async generator yields frames in between
        st.Total = specs.Length; st.Cols = new List<CargoCol>();
        int done = 0;
        foreach (var s in specs)
        {
            if ((++done & 255) == 0) yield return done;
            if (s.Trigger || !s.Enabled || s.Host == null || !IsInstanceValid(s.Host) || !s.Host.IsInsideTree() || !s.Host.IsVisibleInTree()) continue;
            if (((CargoLayerMask >> (s.Layer & 31)) & 1) == 0) continue;   // link42: Terrain-layer prefab colliders (icebergs, rocks, cliffs) block as in the game
            var xf = s.Host.GlobalTransform;
            if (Mathf.Abs(xf.Origin.Y) > 400f) continue;
            Aabb local;
            if (s.Kind == 0) local = new Aabb(s.Center - s.Size * 0.5f, s.Size);
            else if (s.Kind == 1) local = new Aabb(s.Center - Vector3.One * s.Radius, Vector3.One * 2f * s.Radius);
            else if (s.Kind == 2)
            {
                var e = Vector3.One * s.Radius; float hh = Mathf.Max(s.Height * 0.5f, s.Radius);
                if (s.Dir == 0) e.X = hh; else if (s.Dir == 2) e.Z = hh; else e.Y = hh;
                local = new Aabb(s.Center - e, e * 2f);
            }
            else
            {
                if (s.Mesh == null && Mathf.Abs(xf.Origin.Y) < 80f && ColMeshInShim(s.ColMesh)) s.Mesh = ColMeshOf(s.ColMesh);   // Ferrite: a collider that draws nothing
                if (s.Mesh != null)
                {
                    var fc = CargoFacesOf(s.Mesh);
                    if (fc.faces == null) continue;
                    var wb = xf * fc.box;
                    if (wb.Position.Y > 3f || wb.End.Y < -3f) continue;
                    st.Cols.Add(new CargoCol { Xf = xf, IsMesh = true, Faces = fc.faces });
                }
                else if (s.ColMesh != null && s.ColMesh.TryGet(out var cm) && cm != null)
                {
                    lock (_cargoFaces)
                        if (_cargoFaces.TryGetValue((cm.assetsFile, cm.m_PathID), out var fc))
                        {
                            if (fc.faces == null) continue;
                            var wb = xf * fc.box;
                            if (wb.Position.Y > 3f || wb.End.Y < -3f) continue;
                            st.Cols.Add(new CargoCol { Xf = xf, IsMesh = true, Faces = fc.faces });
                            continue;
                        }
                    st.Cols.Add(new CargoCol { Xf = xf, IsMesh = true, Asm = cm, Fallback = s.Mesh != null ? xf * s.Mesh.GetAabb() : null });
                }
                continue;
            }
            var w = xf * local;
            if (w.Position.Y > 3f || w.End.Y < -3f) continue;   // link42: oil rigs block too (CargoObstacles.cs)
            st.Cols.Add(new CargoCol { Box = w });
        }
        CargoObstaclesMissingCols(st.Cols);   // CargoObstacles.cs: icebergs without collider specs (spec cap) block by their meshes
    }

    readonly Dictionary<object, (Aabb box, Vector3[] faces)> _cargoFaces = new();

    (Aabb box, Vector3[] faces) CargoFacesOf(Mesh m)
    {
        lock (_cargoFaces)
        {
            if (_cargoFaces.TryGetValue(m, out var fc)) return fc;
            fc = m.GetSurfaceCount() == 0 ? (default, null) : (m.GetAabb(), m.GetFaces());
            _cargoFaces[m] = fc;
            return fc;
        }
    }

    // Triangles of a bundle mesh in Godot space (same vertex / index rules as GetArrayMesh), cached.
    (Aabb box, Vector3[] faces) CargoFacesOf(AssetStudio.Mesh m)
    {
        var key = (m.assetsFile, m.m_PathID);
        lock (_cargoFaces) if (_cargoFaces.TryGetValue(key, out var c)) return c;
        int n = m.m_VertexCount;
        (Aabb, Vector3[]) fc = (default, null);
        if (m.m_Vertices != null && n > 0 && m.m_Vertices.Length >= n * 3 && m.m_Indices != null)
        {
            var v = new Vector3[n];
            for (int i = 0; i < n; i++) v[i] = new Vector3(m.m_Vertices[i * 3], m.m_Vertices[i * 3 + 1], -m.m_Vertices[i * 3 + 2]);
            var tri = new List<Vector3>();
            int cursor = 0;
            foreach (var sm in m.m_SubMeshes)
            {
                bool handled = sm.topology == AssetStudio.GfxPrimitiveType.Triangles || sm.topology == AssetStudio.GfxPrimitiveType.TriangleStrip || sm.topology == AssetStudio.GfxPrimitiveType.Quads;
                int count = (int)sm.indexCount;
                if (!handled || count < 3 || cursor + count > m.m_Indices.Count) { cursor += count; continue; }
                int bv = (int)sm.baseVertex, cnt = count - count % 3;
                for (int t = 0; t + 2 < cnt; t += 3)
                {
                    int a = (int)m.m_Indices[cursor + t] + bv, b = (int)m.m_Indices[cursor + t + 1] + bv, cc = (int)m.m_Indices[cursor + t + 2] + bv;
                    if ((uint)a >= (uint)n || (uint)b >= (uint)n || (uint)cc >= (uint)n) continue;
                    tri.Add(v[a]); tri.Add(v[b]); tri.Add(v[cc]);
                }
                cursor += count;
            }
            if (tri.Count > 0)
            {
                Vector3 lo = tri[0], hi = tri[0];
                foreach (var p in tri) { lo = new Vector3(Mathf.Min(lo.X, p.X), Mathf.Min(lo.Y, p.Y), Mathf.Min(lo.Z, p.Z)); hi = new Vector3(Mathf.Max(hi.X, p.X), Mathf.Max(hi.Y, p.Y), Mathf.Max(hi.Z, p.Z)); }
                fc = (new Aabb(lo, hi - lo), tri.ToArray());
            }
        }
        lock (_cargoFaces) _cargoFaces[key] = fc;
        return fc;
    }

    // Pure (worker): mark the collider footprints that reach into y in [-3, 3].
    void CargoMarkColliders(CargoGridState st)
    {
        var g = st.G; int n = g.N; var C = st.C;
        int colliderCells = 0;
        void Mark(float x0, float x1, float z0, float z1)
        {
            int j0 = System.Math.Max(0, (int)((x0 - g.Origin) / g.Cell)), j1 = System.Math.Min(n - 1, (int)((x1 - g.Origin) / g.Cell));
            int i0 = System.Math.Max(0, (int)((z0 - g.Origin) / g.Cell)), i1 = System.Math.Min(n - 1, (int)((z1 - g.Origin) / g.Cell));
            for (int i = i0; i <= i1; i++) for (int j = j0; j <= j1; j++) if (!C[i * n + j]) { C[i * n + j] = true; colliderCells++; }
        }
        foreach (var col in st.Cols)
        {
            if (!col.IsMesh) { Mark(col.Box.Position.X, col.Box.End.X, col.Box.Position.Z, col.Box.End.Z); continue; }
            var f = col.Faces;
            if (f == null && col.Asm != null)
            {
                var fc = CargoFacesOf(col.Asm);
                if (fc.faces == null)   // link42: unreadable collider mesh (an iceberg was skipped): its render mesh box blocks
                {
                    if (col.Fallback is Aabb fb && fb.Position.Y <= 3f && fb.End.Y >= -3f) Mark(fb.Position.X, fb.End.X, fb.Position.Z, fb.End.Z);
                    continue;
                }
                var wb = col.Xf * fc.box;
                if (wb.Position.Y > 3f || wb.End.Y < -3f) continue;
                f = fc.faces;
            }
            if (f == null) continue;
            var xf = col.Xf;
            for (int t = 0; t + 2 < f.Length; t += 3)
            {
                var a = xf * f[t]; var b = xf * f[t + 1]; var c = xf * f[t + 2];
                if (Mathf.Min(a.Y, Mathf.Min(b.Y, c.Y)) > 3f || Mathf.Max(a.Y, Mathf.Max(b.Y, c.Y)) < -3f) continue;
                Mark(Mathf.Min(a.X, Mathf.Min(b.X, c.X)), Mathf.Max(a.X, Mathf.Max(b.X, c.X)), Mathf.Min(a.Z, Mathf.Min(b.Z, c.Z)), Mathf.Max(a.Z, Mathf.Max(b.Z, c.Z)));
            }
        }
        st.ColliderCells = colliderCells;
    }

    CargoGrid CargoGridEnd(CargoGridState st, out int colliderCellsOut)
    {
        var g = st.G; int n = g.N; var T = st.T; var C = st.C; int colliderCells = st.ColliderCells;
        // a 3 m sphere at y = 0 touches the terrain where the surface within 3 m of its path rises above -sqrt(9 - d²)
        var offs = new List<(int di, int dj, float th)>();
        for (int di = -1; di <= 1; di++) for (int dj = -1; dj <= 1; dj++) { float d = Mathf.Sqrt(di * di + dj * dj) * g.Cell; if (d <= 3f) offs.Add((di, dj, -Mathf.Sqrt(9f - d * d))); }
        g.Block = new bool[n * n];
        System.Threading.Tasks.Parallel.For(0, n, i =>
        {
            for (int j = 0; j < n; j++)
            {
                bool b = false;
                foreach (var (di, dj, th) in offs)
                {
                    int ii = i + di, jj = j + dj;
                    if (ii < 0 || jj < 0 || ii >= n || jj >= n) continue;
                    int k = ii * n + jj;
                    if (T[k] > th || C[k]) { b = true; break; }
                }
                g.Block[i * n + j] = b;
            }
        });
        // chamfer distance (m) to the nearest blocked cell: nodes farther than the cast length skip the casts
        var D = new float[n * n]; const float Inf = 1e9f; float c1 = g.Cell, c2 = g.Cell * 1.41421356f;
        for (int k = 0; k < D.Length; k++) D[k] = g.Block[k] ? 0f : Inf;
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                int k = i * n + j; float v = D[k];
                if (j > 0) v = Mathf.Min(v, D[k - 1] + c1);
                if (i > 0) { v = Mathf.Min(v, D[k - n] + c1); if (j > 0) v = Mathf.Min(v, D[k - n - 1] + c2); if (j < n - 1) v = Mathf.Min(v, D[k - n + 1] + c2); }
                D[k] = v;
            }
        for (int i = n - 1; i >= 0; i--)
            for (int j = n - 1; j >= 0; j--)
            {
                int k = i * n + j; float v = D[k];
                if (j < n - 1) v = Mathf.Min(v, D[k + 1] + c1);
                if (i < n - 1) { v = Mathf.Min(v, D[k + n] + c1); if (j < n - 1) v = Mathf.Min(v, D[k + n + 1] + c2); if (j > 0) v = Mathf.Min(v, D[k + n - 1] + c2); }
                D[k] = v;
            }
        for (int k = 0; k < D.Length; k++) D[k] = Mathf.Max(0f, D[k] - 2f * g.Cell);   // conservative (chamfer overestimates a little)
        g.Dist = D; colliderCellsOut = colliderCells;
        return g;
    }

    // BaseBoat.GenerateOceanPatrolPath on the editor's terrain/colliders. Unity coordinates (x, z), y = 0.
    List<Vector2> CargoGameAlgorithm(float minDistanceFromShore, int maxIterations, out int passes, out string note)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var g = BuildCargoGrid(out int colCells);
        long gridMs = sw.ElapsedMilliseconds;
        var r = CargoPasses(g, minDistanceFromShore, maxIterations, out passes, out int nodes, null, default);
        note = $"grid {g.N}² in {gridMs} ms (collider cells {colCells}), {passes} passes, {nodes} nodes before simplify";
        return r;
    }

    // The passes (pure data: grid + heights): null when nodes still move after maxIterations or when cancelled.
    // progress(fraction of nodes that stopped, passes).
    List<Vector2> CargoPasses(CargoGrid g, float minDistanceFromShore, int maxIterations, out int passes, out int nodeCount, System.Action<float, int> progress, System.Threading.CancellationToken ct)
    {
        float size = _heightSize, R = size;
        int N = Mathf.CeilToInt(size * 2f * Mathf.Pi / 30f);
        var list = new List<Vector2>(N);
        for (int i = 0; i < N; i++) { float a = Mathf.DegToRad(i / (float)N * 360f); list.Add(new Vector2(Mathf.Sin(a) * R, Mathf.Cos(a) * R)); }
        var dirs = new Vector2[16];
        for (int l = 0; l < 16; l++) { float a = Mathf.DegToRad(l / 16f * 360f); dirs[l] = new Vector2(Mathf.Sin(a), Mathf.Cos(a)); }
        var stuck = new bool[N];
        var clear = new bool[N];   // Clear(node) of this pass: a node only moves when it is processed, so its test can run up front on all cores
        bool Clear(Vector2 o)   // Unity xz; Godot = (x, -z)
        {
            if (_cargoMinDepth > 0f && System.Math.Abs(o.X) < size * 0.5f && System.Math.Abs(o.Y) < size * 0.5f && HeightAt(o.X, -o.Y) > -_cargoMinDepth) return false;   // mapgenny height.cargomin (procedural extras); beyond the terrain is open ocean (HeightAt clamps to the edge)
            if (g.Near(o.X, -o.Y) > minDistanceFromShore + 3f) return true;
            for (int l = 0; l < 16; l++)
                for (float t = 1f; t <= minDistanceFromShore; t += 1f)
                {
                    var p = o + dirs[l] * t;
                    if (g.At(p.X, -p.Y)) return false;
                }
            return true;
        }
        bool moved = true; passes = 0; nodeCount = N;
        var tick = System.Diagnostics.Stopwatch.StartNew();
        for (int j = 0; j < maxIterations && moved; j++)
        {
            moved = false; passes++;
            if (progress != null && tick.ElapsedMilliseconds > 100)
            {
                tick.Restart();
                if (ct.IsCancellationRequested) return null;
                int st = 0; for (int k = 0; k < N; k++) if (stuck[k]) st++;
                progress(st / (float)N, passes);
            }
            System.Threading.Tasks.Parallel.For(0, N, k => { if (!stuck[k]) clear[k] = Clear(list[k]); });
            for (int k = 0; k < N; k++)
            {
                if (stuck[k]) continue;
                var v = list[k];
                var b = list[k == N - 1 ? 0 : k + 1]; var b2 = list[k == 0 ? N - 1 : k - 1];
                var nrm = (-v).Normalized();
                var v2 = v + nrm * 4f;
                if (v2.DistanceTo(b) > 200f || v2.DistanceTo(b2) > 200f) continue;
                if (clear[k]) { list[k] = v2; moved = true; }
                else stuck[k] = true;   // casts start at the node, which then never moves again
            }
        }
        if (moved) return null;
        var keep = new List<int>();
        SimplifyPolyline(list, 5f, keep);
        return keep.Select(i => list[i]).ToList();
    }

    // Unity LineUtility.Simplify (Ramer–Douglas–Peucker, open polyline, ends kept).
    static void SimplifyPolyline(List<Vector2> pts, float tol, List<int> keep)
    {
        keep.Clear();
        if (pts.Count < 3) { for (int i = 0; i < pts.Count; i++) keep.Add(i); return; }
        var mark = new bool[pts.Count]; mark[0] = mark[^1] = true;
        var stack = new Stack<(int a, int b)>(); stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop();
            float best = -1f; int bi = -1;
            var pa = pts[a]; var ab = pts[b] - pa; float l2 = ab.LengthSquared();
            for (int i = a + 1; i < b; i++)
            {
                float t = l2 > 1e-9f ? Mathf.Clamp((pts[i] - pa).Dot(ab) / l2, 0f, 1f) : 0f;
                float d = (pts[i] - (pa + ab * t)).Length();
                if (d > best) { best = d; bi = i; }
            }
            if (bi >= 0 && best > tol) { mark[bi] = true; stack.Push((a, bi)); stack.Push((bi, b)); }
        }
        for (int i = 0; i < pts.Count; i++) if (mark[i]) keep.Add(i);
    }

    // mapgenny CreateCornerToCornerPath
    List<Vector2> CargoFastPath()
    {
        var c = new Vector2(10, 10); int h = (int)(_heightSize / 1.8f);
        return new List<Vector2> { new(c.X + h, c.Y - h), new(c.X - h, c.Y - h), new(c.X - h, c.Y + h), new(c.X + h, c.Y + h) };
    }

    public string GenerateCargoPath(float minDistanceFromShore, bool fast, int maxIterations)
    {
        if (_world == null || _heightRaw == null || _pathsRoot == null) return PedFail("no map");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string note = "mapgenny corner to corner";
        int passes = 0;
        var pts = fast ? CargoFastPath() : CargoGameAlgorithm(Mathf.Max(1f, minDistanceFromShore), System.Math.Max(1, maxIterations), out passes, out note);
        return CargoCommit(pts, fast, minDistanceFromShore, passes, note, sw);
    }

    // Path Tools button: the same generation with the progress window: heights, the grid and the pass loop on worker
    // threads, collider reads on the main thread in slices; Cancel / Esc leaves the path unchanged.
    public async System.Threading.Tasks.Task<string> GenerateCargoPathAsync(float minDistanceFromShore, bool fast, int maxIterations)
    {
        if (fast || _world == null || _heightRaw == null || _pathsRoot == null) return GenerateCargoPath(minDistanceFromShore, fast, maxIterations);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        float shore = Mathf.Max(1f, minDistanceFromShore); int maxIt = System.Math.Max(1, maxIterations);
        var b = BusyBegin("Generating cargo ship path", true);
        try
        {
            BusyReport(b, 0f, "sampling terrain heights…");
            await BusyFrames(1);
            var st = await BusyWorker(b, _ => CargoGridBegin());
            foreach (var done in CargoGridColliders(st))
            {
                BusyReport(b, 0.05f + 0.15f * done / System.Math.Max(1, st.Total), $"colliders {done} / {st.Total}");
                await BusyYield(b);
                if (b.Cancelled) return PedFail("cargo ship path generation cancelled");
            }
            long colMs = sw.ElapsedMilliseconds;   // proc43: phase times in the log
            BusyReport(b, 0.2f, "blocked cells and shore distances…");
            BusyReport(b, 0.2f, $"collider footprints ({st.Cols.Count} colliders)\u2026");
            var g = await BusyWorker(b, _ => { CargoMarkColliders(st); return CargoGridEnd(st, out int _); });
            long gridMs = sw.ElapsedMilliseconds;
            GD.Print($"[cargo] grid phases: heights + colliders {colMs} ms ({st.Cols.Count} colliders of {st.Total} specs), footprints + distances {gridMs - colMs} ms");
            int passes = 0, nodes = 0;
            var pts = await BusyWorker(b, ct => CargoPasses(g, shore, maxIt, out passes, out nodes,
                (f, p) => BusyReport(b, 0.25f + 0.75f * f, $"pass {p:N0}: {f * 100f:0}% of the nodes have stopped"), ct));
            if (b.Cancelled) return PedFail("cargo ship path generation cancelled");
            BusyReport(b, 1f, "creating the path…");
            string note = $"grid {g.N}² in {gridMs} ms (collider cells {st.ColliderCells}), {passes} passes, {nodes} nodes before simplify";
            return CargoCommit(pts, false, minDistanceFromShore, passes, note, sw);
        }
        finally { BusyEnd(b); }
    }

    string CargoCommit(List<Vector2> pts, bool fast, float minDistanceFromShore, int passes, string note, System.Diagnostics.Stopwatch sw)
    {
        if (pts == null || pts.Count < 3) return PedFail($"failed to generate a cargo ship path (still moving after {passes} passes) — {note}");
        var nodes = pts.Select(p => new VD(p.X, 0f, p.Y)).ToArray();
        if (_oceanViz != null)
        {
            var pv = _oceanViz;
            _pedSel.Clear(); _selNode = -1;
            var op = new PathNodesOp(this, pv, "generate cargo ship path", pv.Data.nodes, nodes, pv.Data.start, pv.Data.end, pv.Data.start, pv.Data.end, -1, -1);
            op.DoRedo(); Push(op);
            if (_selPath != pv) SelectPath(pv);
        }
        else
        {
            var opv = AddBlobPathViz(new PD { name = "Ocean path", spline = true, width = 6f, nodes = nodes }, 1, null, -1);
            _oceanViz = opv; _oceanDirty = true;
            Push(new BlobPathOp(this, opv, 1));
            SelectPath(opv);
        }
        _oceanDirty = true;
        string r = $"ok cargo path: {nodes.Length} nodes ({(fast ? "fast" : $"game algorithm, shore distance {minDistanceFromShore:0} m")}) in {sw.ElapsedMilliseconds} ms — {note}";
        PedMsg(r.Substring(3));
        return r;
    }
}
