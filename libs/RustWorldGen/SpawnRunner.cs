using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RustBuild.MapIO;
using RustWorldGen.Data;
using UnityEngine;
using Debug = UnityEngine.Debug;
using NVec3 = System.Numerics.Vector3;
using NQuat = System.Numerics.Quaternion;
using NMat = System.Numerics.Matrix4x4;

namespace RustWorldGen
{
    /// <summary>One server spawn population (DensitySpawnPopulation / ConvarControlledSpawnPopulation fields, read
    /// by the caller from the client's spawnpopulation assets; convar populations carry the convar's default density).</summary>
    public sealed class SpawnPopulationDef
    {
        public string Name, ResourceFolder;
        public string[] ResourceList;          // resolved prefab paths (GameObjectRef list), overrides ResourceFolder
        public float TargetDensity;            // per km²
        public int ClusterSizeMin = 1, ClusterSizeMax = 1, ClusterDithering, SpawnAttemptsInitial = 20;
        public bool ScaleWithLargeMaps = true, ScaleWithSpawnFilter = true, AlignToNormal;
        public int SplatType = -1, BiomeType = -1, TopologyAny = -1, TopologyAll, TopologyNot;
        public float FilterCutoff, FilterRadius, MaxDistanceFromWater;
        public int[] FilterOutMonuments;
    }

    /// <summary>Something already on the map that a downward placement ray would hit (Unity world space box).</summary>
    public sealed class SpawnObstacle
    {
        public NMat LocalToWorld;              // row-vector convention (System.Numerics), local box → Unity world
        public NVec3 Min, Max;                 // local box
    }

    public sealed class SpawnRunOptions
    {
        public float DensityScale = 1f;        // × every population's target count
        public int MaxTotal;                   // 0 = no cap; otherwise all targets are scaled down to fit
        public int Seed = 1;
        public List<SpawnObstacle> Obstacles;
        public HashSet<string> OnlyPopulations;   // null = all
        public CancellationToken Cancel;
    }

    public sealed class SpawnedEntity
    {
        public int Population, Prefab;         // indices into the def list / SpawnRunResult.Prefabs
        public NVec3 Position;                 // Unity world space, decor components applied
        public NQuat Rotation;
        public NVec3 Scale;
    }

    public sealed class SpawnPopulationStats
    {
        public string Name;
        public int Prefabs, Target, Spawned, Attempts, InvalidSample, Rejected, Blocked, Overflow;
        public float FilterDensity;
    }

    public sealed class SpawnRunResult
    {
        public List<string> Prefabs = new();
        public List<SpawnedEntity> Spawned = new();
        public List<SpawnPopulationStats> Stats = new();
        public double Seconds;
        public int ObstacleCells, Obstacles;
        public bool Cancelled;
    }

    /// <summary>
    /// The server's initial population fill (SpawnHandler.UpdateDistributions + FillPopulations → SpawnInitial →
    /// DensitySpawnPopulation.SubFill → SpawnHandler.Validate) on an existing map, for display only: nothing is added to
    /// the map. Terrain maps, paths and monuments are set up as in <see cref="StepRunner"/> (placement map from the
    /// monuments' TerrainPlacementBlocked and road/rail widths). Physics is not available, so the placement raycast is
    /// approximated: a raster of the boxes of what is already on the map plus the trunk/collider footprints of what this
    /// run spawned (in the game a spawn is rejected when the ray from 50 m above hits a collider before the terrain).
    /// </summary>
    public static class SpawnRunner
    {
        const int PlacementCheckMask = unchecked((int)3332604673u);   // SpawnHandler.PlacementCheckMask (procedural map)
        const float GridCell = 20f;                                    // SpawnDistribution WorldSpaceGrid cell size

