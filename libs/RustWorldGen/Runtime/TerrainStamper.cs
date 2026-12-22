using System;
using System.Collections.Generic;
using RustBuild.MapIO;
using RustWorldGen.Data;
using Unity.Collections;
using UnityEngine;
using NVec3 = System.Numerics.Vector3;

namespace RustWorldGen
{
    /// <summary>
    /// Terrain maps in the library / .map blob layout: row-major [z * res + x] with z = 0 at Unity -Z, planar
    /// channels [(c * res + z) * res + x] for splat (8) and biome. The terrain spans -WorldSize/2..+WorldSize/2 in
    /// X/Z and BaseY..BaseY+HeightRange in Y (Rust: -500..500). Arrays are full size; null = map absent.
    /// </summary>
    public sealed class TerrainStampMaps
    {
        public float WorldSize;
        public float BaseY = -500f, HeightRange = 1000f;
        public int HeightRes; public short[] Height;
        public int SplatRes; public byte[] Splat;
        public int BiomeRes; public byte[] Biome; public int BiomeChannels = 5;
        public int AlphaRes; public byte[] Alpha;
        public int TopologyRes; public int[] Topology;
        public int WaterRes; public short[] Water;
        /// <summary>Only the alpha map is read back (TerrainPlacements stamp alpha only; the rest still runs). The decoded
        /// height/splat/biome/topology/water stamp textures of a monument were most of a stamp's garbage.</summary>
        public bool AlphaOnly;
        public byte[] Placement;   // optional TerrainPlacementMap state (alpha resolution, 1 byte per cell; test dumps of the game's mid-generation state)

        /// <summary>Reads the terrain blobs of a WorldData (copies; the blob layout already is the library layout).</summary>
        public static TerrainStampMaps FromWorldData(WorldData w)
        {
            var m = new TerrainStampMaps { WorldSize = w.size };
            foreach (var md in w.maps)
            {
                if (md?.data == null) continue;
                int n = md.data.Length;
                switch (md.name)
                {
                    case "height": m.HeightRes = Side(n / 2); m.Height = new short[n / 2]; Buffer.BlockCopy(md.data, 0, m.Height, 0, n); break;
                    case "splat": m.SplatRes = Side(n / 8); m.Splat = (byte[])md.data.Clone(); break;
                    case "biome":
                        m.BiomeChannels = Side(n / 5) > 0 ? 5 : 4;
                        m.BiomeRes = Side(n / m.BiomeChannels); m.Biome = (byte[])md.data.Clone(); break;
                    case "alpha": m.AlphaRes = Side(n); m.Alpha = (byte[])md.data.Clone(); break;
                    case "topology": m.TopologyRes = Side(n / 4); m.Topology = new int[n / 4]; Buffer.BlockCopy(md.data, 0, m.Topology, 0, n); break;
                    case "water": m.WaterRes = Side(n / 2); m.Water = new short[n / 2]; Buffer.BlockCopy(md.data, 0, m.Water, 0, n); break;
                    case "placement": m.Placement = (byte[])md.data.Clone(); break;
                }
            }
            return m;
        }

        /// <summary>Writes the maps back into the WorldData blobs (height also into "terrain", as the game saves both).</summary>
        public void WriteTo(WorldData w)
        {
            foreach (var md in w.maps)
            {
                if (md == null) continue;
                switch (md.name)
                {
                    case "height": case "terrain": if (Height != null) { md.data = new byte[Height.Length * 2]; Buffer.BlockCopy(Height, 0, md.data, 0, md.data.Length); } break;
                    case "splat": if (Splat != null) md.data = (byte[])Splat.Clone(); break;
                    case "biome": if (Biome != null) md.data = (byte[])Biome.Clone(); break;
                    case "alpha": if (Alpha != null) md.data = (byte[])Alpha.Clone(); break;
                    case "topology": if (Topology != null) { md.data = new byte[Topology.Length * 4]; Buffer.BlockCopy(Topology, 0, md.data, 0, md.data.Length); } break;
                    case "water": if (Water != null) { md.data = new byte[Water.Length * 2]; Buffer.BlockCopy(Water, 0, md.data, 0, md.data.Length); } break;
                }
            }
        }

