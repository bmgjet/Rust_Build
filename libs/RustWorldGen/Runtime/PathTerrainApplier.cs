using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using NVec3 = System.Numerics.Vector3;

namespace RustWorldGen
{
    /// <summary>River settings as GenerateRiverLayout gives them to its PathList, plus which generator steps to run.</summary>
    public sealed class RiverApplySettings
    {
        public float Width = 8f, InnerPadding = 1f, OuterPadding = 1f, InnerFade = 16f, OuterFade = 64f, RandomScale = 0.75f, TerrainOffset = -1.5f;
        public int Splat = 128, Topology = 16384;
        public bool Spline = true;
        public bool ScaleWithLength = true;   // AdjustTerrain*(scaleWidthWithLength: true): wider + deeper downstream, wide mouth
        public bool SmoothXZ = true, SmoothY = true, Resample = true;   // GenerateRiverLayout / GenerateRiverTerrain smoothing
        public bool Carve = true, Paint = true, Topo = true, Riverside = true;
    }

    public sealed class PathApplyResult
    {
        public bool Applied; public string Message;
        public NVec3[] Points;   // the river's points after the generator's smoothing / resampling (Unity space)
        public StampRect Height = StampRect.Empty, Splat = StampRect.Empty, Topology = StampRect.Empty;
        public float Length, MaxRadius;
    }

    /// <summary>
    /// Runs the procedural generator's own river code (PathList + GenerateRiverLayout smoothing, GenerateRiverTerrain,
    /// GenerateRiverTexture, GenerateRiverTopology incl. MarkRiverside) on existing terrain maps (modified in place).
    /// Uses the library's static game state, so it runs under the generator's lock and resets that state afterwards.
    /// </summary>
    public static class PathTerrainApplier
    {
        public static PathApplyResult ApplyRiver(TerrainStampMaps maps, NVec3[] points, RiverApplySettings s, string name = "River")
        {
            var r = new PathApplyResult();
            if (maps?.Height == null || maps.HeightRes < 2 || maps.WorldSize <= 0f) { r.Message = "no height map"; return r; }
            if (points == null || points.Length < 2) { r.Message = "a river needs at least 2 nodes"; return r; }
            lock (WorldGenerator.gate)
            {
                byte[] biome5 = null;
                try
                {
                    TerrainStamper.ResetStatics(null, maps.WorldSize);
                    TerrainStamper.SetupTerrain(maps, biome5);
                    var pts = new Vector3[points.Length];
                    for (int i = 0; i < pts.Length; i++) pts[i] = new Vector3(points[i].X, points[i].Y, points[i].Z);
                    var pl = new PathList(name, pts)
                    {
                        Spline = s.Spline, Width = s.Width, InnerPadding = s.InnerPadding, OuterPadding = s.OuterPadding, InnerFade = s.InnerFade, OuterFade = s.OuterFade,
                        RandomScale = s.RandomScale, MeshOffset = -0.5f, TerrainOffset = s.TerrainOffset, Topology = s.Topology, Splat = s.Splat, Start = true, End = true,
                    };
                    // GenerateRiverLayout: smoothen XZ 4, Y 8, resample 7.5 m
                    if (s.SmoothXZ) pl.Path.Smoothen(4, new Vector3(1f, 0f, 1f));
                    if (s.SmoothY) pl.Path.Smoothen(8, new Vector3(0f, 1f, 0f));
                    if (s.Resample && pl.Path.Points.Length >= 2) pl.Path.Resample(7.5f);
                    pl.Path.RecalculateTangents();
                    // GenerateRiverTerrain: another Y smoothen 8, then AdjustTerrainHeight with intensity 1 / fade 1
                    if (s.SmoothY) { pl.Path.Smoothen(8, Vector3.up); pl.Path.RecalculateTangents(); }
                    r.Points = new NVec3[pl.Path.Points.Length];
                    for (int i = 0; i < r.Points.Length; i++) r.Points[i] = new NVec3(pl.Path.Points[i].x, pl.Path.Points[i].y, pl.Path.Points[i].z);
                    r.Length = pl.Path.Length;
                    // footprint bounds: the widest radius the generator's GetRadius gives anywhere along the river
                    float half = s.Width * 0.5f, minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
                    for (float d = 0f; d <= pl.Path.Length + 1f; d += 1f)
                    {
                        float rad = PathList.GetRadius(d, pl.Path.Length, half, s.RandomScale, s.ScaleWithLength);
                        r.MaxRadius = Math.Max(r.MaxRadius, rad);
                        Vector3 p = s.Spline ? pl.Path.GetPointCubicHermite(d) : pl.Path.GetPoint(d);
                        float e = rad + s.OuterPadding + s.OuterFade + 2f;
                        minX = Math.Min(minX, p.x - e); maxX = Math.Max(maxX, p.x + e); minZ = Math.Min(minZ, p.z - e); maxZ = Math.Max(maxZ, p.z + e);
                    }
                    if (s.Carve)
                    {
                        TerrainMeta.HeightMap.Push();
                        pl.AdjustTerrainHeight(1f, 1f, s.ScaleWithLength);
                        TerrainMeta.HeightMap.Pop();
                        r.Height = Rect(TerrainMeta.HeightMap, minX, minZ, maxX, maxZ, 2);
                    }
                    if (s.Paint && maps.Splat != null && s.Splat != 0)
                    {
                        pl.AdjustTerrainTexture(s.ScaleWithLength);
                        r.Splat = Rect(TerrainMeta.SplatMap, minX, minZ, maxX, maxZ, 2);
                    }
                    if (s.Topo && maps.Topology != null && s.Topology != 0)
                    {
                        pl.AdjustTerrainTopology(s.ScaleWithLength);
                        var tr = Rect(TerrainMeta.TopologyMap, minX, minZ, maxX, maxZ, 2);
                        if (s.Riverside) { tr = Grow(tr, 14, TerrainMeta.TopologyMap.res); MarkRiverside(tr); }
                        r.Topology = tr;
                    }
                    r.Applied = true;
                    r.Message = $"river {r.Points.Length} points, {r.Length:0} m, widest {r.MaxRadius * 2f:0.#} m";
                    return r;
                }
                finally { TerrainStamper.Cleanup(); }
            }
        }