        public static SpawnRunResult Run(WorldGenConfig cfg, IPrefabSource src, TerrainStampMaps maps, IReadOnlyList<ExistingPrefab> prefabs,
            IReadOnlyList<PathData> paths, IReadOnlyList<SpawnPopulationDef> pops, SpawnRunOptions opt, Action<string, float> progress = null)
        {
            if (maps?.Height == null || maps.HeightRes < 2 || maps.WorldSize <= 0) throw new ArgumentException("no height map");
            if (src == null) throw new ArgumentNullException(nameof(src));
            opt ??= new SpawnRunOptions();
            var result = new SpawnRunResult();
            lock (WorldGenerator.gate)
            {
                var total = Stopwatch.StartNew();
                byte[] biome5 = maps.Biome;
                if (maps.Biome != null && maps.BiomeChannels != 5)
                {
                    int plane = maps.BiomeRes * maps.BiomeRes;
                    biome5 = new byte[plane * 5];
                    Buffer.BlockCopy(maps.Biome, 0, biome5, 0, Math.Min(maps.Biome.Length, plane * maps.BiomeChannels));
                }
                try
                {
                    MessageCache.Clear();
                    WorldGenContext.Source = src;
                    WorldGenContext.Config = cfg;
                    WorldGenContext.PathHierarchies = new List<int>();
                    StringPool.Clear();
                    PrefabAttribute.server = new PrefabAttribute.Library(clientside: false, serverside: true);
                    GameManager.server = new GameManager();
                    TerrainMeta.Reset();
                    World.Reset();
                    World.Size = (uint)Math.Round(maps.WorldSize);
                    World.InitSeed(cfg.Seed);
                    World.InitSalt(cfg.Salt);
                    World.Config = cfg.ToWorldConfig();
                    var setupGo = new GameObject("World Setup");
                    SingletonComponent<WorldSetup>.Instance = setupGo.AddComponent<WorldSetup>();
                    TerrainStamper.SetupTerrain(maps, biome5);
                    progress?.Invoke("Registering paths and monuments", 0f);
                    var dummy = new StepRunResult();
                    StepRunner.RegisterPaths(paths, dummy);
                    StepRunner.RegisterPrefabs(prefabs, dummy);
                    try { MessageCache.RunPendingStarts(); } catch (Exception ex) { Debug.LogWarning("[spawns] Start(): " + ex.Message); }
                    var run = new Fill(result, opt);
                    progress?.Invoke("Rasterising obstacles", 0.03f);
                    run.BuildObstacles(opt.Obstacles);
                    run.Populate(pops, progress);
                    result.Seconds = total.Elapsed.TotalSeconds;
                    return result;
                }
                finally
                {
                    // drop everything the run loaded (prefab templates, attributes, the source) so a view-only run leaves no memory behind
                    TerrainMeta.Reset();
                    SingletonComponent<WorldSetup>.Instance = null;
                    GameManager.server = new GameManager();
                    PrefabAttribute.server = new PrefabAttribute.Library(clientside: false, serverside: true);
                    World.Reset();
                    MessageCache.Clear();
                    WorldGenContext.Source = null;
                }
            }
        }

        static uint Fnv(string s)
        {
            uint h = 2166136261u;
            foreach (char c in s ?? "") { h ^= c; h *= 16777619u; }
            return h;
        }

        // ByteQuadtree: level 0 = population map, each level up sums 2×2; SampleNode walks down by weight (RandChild).
        sealed class Quadtree
        {
            readonly uint[][] lv; readonly int[] sz;
            public readonly int Size;
            public Quadtree(byte[] baseValues)
            {
                Size = (int)Math.Round(Math.Sqrt(baseValues.Length));
                int levels = (int)Math.Round(Math.Max(Math.Log(Size, 2), 0)) + 1;
                lv = new uint[levels][]; sz = new int[levels];
                sz[0] = Size; lv[0] = new uint[Size * Size];
                for (int i = 0; i < lv[0].Length; i++) lv[0][i] = baseValues[i];
                for (int l = 1; l < levels; l++)
                {
                    int s = sz[l - 1] >> 1, ps = sz[l - 1]; sz[l] = s;
                    var a = lv[l] = new uint[s * s]; var p = lv[l - 1];
                    for (int y = 0; y < s; y++)
                        for (int x = 0; x < s; x++)
                            a[y * s + x] = p[(2 * y) * ps + 2 * x] + p[(2 * y) * ps + 2 * x + 1] + p[(2 * y + 1) * ps + 2 * x] + p[(2 * y + 1) * ps + 2 * x + 1];
                }
            }
            uint V(int l, int x, int y) => lv[l][y * sz[l] + x];
            public (int x, int y) SampleNode()
            {
                int l = lv.Length - 1, x = 0, y = 0;
                while (l > 0)
                {
                    int cl = l - 1, x2 = x * 2, y2 = y * 2;
                    uint v1 = V(cl, x2, y2), v2 = V(cl, x2 + 1, y2), v3 = V(cl, x2, y2 + 1), v4 = V(cl, x2 + 1, y2 + 1);
                    float num = (float)v1 + v2 + v3 + v4, r = UnityEngine.Random.value;
                    if (v1 / num >= r) { x = x2; y = y2; }
                    else if ((float)(v1 + v2) / num >= r) { x = x2 + 1; y = y2; }
                    else if ((float)(v1 + v2 + v3) / num >= r) { x = x2; y = y2 + 1; }
                    else { x = x2 + 1; y = y2 + 1; }
                    l = cl;
                }
                return (x, y);
            }
        }