        static int Side(int cells)
        {
            int r = (int)Math.Round(Math.Sqrt(cells));
            return r * r == cells ? r : 0;
        }
    }

    /// <summary>Inclusive cell rectangle in one map's grid (library layout). Empty when X1 &lt; X0.</summary>
    public struct StampRect
    {
        public int X0, Z0, X1, Z1;
        public bool IsEmpty => X1 < X0 || Z1 < Z0;
        public static readonly StampRect Empty = new StampRect { X0 = 0, Z0 = 0, X1 = -1, Z1 = -1 };
        public override string ToString() => IsEmpty ? "empty" : $"x {X0}..{X1} z {Z0}..{Z1}";
    }

    public sealed class TerrainStampResult
    {
        public bool Applied;
        public string Message;
        /// <summary>Conservative Unity-space XZ bounds of everything the stamp can touch.</summary>
        public float MinX, MinZ, MaxX, MaxZ;
        /// <summary>The same bounds per map grid (+ a small stencil margin); nothing outside them is written.</summary>
        public StampRect Height, Splat, Biome, Alpha, Topology, Water;
        public int Placements, Modifiers, ProceduralObjects;
        public readonly List<string> Log = new();
    }

    /// <summary>
    /// Applies a prefab's own terrain stamp to existing terrain, exactly as the game does when it spawns the prefab
    /// (World.AddPrefab → TerrainPlacements, TerrainModifiers, spawn; then ProcessProceduralObjects for the
    /// AddToHeightMap/AddToAlphaMap/AddToWaterMap objects the spawn queued). Uses the library's static game state,
    /// so it runs under the generator's lock and resets that state afterwards.
    /// </summary>
    public static class TerrainStamper
    {
        const int StencilMargin = 3;   // slope/normal + bilinear reads reach a cell or two past the footprint

        /// <summary>Counts the prefab's TerrainPlacements / TerrainModifiers (0/0 = nothing to stamp, or unknown prefab).</summary>
        public static (int placements, int modifiers, bool found) Describe(IPrefabSource src, string prefabPath)
        {
            lock (WorldGenerator.gate)
            {
                try
                {
                    ResetStatics(src, 1000);
                    Prefab prefab = Prefab.Load(StringPool.Get(prefabPath));
                    if (prefab == null || !prefab.Object) return (0, 0, false);
                    return (PrefabAttribute.server.FindAll<TerrainPlacement>(prefab.ID).Length, PrefabAttribute.server.FindAll<TerrainModifier>(prefab.ID).Length, true);
                }
                finally { Cleanup(); }
            }
        }