        static StampRect Rect(TerrainMap map, float minX, float minZ, float maxX, float maxZ, int margin)
        {
            int res = map.res;
            return new StampRect
            {
                X0 = Math.Max(0, map.Index(TerrainMeta.NormalizeX(minX)) - margin), X1 = Math.Min(res - 1, map.Index(TerrainMeta.NormalizeX(maxX)) + margin),
                Z0 = Math.Max(0, map.Index(TerrainMeta.NormalizeZ(minZ)) - margin), Z1 = Math.Min(res - 1, map.Index(TerrainMeta.NormalizeZ(maxZ)) + margin),
            };
        }

        static StampRect Grow(StampRect r, int n, int res) => new StampRect { X0 = Math.Max(0, r.X0 - n), Z0 = Math.Max(0, r.Z0 - n), X1 = Math.Min(res - 1, r.X1 + n), Z1 = Math.Min(res - 1, r.Z1 + n) };

        // GenerateRiverTopology.MarkRiverside on a window of the map (same Dilate2D, same transposed slope lookup as the
        // game: the row index goes to the X coordinate); the window is the river's footprint + twice the radius, so every
        // cell the dilation can reach from this river is inside it. Cells already processed for other rivers are
        // idempotent (the bits are only ORed).
        static void MarkRiverside(StampRect rc)
        {
            TerrainHeightMap heightmap = TerrainMeta.HeightMap;
            TerrainTopologyMap topomap = TerrainMeta.TopologyMap;
            NativeArray<int> map = topomap.dst;
            int res = topomap.res, h = rc.Z1 - rc.Z0 + 1, w = rc.X1 - rc.X0 + 1;
            if (h <= 0 || w <= 0) return;
            var sub = new int[h * w];
            for (int z = 0; z < h; z++) for (int x = 0; x < w; x++) sub[z * w + x] = map[(rc.Z0 + z) * res + rc.X0 + x];
            ImageProcessing.Dilate2D(sub, h, w, 49152, 6, delegate (int a, int b)
            {
                int i = a * w + b;
                if ((sub[i] & 0x31) != 0) sub[i] |= 32768;
                float normX = topomap.Coordinate(rc.Z0 + a), normZ = topomap.Coordinate(rc.X0 + b);
                if (heightmap.GetSlope(normX, normZ) > 40f) sub[i] |= 2;
            });
            for (int z = 0; z < h; z++) for (int x = 0; x < w; x++) map[(rc.Z0 + z) * res + rc.X0 + x] = sub[z * w + x];
        }
    }
}