        sealed class Fill
        {
            readonly SpawnRunResult res; readonly SpawnRunOptions opt;
            readonly Dictionary<string, int> prefabIndex = new(StringComparer.Ordinal);
            readonly Dictionary<string, float> blockRadius = new(StringComparer.Ordinal);
            // placement-ray approximation: map objects (raster) + this run's spawned colliders (disc hash)
            byte[] blocked; int bRes; float bCell, half;
            readonly Dictionary<long, List<(float x, float z, float r2)>> discs = new();
            const float DiscCell = 8f;

            public Fill(SpawnRunResult r, SpawnRunOptions o) { res = r; opt = o; half = TerrainMeta.Size.x * 0.5f; }

            public void BuildObstacles(List<SpawnObstacle> obs)
            {
                if (obs == null || obs.Count == 0) return;
                float size = TerrainMeta.Size.x;
                bCell = size <= 2100f ? 1f : size <= 4200f ? 2f : 4f;
                bRes = (int)Math.Ceiling(size / bCell);
                blocked = new byte[bRes * bRes];
                var hm = TerrainMeta.HeightMap;
                int cells = 0;
                Parallel.ForEach(Partitioner(obs.Count), range =>
                {
                    int local = 0;
                    for (int i = range.Item1; i < range.Item2; i++) local += Raster(obs[i], hm);
                    Interlocked.Add(ref cells, local);
                });
                res.ObstacleCells = blocked.Count(b => b != 0);
                res.Obstacles = obs.Count;
            }

            static IEnumerable<Tuple<int, int>> Partitioner(int n)
            {
                int step = Math.Max(64, n / (Environment.ProcessorCount * 4));
                for (int i = 0; i < n; i += step) yield return Tuple.Create(i, Math.Min(n, i + step));
            }

            int Raster(SpawnObstacle o, TerrainHeightMap hm)
            {
                if (!NMat.Invert(o.LocalToWorld, out var w2l)) return 0;
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                for (int c = 0; c < 8; c++)
                {
                    var p = NVec3.Transform(new NVec3((c & 1) != 0 ? o.Max.X : o.Min.X, (c & 2) != 0 ? o.Max.Y : o.Min.Y, (c & 4) != 0 ? o.Max.Z : o.Min.Z), o.LocalToWorld);
                    minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X); minZ = Math.Min(minZ, p.Z); maxZ = Math.Max(maxZ, p.Z);
                }
                int x0 = Math.Max(0, (int)Math.Floor((minX + half) / bCell)), x1 = Math.Min(bRes - 1, (int)Math.Floor((maxX + half) / bCell));
                int z0 = Math.Max(0, (int)Math.Floor((minZ + half) / bCell)), z1 = Math.Min(bRes - 1, (int)Math.Floor((maxZ + half) / bCell));
                if (x1 < x0 || z1 < z0 || (long)(x1 - x0 + 1) * (z1 - z0 + 1) > 4_000_000) return 0;
                var dl = NVec3.TransformNormal(new NVec3(0, -1, 0), w2l);
                int n = 0;
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float wx = -half + (x + 0.5f) * bCell, wz = -half + (z + 0.5f) * bCell;
                        var ol = NVec3.Transform(new NVec3(wx, 2000f, wz), w2l);
                        if (!Slab(ol, dl, o.Min, o.Max, out float t)) continue;
                        var hit = NVec3.Transform(ol + dl * t, o.LocalToWorld);
                        if (hit.Y < hm.GetHeight(new Vector3(wx, 0f, wz)) + 0.3f) continue;   // buried part
                        blocked[z * bRes + x] = 1; n++;
                    }
                return n;
            }