        /// <summary>
        /// Stamps prefabPath at Unity-space position / euler rotation (degrees, as stored in a .map) / scale into maps
        /// (modified in place). Returns what was applied and the affected rectangles.
        /// </summary>
        public static TerrainStampResult Apply(TerrainStampMaps maps, IPrefabSource src, string prefabPath, NVec3 position, NVec3 eulerDegrees, NVec3 scale, string category = "Decor")
        {
            if (maps == null) throw new ArgumentNullException(nameof(maps));
            if (src == null) throw new ArgumentNullException(nameof(src));
            var r = new TerrainStampResult { Height = StampRect.Empty, Splat = StampRect.Empty, Biome = StampRect.Empty, Alpha = StampRect.Empty, Topology = StampRect.Empty, Water = StampRect.Empty };
            if (maps.Height == null || maps.HeightRes < 2 || maps.WorldSize <= 0) { r.Message = "no height map"; return r; }
            lock (WorldGenerator.gate)
            {
                // a 4-channel biome (no Jungle plane) is widened to the 5 planes the game code indexes, narrowed after
                byte[] biome5 = maps.Biome;
                if (maps.Biome != null && maps.BiomeChannels != 5)
                {
                    int plane = maps.BiomeRes * maps.BiomeRes;
                    biome5 = new byte[plane * 5];
                    Buffer.BlockCopy(maps.Biome, 0, biome5, 0, Math.Min(maps.Biome.Length, plane * maps.BiomeChannels));
                }
                try
                {
                    ResetStatics(src, maps.WorldSize);
                    SetupTerrain(maps, biome5); TerrainPlacement.AlphaOnly = maps.AlphaOnly;

                    Prefab prefab = Prefab.Load(StringPool.Get(prefabPath));
                    if (prefab == null || !prefab.Object) { r.Message = "prefab not found in the server files: " + prefabPath; return r; }
                    TerrainPlacement[] placements = PrefabAttribute.server.FindAll<TerrainPlacement>(prefab.ID);
                    TerrainModifier[] modifiers = PrefabAttribute.server.FindAll<TerrainModifier>(prefab.ID);
                    r.Placements = placements.Length; r.Modifiers = modifiers.Length;

                    Vector3 pos = new Vector3(position.X, position.Y, position.Z);
                    Quaternion rot = Quaternion.Euler(eulerDegrees.X, eulerDegrees.Y, eulerDegrees.Z);
                    Vector3 scl = new Vector3(scale.X, scale.Y, scale.Z);
                    float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
                    void Grow(Vector3 p) { minX = Math.Min(minX, p.x); maxX = Math.Max(maxX, p.x); minZ = Math.Min(minZ, p.z); maxZ = Math.Max(maxZ, p.z); }
                    // bounds use the rotation AddPrefab will apply (it re-derives it from euler angles)
                    Quaternion rotA = Quaternion.Euler(rot.eulerAngles);
                    foreach (TerrainPlacement p in placements)
                    {
                        // same matrix as TerrainPlacementEx; footprint = the larger of extents / Radius (Monument)
                        Matrix4x4 l2w = Matrix4x4.TRS(pos + rotA * Vector3.Scale(p.worldPosition, scl), rotA * p.worldRotation, scl);
                        float hx = Math.Abs(p.extents.x), hz = Math.Abs(p.extents.z);
                        if (p is Monument mo) { float rad = mo.Radius == 0f ? p.extents.x : mo.Radius; hx = Math.Max(hx, Math.Abs(rad)); hz = Math.Max(hz, Math.Abs(rad)); }
                        for (int k = 0; k < 4; k++)
                            Grow(l2w.MultiplyPoint3x4(p.offset + new Vector3((k & 1) == 0 ? -hx : hx, 0f, (k & 2) == 0 ? -hz : hz)));
                    }
                    foreach (TerrainModifier m in modifiers)
                    {
                        Vector3 c = pos + rotA * Vector3.Scale(m.worldPosition, scl);
                        float rad = Math.Abs(scl.y * m.Radius) + Math.Abs(scl.y * m.Fade);
                        Grow(c - new Vector3(rad, 0f, rad)); Grow(c + new Vector3(rad, 0f, rad));
                    }

                    // the game's spawn path: placements, modifiers, Spawn (Awake queues ProceduralObjects)
                    World.AddPrefab(category, prefab, pos, rot, scl);
                    try { MessageCache.RunPendingStarts(); }   // the game runs Start before the next generation step
                    catch (Exception ex) { r.Log.Add("Start(): " + ex.Message); }

                    List<ProceduralObject> queued = SingletonComponent<WorldSetup>.Instance.ProceduralObjects;
                    r.ProceduralObjects = queued.Count;
                    foreach (ProceduralObject po in queued)
                    {
                        if (!po) continue;
                        if (po is AddToAlphaMap am)
                        {
                            var obb = new OBB(am.transform, am.bounds);
                            Grow(obb.GetPoint(-1f, 0f, -1f)); Grow(obb.GetPoint(1f, 0f, -1f)); Grow(obb.GetPoint(-1f, 0f, 1f)); Grow(obb.GetPoint(1f, 0f, 1f));
                        }
                        else
                        {
                            Collider col = po.GetComponent<Collider>();
                            if (col != null) { Bounds b = col.bounds; Grow(b.min); Grow(b.max); }
                        }
                    }
                    var ppo = new GameObject("ProcessProceduralObjects").AddComponent<ProcessProceduralObjects>();
                    ppo.Process(0u);

                    if (minX > maxX) { r.Message = "prefab has no terrain stamp"; r.Applied = false; }
                    else
                    {
                        r.MinX = minX; r.MaxX = maxX; r.MinZ = minZ; r.MaxZ = maxZ;
                        r.Height = CellRect(TerrainMeta.HeightMap, minX, minZ, maxX, maxZ);
                        r.Splat = maps.Splat != null ? CellRect(TerrainMeta.SplatMap, minX, minZ, maxX, maxZ) : StampRect.Empty;
                        r.Biome = maps.Biome != null ? CellRect(TerrainMeta.BiomeMap, minX, minZ, maxX, maxZ) : StampRect.Empty;
                        r.Alpha = maps.Alpha != null ? CellRect(TerrainMeta.AlphaMap, minX, minZ, maxX, maxZ) : StampRect.Empty;
                        r.Topology = maps.Topology != null ? CellRect(TerrainMeta.TopologyMap, minX, minZ, maxX, maxZ) : StampRect.Empty;
                        r.Water = maps.Water != null ? CellRect(TerrainMeta.WaterMap, minX, minZ, maxX, maxZ) : StampRect.Empty;
                        r.Applied = true;
                        r.Message = $"stamped {prefabPath}: {r.Placements} placement(s), {r.Modifiers} modifier(s), {r.ProceduralObjects} procedural object(s)";
                    }
                    if (biome5 != maps.Biome)
                    {
                        int plane = maps.BiomeRes * maps.BiomeRes;
                        Buffer.BlockCopy(biome5, 0, maps.Biome, 0, Math.Min(maps.Biome.Length, plane * maps.BiomeChannels));
                    }
                    return r;
                }
                finally { Cleanup(); }
            }
        }

