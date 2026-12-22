using System;
using System.Collections.Generic;
using System.IO;

namespace RustBuild;

// Reader + line-of-sight test for the server's network occlusion grid ("<map>_occlusion_3.dat" next to the map in the
// server folder; ServerOcclusion.cs in the server code). The server only sends a player to another player when this test
// says they can see each other (and they are 25+ cells apart). Plain C#, no Godot types: positions are Unity world space.
//
// File (BinaryWriter, little endian): int chunkCount; bool includeRocks; then per 16 m chunk (index z*cx*cy + y*cx + x):
// int bitCount (0 = chunk was never narrow-phase checked, i.e. no terrain in or above it, all open; else 512) and
// (bitCount+7)/8 bytes: one bit per 2 m sub-cell, bit (sz*64 + sy*8 + sx), set = blocked (both sample points of the cell,
// its centre and 1 m above, are inside the terrain, or with includeRocks inside a rock collider tagged AllowBarricadePlacement).
// The grid covers the map (TerrainMeta.Size) in x/z and world y -100 .. +100 (MaxY 200, 13 chunks, 100 valid sub-cells).
// The file has no map size: cx = ceil(size/16), so the size comes from the open map (or is guessed as cx*16).
public sealed class ServerOcclusionGrid
{
    public const int CacheVersion = 3, MaxY = 200, MinOcclusionDistance = 25;
    public const float ChunkSize = 16f, CellSize = 2f, EyeOffset = 1.5f;
    // ConVar.AntiHack defaults: server_occlusion_blocked_grid_threshold 0, _neighbour_threshold 2, _use_neighbour_thresholds false
    public int BlockedGridThreshold = 0, NeighbourThreshold = 2;
    public bool UseNeighbourThresholds;

    public string Path;
    public float MapSize;                 // TerrainMeta.Size.x used for the offsets
    public bool SizeGuessed;              // no map open / map size did not match: size = chunks * 16
    public bool IncludeRocks;
    public int ChunkCountX, ChunkCountY, ChunkCountZ, SubX, SubY, SubZ;
    public float AxisX, AxisY, AxisZ;
    public int ChunksWithData;            // chunks that carry a bit array
    public long BlockedCells;             // set bits
    public long FileBytes;
    readonly ulong[][] _bits;             // per chunk: 8 words (512 bits) or null

    ServerOcclusionGrid(int count) { _bits = new ulong[count][]; }