            static bool Slab(NVec3 o, NVec3 d, NVec3 mn, NVec3 mx, out float tEnter)
            {
                float t0 = 0f, t1 = float.MaxValue;
                tEnter = 0f;
                for (int a = 0; a < 3; a++)
                {
                    float oa = a == 0 ? o.X : a == 1 ? o.Y : o.Z, da = a == 0 ? d.X : a == 1 ? d.Y : d.Z;
                    float lo = a == 0 ? mn.X : a == 1 ? mn.Y : mn.Z, hi = a == 0 ? mx.X : a == 1 ? mx.Y : mx.Z;
                    if (Math.Abs(da) < 1e-9f) { if (oa < lo || oa > hi) return false; continue; }
                    float ta = (lo - oa) / da, tb = (hi - oa) / da;
                    if (ta > tb) (ta, tb) = (tb, ta);
                    t0 = Math.Max(t0, ta); t1 = Math.Min(t1, tb);
                    if (t0 > t1) return false;
                }
                tEnter = t0;
                return true;
            }

            bool Blocked(Vector3 p)
            {
                if (blocked != null)
                {
                    int x = (int)((p.x + half) / bCell), z = (int)((p.z + half) / bCell);
                    if ((uint)x < (uint)bRes && (uint)z < (uint)bRes && blocked[z * bRes + x] != 0) return true;
                }
                int cx = (int)Math.Floor(p.x / DiscCell), cz = (int)Math.Floor(p.z / DiscCell);
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                        if (discs.TryGetValue(((long)(cx + dx) << 32) ^ (uint)(cz + dz), out var l))
                            foreach (var d in l)
                            {
                                float ex = p.x - d.x, ez = p.z - d.z;
                                if (ex * ex + ez * ez < d.r2) return true;
                            }
                return false;
            }

            void AddDisc(Vector3 p, float r)
            {
                if (r <= 0f) return;
                long k = ((long)(int)Math.Floor(p.x / DiscCell) << 32) ^ (uint)(int)Math.Floor(p.z / DiscCell);
                if (!discs.TryGetValue(k, out var l)) discs[k] = l = new List<(float, float, float)>();
                l.Add((p.x, p.z, r * r));
            }

            // Footprint radius of the colliders a downward placement ray would hit (layers of PlacementCheckMask).
            float BlockRadius(Prefab p)
            {
                if (blockRadius.TryGetValue(p.Name, out float r)) return r;
                float cap = 0f, box = 0f, mesh = 0f;
                try
                {
                    foreach (var c in p.Object.GetComponentsInChildren<Collider>(true))
                    {
                        if (c == null || c.isTrigger || ((PlacementCheckMask >> (c.gameObject.layer & 31)) & 1) == 0) continue;
                        var b = c.bounds;
                        float e = Math.Min(b.extents.x, b.extents.z);
                        if (Math.Abs(b.center.x) > 4f || Math.Abs(b.center.z) > 4f) continue;   // branch / side colliders
                        if (c is CapsuleCollider || c is SphereCollider) cap = Math.Max(cap, e);
                        else if (c is BoxCollider) box = Math.Max(box, e);
                        else mesh = Math.Max(mesh, e * 0.5f);
                    }
                }
                catch { }
                r = Math.Min(4f, cap > 0f ? cap : box > 0f ? box : mesh);
                blockRadius[p.Name] = r;
                return r;
            }

            sealed class Pop
            {
                public SpawnPopulationDef Def; public int Index; public Prefab[] Prefabs; public SpawnFilter Filter;
                public byte[] Base; public float Density; public int Target; public SpawnPopulationStats Stats;
            }