        static StampRect CellRect(TerrainMap map, float minX, float minZ, float maxX, float maxZ)
        {
            int res = map.res;
            return new StampRect
            {
                X0 = Math.Max(0, map.Index(TerrainMeta.NormalizeX(minX)) - StencilMargin),
                X1 = Math.Min(res - 1, map.Index(TerrainMeta.NormalizeX(maxX)) + StencilMargin),
                Z0 = Math.Max(0, map.Index(TerrainMeta.NormalizeZ(minZ)) - StencilMargin),
                Z1 = Math.Min(res - 1, map.Index(TerrainMeta.NormalizeZ(maxZ)) + StencilMargin),
            };
        }

        // WorldGenerator.Setup minus the pipeline (same statics a generation starts from)
        internal static void ResetStatics(IPrefabSource src, float worldSize)
        {
            MessageCache.Clear();
            WorldGenContext.Source = src;
            WorldGenContext.Config = new WorldGenConfig { Size = (uint)Math.Round(worldSize) };
            WorldGenContext.PathHierarchies = new List<int>();
            StringPool.Clear();
            PrefabAttribute.server = new PrefabAttribute.Library(clientside: false, serverside: true);
            GameManager.server = new GameManager();
            TerrainMeta.Reset();
            World.Reset();
            World.Size = (uint)Math.Round(worldSize);   // not InitSize: editor maps may exceed the generator's 6000 clamp
            World.InitSeed(0); World.InitSalt(0);
            World.Config = new WorldConfig();
            var ws = new GameObject("World Setup").AddComponent<WorldSetup>();
            SingletonComponent<WorldSetup>.Instance = ws;
        }