    public static string FileNameFor(string mapPath) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(mapPath) ?? "", System.IO.Path.GetFileNameWithoutExtension(mapPath) + "_occlusion_" + CacheVersion + ".dat");

    // mapSize <= 0: guess from the chunk count. A mismatching map size throws (the offsets would be wrong).
    public static ServerOcclusionGrid Load(string path, float mapSize)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var br = new BinaryReader(fs);
        if (fs.Length < 5) throw new InvalidDataException("the file is too small to be a server occlusion grid");
        int count = br.ReadInt32();
        byte rocks = br.ReadByte();
        int cy = (int)Math.Ceiling(MaxY / ChunkSize);
        if (count <= 0 || count % cy != 0 || rocks > 1) throw new InvalidDataException($"not a server occlusion grid (version {CacheVersion}): header says {count} chunks");
        int side = (int)Math.Round(Math.Sqrt(count / cy));
        if (side * side * cy != count) throw new InvalidDataException($"not a square server occlusion grid ({count} chunks); Rust Build reads the version {CacheVersion} format");
        bool guessed = false;
        if (mapSize <= 0) { mapSize = side * ChunkSize; guessed = true; }
        else if (Math.Max((int)Math.Ceiling(mapSize / ChunkSize), 1) != side)
            throw new InvalidDataException($"this occlusion file is for a map of about {side * ChunkSize:0} m ({side} × {side} chunks), the open map is {mapSize:0} m");
        var g = new ServerOcclusionGrid(count) { Path = path, MapSize = mapSize, SizeGuessed = guessed, IncludeRocks = rocks != 0, FileBytes = fs.Length };
        g.Setup(mapSize);
        if (g.ChunkCountX * g.ChunkCountY * g.ChunkCountZ != count) throw new InvalidDataException("chunk count does not match the map size");
        var buf = new byte[64];
        for (int i = 0; i < count; i++)
        {
            if (fs.Position + 4 > fs.Length) throw new InvalidDataException($"the file ends early (chunk {i} of {count}); the server rebuilds such files");
            int n = br.ReadInt32();
            if (n == 0) continue;
            if (n != 512) throw new InvalidDataException($"chunk {i} has {n} cells, expected 512 (8×8×8) — not a version {CacheVersion} occlusion grid");
            if (br.Read(buf, 0, 64) != 64) throw new InvalidDataException($"the file ends early inside chunk {i}");
            var w = new ulong[8];
            for (int k = 0; k < 8; k++) { w[k] = BitConverter.ToUInt64(buf, k * 8); g.BlockedCells += System.Numerics.BitOperations.PopCount(w[k]); }
            g._bits[i] = w;
            g.ChunksWithData++;
        }
        if (fs.Position != fs.Length) throw new InvalidDataException($"{fs.Length - fs.Position} unexpected bytes after the last chunk");
        return g;
    }

    void Setup(float size)
    {
        ChunkCountX = Math.Max((int)Math.Ceiling(size / ChunkSize), 1);
        ChunkCountY = Math.Max((int)Math.Ceiling(MaxY / ChunkSize), 1);
        ChunkCountZ = ChunkCountX;
        SubX = Math.Max((int)Math.Ceiling(size / CellSize), 1);
        SubY = Math.Max((int)Math.Ceiling(MaxY / CellSize), 1);
        SubZ = SubX;
        AxisX = size / 2f; AxisY = MaxY / 2; AxisZ = size / 2f;
    }

    // ---- server indexing (Mathf.RoundToInt = Math.Round, ties to even, on the float value)
    static int RoundToInt(float f) => (int)Math.Round(f);
    public static int SubOffset(float axis) => RoundToInt(axis / 2f / CellSize);
    public bool IsValidSub(int x, int y, int z) => x >= 0 && y >= 0 && z >= 0 && x < SubX && y < SubY && z < SubZ;
    // ServerOcclusion.GetSubGrid: outside the grid → (0,0,0) (= "default", which the server treats as "not in the grid").
    public (int x, int y, int z) SubCellOf(float ux, float uy, float uz)
    {
        int x = RoundToInt(ux / 2f + AxisX / 2f), y = RoundToInt(uy / 2f + AxisY / 2f), z = RoundToInt(uz / 2f + AxisZ / 2f);
        return IsValidSub(x, y, z) ? (x, y, z) : (0, 0, 0);
    }
    public bool InGrid(float ux, float uy, float uz) => SubCellOf(ux, uy, uz) != (0, 0, 0);
    // SubGrid.GetCenterPoint (Unity space)
    public (float x, float y, float z) CellCenter(int x, int y, int z) =>
        ((x - SubOffset(MapSize)) * CellSize, (y - SubOffset(MaxY)) * CellSize, (z - SubOffset(MapSize)) * CellSize);

    // GridDefinition.IsBlocked (the job version: chunk index z*cx*cy + y*cz + x — identical to the managed one on square maps)
    public bool IsBlocked(int x, int y, int z)
    {
        int cx = Math.DivRem(x, 8, out int rx), cyy = Math.DivRem(y, 8, out int ry), cz = Math.DivRem(z, 8, out int rz);
        if (cx < 0 || cyy < 0 || cz < 0 || cx >= ChunkCountX || cyy >= ChunkCountY || cz >= ChunkCountZ) return false;
        var w = _bits[cz * ChunkCountX * ChunkCountY + cyy * ChunkCountZ + cx];
        if (w == null) return false;
        int pos = rz * 64 + ry * 8 + rx;
        if (pos < 0) return false;
        return (w[pos >> 6] & (1UL << (pos & 63))) != 0;
    }
    public bool ChunkHasData(int cx, int cy, int cz) => cx >= 0 && cy >= 0 && cz >= 0 && cx < ChunkCountX && cy < ChunkCountY && cz < ChunkCountZ && _bits[cz * ChunkCountX * ChunkCountY + cy * ChunkCountX + cx] != null;

    bool AreBlocked((int, int, int) a, (int, int, int) b, (int, int, int) c) =>
        (IsValidSub(a.Item1, a.Item2, a.Item3) && IsBlocked(a.Item1, a.Item2, a.Item3)) ||
        (IsValidSub(b.Item1, b.Item2, b.Item3) && IsBlocked(b.Item1, b.Item2, b.Item3)) ||
        (IsValidSub(c.Item1, c.Item2, c.Item3) && IsBlocked(c.Item1, c.Item2, c.Item3));

    bool NeighbourBlockedOneAxis(int x, int y, int z, int xd, int yd, int zd)
    {
        if (xd != 0)
            return AreBlocked((x - xd, y, z + 1), (x, y, z + 1), (x + xd, y, z + 1)) && AreBlocked((x - xd, y, z - 1), (x, y, z - 1), (x + xd, y, z - 1))
                && AreBlocked((x - xd, y + 1, z), (x, y + 1, z), (x + xd, y + 1, z)) && AreBlocked((x - xd, y - 1, z), (x, y - 1, z), (x + xd, y - 1, z));
        if (yd != 0)
            return AreBlocked((x - 1, y - yd, z), (x - 1, y, z), (x - 1, y + yd, z)) && AreBlocked((x + 1, y - yd, z), (x + 1, y, z), (x + 1, y + yd, z))
                && AreBlocked((x, y - yd, z - 1), (x, y, z - 1), (x, y + yd, z - 1)) && AreBlocked((x, y - yd, z + 1), (x, y, z + 1), (x, y + yd, z + 1));
        return AreBlocked((x - 1, y, z - zd), (x - 1, y, z), (x - 1, y, z + zd)) && AreBlocked((x + 1, y, z - zd), (x + 1, y, z), (x + 1, y, z + zd))
            && AreBlocked((x, y - 1, z - zd), (x, y - 1, z), (x, y - 1, z + zd)) && AreBlocked((x, y + 1, z - zd), (x, y + 1, z), (x, y + 1, z + zd));
    }

    bool NeighbourBlockedTwoAxis(int x, int y, int z, int xd, int yd, int zd)
    {
        if (xd != 0 && zd != 0)
            return AreBlocked((x - xd, y, z), (x - xd, y, z + zd), (x, y, z + zd)) && AreBlocked((x - xd, y + 1, z - zd), (x, y + 1, z), (x + xd, y + 1, z + zd))
                && AreBlocked((x, y, z - zd), (x + xd, y, z - zd), (x + xd, y, z)) && AreBlocked((x - xd, y - 1, z - zd), (x, y - 1, z), (x + xd, y - 1, z + zd));
        if (xd != 0 && yd != 0)
            return AreBlocked((x - xd, y, z), (x - xd, y + yd, z), (x, y + yd, z)) && AreBlocked((x - xd, y - yd, z + 1), (x, y, z + 1), (x + xd, y + yd, z + 1))
                && AreBlocked((x, y - yd, z), (x + xd, y - yd, z), (x + xd, y, z)) && AreBlocked((x - xd, y - yd, z - 1), (x, y, z - 1), (x + xd, y + yd, z - 1));
        return AreBlocked((x, y, z - zd), (x, y + yd, z - zd), (x, y + yd, z)) && AreBlocked((x + 1, y - yd, z - zd), (x + 1, y, z), (x + 1, y + yd, z - zd))
            && AreBlocked((x, y - yd, z), (x, y - yd, z + zd), (x, y, z + zd)) && AreBlocked((x - 1, y - yd, z - zd), (x - 1, y, z), (x - 1, y + yd, z - zd));
    }

    bool NeighbourBlockedThreeAxis(int x, int y, int z, int xd, int yd, int zd) =>
        AreBlocked((x - xd, y, z), (x - xd, y, z + zd), (x, y, z + zd)) && AreBlocked((x, y, z - zd), (x + xd, y, z - zd), (x + xd, y, z))
        && AreBlocked((x - xd, y, z - zd), (x - xd, y + yd, z - zd), (x, y + yd, z)) && AreBlocked((x, y - yd, z), (x + xd, y - yd, z + zd), (x + xd, y, z + zd));

    // Algorithm.AddNeighbours: true = a blocked cell can still be seen past (a thin wall / corner)
    bool AddNeighbours(int x, int y, int z, int nx, int ny, int nz)
    {
        int axes = (nx != 0 ? 1 : 0) + (ny != 0 ? 1 : 0) + (nz != 0 ? 1 : 0);
        return axes switch
        {
            1 => !NeighbourBlockedOneAxis(x, y, z, -nx, -ny, -nz),
            2 => !NeighbourBlockedTwoAxis(x, y, z, -nx, -ny, -nz),
            3 => !NeighbourBlockedThreeAxis(x, y, z, -nx, -ny, -nz),
            _ => true,
        };
    }

    // Cell states reported by Trace when a list is given (server's DebugPath colours): 0 open (green), 1 blocked but seen past
    // (yellow), 2 blocking (red).
    // blockedThreshold < 0 = BlockedGridThreshold (the server's); int.MaxValue walks the whole line. Read-only: safe from any thread.
    public bool Trace((int x, int y, int z) from, (int x, int y, int z) to, List<(int x, int y, int z, byte state)> cells = null, int blockedThreshold = -1)
    {
        int blocked = 0, neighboursChecked = 0, threshold = blockedThreshold < 0 ? BlockedGridThreshold : blockedThreshold;
        int x = from.x, y = from.y, z = from.z;
        int dx = to.x - from.x, dy = to.y - from.y, dz = to.z - from.z;
        int ax = Math.Abs(dx), ay = Math.Abs(dy), az = Math.Abs(dz);
        int ax2 = ax << 1, ay2 = ay << 1, az2 = az << 1;
        int sx = dx >= 0 ? 1 : -1, sy = dy >= 0 ? 1 : -1, sz = dz >= 0 ? 1 : -1;
        int nx = -sx, ny = -sy, nz = -sz;
        bool Step(int cx, int cy, int cz)
        {
            bool pass;
            byte st = 0;
            if (!IsBlocked(cx, cy, cz)) pass = true;
            else if (!UseNeighbourThresholds || ++neighboursChecked <= NeighbourThreshold) { pass = AddNeighbours(cx, cy, cz, nx, ny, nz); st = (byte)(pass ? 1 : 2); }
            else { pass = false; st = 2; }
            cells?.Add((cx, cy, cz, st));
            return !pass && ++blocked > threshold;
        }
        if (ax >= ay && ax >= az)
        {
            int e1 = ay2 - ax, e2 = az2 - ax;
            for (int i = 0; i < ax; i++)
            {
                if (Step(x, y, z)) return true;
                if (e1 > 0) { y += sy; e1 -= ax2; }
                if (e2 > 0) { z += sz; e2 -= ax2; }
                e1 += ay2; e2 += az2; x += sx;
            }
        }
        else if (ay >= ax && ay >= az)
        {
            int e1 = ax2 - ay, e2 = az2 - ay;
            for (int i = 0; i < ay; i++)
            {
                if (Step(x, y, z)) return true;
                if (e1 > 0) { x += sx; e1 -= ay2; }
                if (e2 > 0) { z += sz; e2 -= ay2; }
                e1 += ax2; e2 += az2; y += sy;
            }
        }
        else
        {
            int e1 = ay2 - az, e2 = ax2 - az;
            for (int i = 0; i < az; i++)
            {
                if (Step(x, y, z)) return true;
                if (e1 > 0) { y += sy; e1 -= az2; }
                if (e2 > 0) { x += sx; e2 -= az2; }
                e1 += ay2; e2 += ax2; z += sz;
            }
        }
        return false;
    }

    public enum Why { Visible, Blocked, OutsideGrid, TooClose }

    // BasePlayer.OcclusionLineOfSight between two players' eye points (Unity space; a player's eye = transform.position + 1.5 m).
    public bool VisibleEyes(float ax, float ay, float az, float bx, float by, float bz, out Why why, List<(int x, int y, int z, byte state)> cells = null)
    {
        var a = SubCellOf(ax, ay, az); var b = SubCellOf(bx, by, bz);
        if (Math.Abs(a.x - b.x) + Math.Abs(a.y - b.y) + Math.Abs(a.z - b.z) < MinOcclusionDistance) { why = Why.TooClose; return true; }
        if (a == (0, 0, 0) || b == (0, 0, 0)) { why = Why.OutsideGrid; return true; }
        bool blocked = Trace(a, b, cells);
        why = blocked ? Why.Blocked : Why.Visible;
        return !blocked;
    }
}