            public void Populate(IReadOnlyList<SpawnPopulationDef> defs, Action<string, float> progress)
            {
                int popRes = Mathf.NextPowerOfTwo((int)(World.Size * 0.25f));
                var list = new List<Pop>();
                for (int i = 0; i < defs.Count; i++)
                {
                    var d = defs[i];
                    if (d == null || (opt.OnlyPopulations != null && !opt.OnlyPopulations.Contains(d.Name))) continue;
                    if (opt.Cancel.IsCancellationRequested) { res.Cancelled = true; return; }
                    progress?.Invoke("Loading " + d.Name, 0.05f + 0.25f * i / Math.Max(1, defs.Count));
                    var st = new SpawnPopulationStats { Name = d.Name };
                    res.Stats.Add(st);
                    Prefab[] pf;
                    try
                    {
                        if (d.ResourceList != null && d.ResourceList.Length > 0)
                            pf = d.ResourceList.Where(n => !string.IsNullOrEmpty(n)).Select(n => n.ToLowerInvariant())
                                .Select(n => new Prefab(n, GameManager.server.FindPrefab(n), GameManager.server, PrefabAttribute.server)).ToArray();
                        else if (!string.IsNullOrEmpty(d.ResourceFolder))
                            pf = Prefab.Load(Prefab.AutospawnRoot + d.ResourceFolder, null, null, useProbabilities: false, useWorldConfig: false) ?? Array.Empty<Prefab>();
                        else pf = Array.Empty<Prefab>();
                    }
                    catch (Exception ex) { Debug.LogWarning($"[spawns] {d.Name}: {ex.Message}"); continue; }
                    pf = pf.Where(p => p != null && p.Object != null).ToArray();
                    st.Prefabs = pf.Length;
                    if (pf.Length == 0) continue;
                    var p0 = new Pop { Def = d, Index = i, Prefabs = pf, Stats = st };
                    p0.Filter = new SpawnFilter
                    {
                        SplatType = (TerrainSplat.Enum)d.SplatType, BiomeType = (TerrainBiome.Enum)d.BiomeType,
                        TopologyAny = (TerrainTopology.Enum)d.TopologyAny, TopologyAll = (TerrainTopology.Enum)d.TopologyAll, TopologyNot = (TerrainTopology.Enum)d.TopologyNot,
                    };
                    // GetBaseMapValues + SpawnDistribution.Density
                    var bv = new byte[popRes * popRes];
                    var filter = p0.Filter; float cutoff = d.FilterCutoff;
                    Parallel.For(0, popRes, z =>
                    {
                        for (int x = 0; x < popRes; x++)
                        {
                            float f = filter.GetFactor((x + 0.5f) / popRes, (z + 0.5f) / popRes);
                            bv[z * popRes + x] = (byte)(f > cutoff ? 255f * f : 0f);
                        }
                    });
                    long sum = 0; foreach (var b in bv) sum += b;
                    p0.Base = bv; p0.Density = sum / (255f * bv.Length);
                    st.FilterDensity = p0.Density;
                    // GetTargetCount
                    float area = TerrainMeta.Size.x * TerrainMeta.Size.z, dens = d.TargetDensity * 1e-6f;
                    if (!d.ScaleWithLargeMaps) area = Math.Min(area, 16000000f);
                    if (d.ScaleWithSpawnFilter) dens *= p0.Density;
                    float w = 0f; foreach (var p in pf) w += p.Weight != null && p.Weight.IsActiveInEra() ? p.Weight.Scale : 1f;
                    p0.Target = (int)Math.Round(area * dens * (w / pf.Length) * opt.DensityScale);
                    if (p0.Target <= 0 || sum == 0) { p0.Base = null; continue; }
                    list.Add(p0);
                }
                long totalTarget = list.Sum(p => (long)p.Target);
                if (opt.MaxTotal > 0 && totalTarget > opt.MaxTotal)
                {
                    double k = opt.MaxTotal / (double)totalTarget;
                    foreach (var p in list) p.Target = (int)Math.Floor(p.Target * k);
                }
                foreach (var p in list) p.Stats.Target = p.Target;
                for (int i = 0; i < list.Count; i++)
                {
                    if (opt.Cancel.IsCancellationRequested) { res.Cancelled = true; return; }
                    var p = list[i];
                    progress?.Invoke($"Spawning {p.Def.Name} ({p.Target})", 0.3f + 0.7f * i / Math.Max(1, list.Count));
                    UnityEngine.Random.InitState((int)(Fnv(p.Def.Name) ^ (uint)opt.Seed * 2654435761u));
                    SubFill(p);
                    p.Base = null;
                }
            }