        // TerrainMeta.CreateTerrain, but the maps wrap the caller's arrays (no copies) at their own resolutions
        internal static void SetupTerrain(TerrainStampMaps m, byte[] biome5)
        {
            float size = m.WorldSize;
            int splatRes = m.Splat != null ? m.SplatRes : Math.Max(m.TopologyRes, Math.Max(m.AlphaRes, m.BiomeRes));
            if (splatRes < 2) splatRes = Math.Max(2, (m.HeightRes - 1) / 2);
            var data = new TerrainData { heightmapResolution = m.HeightRes, alphamapResolution = splatRes, baseMapResolution = 1, size = new Vector3(size, m.HeightRange, size) };
            var go = new GameObject("Terrain");
            go.transform.position = new Vector3(-size * 0.5f, m.BaseY, -size * 0.5f);
            var meta = go.AddComponent<TerrainMeta>();
            var biome = go.AddComponent<TerrainBiomeMap>();
            var alpha = go.AddComponent<TerrainAlphaMap>();
            var height = go.AddComponent<TerrainHeightMap>();
            var splat = go.AddComponent<TerrainSplatMap>();
            var topo = go.AddComponent<TerrainTopologyMap>();
            var water = go.AddComponent<TerrainWaterMap>();
            var placement = go.AddComponent<TerrainPlacementMap>();
            go.AddComponent<TerrainPath>();
            meta.Init(data, new TerrainConfig());

            // absent maps get a neutral scratch map so the game code can run; it is never reported back
            Wrap(height, m.HeightRes, m.Height);
            height.normY = size / m.HeightRange / m.HeightRes;
            Wrap(splat, splatRes, m.Splat ?? new byte[8 * splatRes * splatRes]); splat.num = 8;
            int br = biome5 != null ? m.BiomeRes : splatRes;
            Wrap(biome, br, biome5 ?? new byte[5 * br * br]); biome.num = 5;
            int ar = m.Alpha != null ? m.AlphaRes : splatRes;
            Wrap(alpha, ar, m.Alpha ?? Filled(ar * ar, (byte)255));
            int tr = m.Topology != null ? m.TopologyRes : splatRes;
            Wrap(topo, tr, m.Topology ?? new int[tr * tr]);
            int wr = m.Water != null ? m.WaterRes : m.HeightRes;
            Wrap(water, wr, m.Water ?? new short[wr * wr]);   // water normals are not used by any stamp
            // blocked-placement map: scratch, never reported. placement.Setup() state (alpha-resolution map, all clear, enabled) on
            // one reused array instead of a new 4 MB map per stamp (a Double Check runs hundreds of stamps)
            int pr = splatRes * splatRes;
            if (placementScratch == null || placementScratch.Length != pr) placementScratch = new bool[pr]; else Array.Clear(placementScratch);
            Wrap(placement, splatRes, placementScratch); placement.Enable();
            foreach (var ext in go.GetComponents<TerrainExtension>()) ext.isInitialized = true;
        }

        static bool[] placementScratch;   // under WorldGenerator.gate

        static void Wrap<T>(TerrainMap<T> map, int res, T[] arr) where T : unmanaged
        {
            if (arr.Length < res * res) throw new ArgumentException($"{map.GetType().Name}: array too small for res {res}");
            map.res = res;
            map.src = map.dst = NativeArray<T>.Wrap(arr);
        }

        static byte[] Filled(int n, byte v) { var a = new byte[n]; Array.Fill(a, v); return a; }

        internal static void Cleanup()
        {
            // drop references to the caller's arrays and the spawned objects
            TerrainPlacement.AlphaOnly = false;
            TerrainMeta.Reset();
            SingletonComponent<WorldSetup>.Instance = null;
            GameManager.server = new GameManager();
            World.Reset();
            MessageCache.Clear();
            WorldGenContext.Source = null;   // as the generator does: the static kept the last prefab source (GBs) alive after the editor dropped it
        }
    }
}