            // DensitySpawnPopulation.SubFill (initial spawn) with SpawnDistribution.Sample and SpawnHandler.Validate.
            void SubFill(Pop pop)
            {
                var d = pop.Def; var st = pop.Stats;
                var qt = new Quadtree(pop.Base);
                Vector3 origin = TerrainMeta.Position, size = TerrainMeta.Size;
                float ax = size.x / qt.Size, az = size.z / qt.Size;
                float maxDensity = 2f * d.TargetDensity * 1e-6f;
                float perCell = Math.Max(d.ClusterSizeMax, GridCell * GridCell * maxDensity);
                int gridRes = Math.Max(1, (int)Math.Ceiling(size.x / GridCell));
                var grid = new int[gridRes * gridRes];
                int numToFill = pop.Target;
                // UpdateWeights
                int n = pop.Prefabs.Length;
                var weight = new float[n]; float wsum = 0f;
                for (int i = 0; i < n; i++) { weight[i] = pop.Prefabs[i].Parameters != null ? pop.Prefabs[i].Parameters.Count : 1f; wsum += weight[i]; }
                int per = (int)Math.Ceiling(pop.Target / wsum);
                var numToSpawn = new int[n]; int sumToSpawn = 0;
                for (int i = 0; i < n; i++)
                {
                    float w = weight[i];
                    var pw = pop.Prefabs[i].Weight;
                    if (pw != null && pw.IsActiveInEra()) w *= pw.Scale;
                    numToSpawn[i] = Math.Max((int)Math.Floor(w * per), 0);
                    sumToSpawn += numToSpawn[i];
                }
                int attempts = numToFill * Math.Max(1, d.SpawnAttemptsInitial);
                var hm = TerrainMeta.HeightMap;
                var filter = pop.Filter;
                MonumentType[] monFilter = d.FilterOutMonuments != null && d.FilterOutMonuments.Length > 0 ? d.FilterOutMonuments.Select(m => (MonumentType)m).ToArray() : null;
                int guard = 0;
                while (numToFill >= d.ClusterSizeMax && attempts > 0 && sumToSpawn > 0)
                {
                    if ((++guard & 1023) == 0 && opt.Cancel.IsCancellationRequested) { res.Cancelled = true; return; }
                    var node = qt.SampleNode();
                    int f = UnityEngine.Random.Range(d.ClusterSizeMin, d.ClusterSizeMax + 1);
                    f = Math.Min(Math.Min(attempts, numToFill), Math.Min(f, sumToSpawn));
                    for (int c = 0; c < f; c++)
                    {
                        attempts--; st.Attempts++;
                        bool ok = Sample(node, ax, az, origin, d, filter, hm, out Vector3 pos, out Quaternion rot, out bool wasBlocked);
                        if (!ok && wasBlocked) st.Blocked++;
                        if (ok && d.FilterRadius > 0f)
                            ok = filter.GetFactor(pos + Vector3.forward * d.FilterRadius) > 0f && filter.GetFactor(pos - Vector3.forward * d.FilterRadius) > 0f
                              && filter.GetFactor(pos + Vector3.right * d.FilterRadius) > 0f && filter.GetFactor(pos - Vector3.right * d.FilterRadius) > 0f;
                        if (ok && d.MaxDistanceFromWater > 0f) ok = NearWater(pos, d.MaxDistanceFromWater);
                        if (ok && monFilter != null) ok = TerrainMeta.Path.FindMonumentWithBoundsOverlap(pos, monFilter) == null;
                        if (!ok) { st.InvalidSample++; continue; }
                        // TryTakeRandomPrefab
                        int pick = -1, rr = UnityEngine.Random.Range(0, sumToSpawn);
                        for (int i = 0; i < n; i++) if ((rr -= numToSpawn[i]) < 0) { pick = i; break; }
                        if (pick < 0) continue;
                        numToSpawn[pick]--; sumToSpawn--;
                        int gx = Math.Clamp((int)((pos.x - origin.x) / GridCell), 0, gridRes - 1), gz = Math.Clamp((int)((pos.z - origin.z) / GridCell), 0, gridRes - 1);
                        var prefab = pop.Prefabs[pick];
                        if (grid[gz * gridRes + gx] >= perCell) { st.Overflow++; numToSpawn[pick]++; sumToSpawn++; continue; }
                        if (!Validate(prefab, filter, pos, rot, out Vector3 vp, out Quaternion vr, out Vector3 vs)) { st.Rejected++; numToSpawn[pick]++; sumToSpawn++; continue; }
                        numToFill--; st.Spawned++;
                        grid[gz * gridRes + gx]++;
                        AddDisc(pos, BlockRadius(prefab) * Math.Max(vs.x, vs.z));
                        if (!prefabIndex.TryGetValue(prefab.Name, out int pi)) { pi = res.Prefabs.Count; res.Prefabs.Add(prefab.Name); prefabIndex[prefab.Name] = pi; }
                        res.Spawned.Add(new SpawnedEntity { Population = pop.Index, Prefab = pi, Position = new NVec3(vp.x, vp.y, vp.z), Rotation = new NQuat(vr.x, vr.y, vr.z, vr.w), Scale = new NVec3(vs.x, vs.y, vs.z) });
                    }
                }
            }

            bool Sample((int x, int y) node, float ax, float az, Vector3 origin, SpawnPopulationDef d, SpawnFilter filter, TerrainHeightMap hm, out Vector3 pos, out Quaternion rot, out bool wasBlocked)
            {
                wasBlocked = false;
                float dith = d.ClusterDithering;
                for (int i = 0; i < 15; i++)
                {
                    pos = origin;
                    pos.x += node.x * ax + UnityEngine.Random.value * ax + UnityEngine.Random.Range(-dith, dith);
                    pos.z += node.y * az + UnityEngine.Random.value * az + UnityEngine.Random.Range(-dith, dith);
                    float h = hm.GetHeight(pos);
                    if (h <= pos.y || filter.GetFactor(pos) <= d.FilterCutoff) continue;
                    var p = new Vector3(pos.x, h, pos.z);
                    if (Blocked(p)) { wasBlocked = true; continue; }
                    pos = p;
                    rot = Quaternion.Euler(0f, UnityEngine.Random.Range(0f, 360f), 0f);
                    if (d.AlignToNormal) rot = QuaternionEx.LookRotationForcedUp(rot * Vector3.forward, hm.GetNormal(pos));
                    return true;
                }
                pos = Vector3.zero; rot = Quaternion.identity;
                return false;
            }

            static bool Validate(Prefab prefab, SpawnFilter filter, Vector3 pos, Quaternion rot, out Vector3 vp, out Quaternion vr, out Vector3 vs)
            {
                vp = pos; vr = rot; vs = Vector3.one;
                try
                {
                    prefab.ApplyDecorComponents(ref vp, ref vr, ref vs);
                    if (!prefab.ApplyTerrainFilters(vp, vr, vs)) return false;
                    if (!prefab.ApplyWaterChecks(vp, vr, vs)) return false;
                    Vector3 anchored = vp;
                    if (!prefab.ApplyTerrainAnchors(ref anchored, vr, vs, TerrainAnchorMode.MinimizeMovement, filter)) return false;
                    if (!prefab.ApplyTerrainChecks(anchored, vr, vs, filter)) return false;
                    return true;
                }
                catch (Exception) { return false; }
            }

            // TerrainTexturing.GetCoarseDistanceToShore > -maxDist: land within maxDist of real water.
            static bool NearWater(Vector3 p, float maxDist)
            {
                var wm = TerrainMeta.WaterMap; var hm = TerrainMeta.HeightMap; var tm = TerrainMeta.TopologyMap;
                for (int ring = 0; ring <= 3; ring++)
                {
                    float r = maxDist * ring / 3f;
                    int steps = ring == 0 ? 1 : 12;
                    for (int s = 0; s < steps; s++)
                    {
                        float a = s * Mathf.PI * 2f / steps;
                        var q = new Vector3(p.x + Mathf.Cos(a) * r, 0f, p.z + Mathf.Sin(a) * r);
                        if (TerrainMeta.OutOfBounds(q)) continue;
                        if (wm != null && wm.GetHeight(q) > hm.GetHeight(q) + 0.1f) return true;
                        if (tm != null && (tm.GetTopology(q) & (int)(TerrainTopology.Enum.Ocean | TerrainTopology.Enum.River | TerrainTopology.Enum.Lake)) != 0) return true;
                    }
                }
                return false;
            }
        }
    }
}
