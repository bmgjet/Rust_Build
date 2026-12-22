using System;
using System.Collections.Generic;
using System.IO;

namespace RustBuild;

// Reader for the server's AI nav mesh file ("<save name>.navmesh" next to the .sav in the server folder: SaveRestore saves it
// with Path.ChangeExtension(save, ".navmesh"); RustNavigation / RustNavmesh in the server code, written by RustNative's
// SaveNavMesh / AppendNavMeshDelta). Plain C#, no Godot types; positions are Unity world space.
//
// File "RNAV" version 2 (little endian), worked out from the server code and RustNative's own writer:
//   header (104 bytes): u32 magic 'RNAV', i32 version 2, i32 flags (1 = tile payloads LZ4 block compressed), i32 tileCount,
//     NavMeshBuildParams (44 bytes), Vector3 bmin, Vector3 bmax, i32 blobSize, u32 checksum (FNV-1a 32 of the 104 header
//     bytes with this field zeroed), 12 reserved bytes;
//   managed blob (blobSize): ManagedNavPayload (version 6: build params, hi-res build params, bounds, tile grid, pending tile
//     count) + pending tile coords (tiles queued for a rebuild when the server saved);
//   tileCount records: i32 tx, ty, rawSize, linkOffset, linkBytes, storedSize, flags (1 = the Detour link array was left
//     out: linkBytes zero bytes go back in at linkOffset; 2 = removal, only in segments) + storedSize payload bytes;
//   then any number of delta segments (rustnav.savedelta): u32 'RSEG', i32 version 2, i32 blobSize, i32 flags, i64 segment
//     length, u32 checksum (FNV-1a of the segment with this field zeroed), u32 reserved, blob, records — later records replace
//     or remove earlier tiles. A torn last segment is ignored like the server does.
// Each tile payload is a standard Detour tile (magic 'DNAV', version 7, 64-bit poly refs, 6 verts per poly).
public sealed class ServerNavMesh
{
    public const uint Magic = (uint)'R' << 24 | 'N' << 16 | 'A' << 8 | 'V';   // stored as bytes 56 41 4E 52
    public const uint SegMagic = (uint)'R' << 24 | 'S' << 16 | 'E' << 8 | 'G';
    public const int FileVersion = 2, PayloadVersion = 6, DetourVersion = 7, MaxVertsPerPoly = 6;
    public const uint DetourMagic = 'D' << 24 | 'N' << 16 | 'A' << 8 | 'V';
    public const int HeaderSize = 104, RecordSize = 28, SegHeaderSize = 32, PayloadSize = 128, BuildParamsSize = 44;
    // RecastWrapper constants
    public const byte AreaOrdinary = 0, AreaDoor = 3, AreaDoorLeaf = 6;
    public const ushort FlagWalk = 1, FlagDoor = 4, FlagNpcDoor = 32;

    public struct BuildParams
    {
        public float CellSize, CellHeight, AgentHeight, AgentRadius, AgentMaxClimb, AgentMaxSlope, TileSize;
        public uint PartitionType; public int MaxNodes; public float MinRegionSizeMeters;
        public bool FilterLowHangingObstacles, FilterLedgeSpans, FilterWalkableLowHeightSpans, BuildDetailMesh;
        public float TileWorldSize => TileSize * CellSize;
        public override string ToString() => $"cell {CellSize:0.###} × {CellHeight:0.###} m, tile {TileSize:0} cells ({TileWorldSize:0.#} m), agent r {AgentRadius:0.##} h {AgentHeight:0.##} climb {AgentMaxClimb:0.##} slope {AgentMaxSlope:0.#}°";
    }

    public sealed class Tile
    {
        public int X, Y, Layer, MaxLinkCount, BvNodeCount, OffMeshConCount;
        public float BMinX, BMinY, BMinZ, BMaxX, BMaxY, BMaxZ, WalkableHeight, WalkableRadius, WalkableClimb;
        public float[] Verts;            // vertCount * 3
        public ushort[] PolyVerts;       // polyCount * 6
        public ushort[] PolyNeis;        // polyCount * 6 (0 = border, 0x8000 = portal to another tile, else 1-based poly index)
        public ushort[] PolyFlags;
        public byte[] PolyVertCount, PolyArea, PolyType;   // type 1 = off-mesh connection
        public uint[] DetailVertBase, DetailTriBase;
        public byte[] DetailVertCount, DetailTriCount;
        public float[] DetailVerts;
        public byte[] DetailTris;        // 4 per tri (3 indices + edge flags)
        public float[] OffMeshPos;       // per connection: start xyz, end xyz
        public float[] OffMeshRad;
        public int PolyCount => PolyFlags.Length;
        public int RawSize, StoredSize;
        public bool LinksDropped;

        // Triangles of poly i on the detail surface (falls back to a fan of the poly when the tile has no detail mesh).
        public void PolyTriangles(int i, List<(float, float, float)> outV)
        {
            int nv = PolyVertCount[i];
            (float, float, float) V(int k)
            {
                if (k < nv) { int vi = PolyVerts[i * 6 + k]; return (Verts[vi * 3], Verts[vi * 3 + 1], Verts[vi * 3 + 2]); }
                int d = (int)(DetailVertBase[i] + (k - nv)); return (DetailVerts[d * 3], DetailVerts[d * 3 + 1], DetailVerts[d * 3 + 2]);
            }
            if (DetailTriCount != null && i < DetailTriCount.Length && DetailTriCount[i] > 0)
            {
                for (int t = 0; t < DetailTriCount[i]; t++)
                {
                    int b = (int)(DetailTriBase[i] + t) * 4;
                    outV.Add(V(DetailTris[b])); outV.Add(V(DetailTris[b + 1])); outV.Add(V(DetailTris[b + 2]));
                }
                return;
            }
            for (int k = 2; k < nv; k++) { outV.Add(V(0)); outV.Add(V(k - 1)); outV.Add(V(k)); }
        }
    }

    public string Path;
    public long FileBytes;
    public int Version, Flags;
    public bool Compressed => (Flags & 1) != 0;
    public BuildParams Params, ParamsHiRes;
    public float BMinX, BMinY, BMinZ, BMaxX, BMaxY, BMaxZ;
    public int PayloadVer, TilesX, TilesY;
    public List<(int x, int y)> PendingTiles = new();
    public float BoundsCX, BoundsCY, BoundsCZ, BoundsEX, BoundsEY, BoundsEZ;
    public readonly Dictionary<(int x, int y, int layer), Tile> Tiles = new();
    public int Segments, SegmentsIgnored, RemovedBySegments;
    public List<string> Warnings = new();
    public long Polys, DetailTris, OffMeshCons;

    public static uint Fnv1a(ReadOnlySpan<byte> b)
    {
        uint h = 0x811c9dc5;
        foreach (var x in b) h = (h ^ x) * 0x01000193;
        return h;
    }

    public static ServerNavMesh Load(string path)
    {
        var data = File.ReadAllBytes(path);
        var nm = Parse(data);
        nm.Path = path;
        return nm;
    }

    static int I32(byte[] d, int o) => BitConverter.ToInt32(d, o);
    static uint U32(byte[] d, int o) => BitConverter.ToUInt32(d, o);
    static float F32(byte[] d, int o) => BitConverter.ToSingle(d, o);

    static BuildParams ReadParams(byte[] d, int o) => new()
    {
        CellSize = F32(d, o), CellHeight = F32(d, o + 4), AgentHeight = F32(d, o + 8), AgentRadius = F32(d, o + 12), AgentMaxClimb = F32(d, o + 16),
        AgentMaxSlope = F32(d, o + 20), TileSize = F32(d, o + 24), PartitionType = U32(d, o + 28), MaxNodes = I32(d, o + 32), MinRegionSizeMeters = F32(d, o + 36),
        FilterLowHangingObstacles = d[o + 40] != 0, FilterLedgeSpans = d[o + 41] != 0, FilterWalkableLowHeightSpans = d[o + 42] != 0, BuildDetailMesh = d[o + 43] != 0,
    };

    public static ServerNavMesh Parse(byte[] d)
    {
        if (d.Length < HeaderSize) throw new InvalidDataException("the file is too small to be a server nav mesh");
        uint magic = U32(d, 0);
        if (magic != Magic) throw new InvalidDataException($"not a server nav mesh file (magic {magic:X8}, expected 'RNAV')");
        var nm = new ServerNavMesh { FileBytes = d.Length, Version = I32(d, 4), Flags = I32(d, 8) };
        if (nm.Version != FileVersion) throw new InvalidDataException($"nav mesh file version {nm.Version}; Rust Build reads version {FileVersion} (made by the current server)");
        var hdr = (byte[])d[..HeaderSize].Clone();
        uint ck = U32(d, 88);
        hdr[88] = hdr[89] = hdr[90] = hdr[91] = 0;
        if (Fnv1a(hdr) != ck) throw new InvalidDataException("the nav mesh header checksum does not match (damaged file)");
        if ((nm.Flags & ~1) != 0) throw new InvalidDataException($"unknown nav mesh flags 0x{nm.Flags:X}");
        int tileCount = I32(d, 12), blobSize = I32(d, 84);
        if (tileCount < 0 || blobSize < 0 || HeaderSize + (long)blobSize > d.Length) throw new InvalidDataException($"invalid header counts (tiles {tileCount}, blob {blobSize})");
        nm.Params = ReadParams(d, 16);
        nm.BMinX = F32(d, 60); nm.BMinY = F32(d, 64); nm.BMinZ = F32(d, 68); nm.BMaxX = F32(d, 72); nm.BMaxY = F32(d, 76); nm.BMaxZ = F32(d, 80);
        if (!(nm.Params.CellSize > 0) || !(nm.Params.CellHeight > 0) || !(nm.Params.TileSize > 0))
            throw new InvalidDataException($"invalid build params (cell {nm.Params.CellSize} × {nm.Params.CellHeight}, tile {nm.Params.TileSize})");
        nm.ReadBlob(d, HeaderSize, blobSize);
        int o = HeaderSize + blobSize;
        var tiles = new Dictionary<(int, int), (int off, int[] rec)>();
        for (int i = 0; i < tileCount; i++)
        {
            if (o + RecordSize > d.Length) throw new InvalidDataException($"unexpected end of data reading tile record {i}");
            var rec = ReadRecord(d, o, nm.Compressed, false, i);
            tiles[(rec[0], rec[1])] = (o + RecordSize, rec);
            o += RecordSize + rec[5];
        }
        // delta segments
        while (o < d.Length)
        {
            if (d.Length - o < SegHeaderSize) { nm.Warnings.Add($"{d.Length - o} trailing bytes too short for a segment header, ignored"); nm.SegmentsIgnored++; break; }
            long segLen = BitConverter.ToInt64(d, o + 16);
            bool ok = U32(d, o) == SegMagic && I32(d, o + 4) == FileVersion && segLen >= SegHeaderSize && o + segLen <= d.Length;
            if (ok)
            {
                var seg = (byte[])d[o..(int)(o + segLen)].Clone();
                uint sck = U32(seg, 24); seg[24] = seg[25] = seg[26] = seg[27] = 0;
                if (Fnv1a(seg) != sck)
                {
                    if (o + segLen < d.Length) throw new InvalidDataException("a delta segment failed its checksum with more data after it (damaged file)");
                    nm.Warnings.Add("the last delta segment failed its checksum, it is ignored"); nm.SegmentsIgnored++; break;
                }
            }
            if (!ok) { nm.Warnings.Add("incomplete or invalid trailing segment, it and anything after it are ignored"); nm.SegmentsIgnored++; break; }
            int sBlob = I32(d, o + 8), sFlags = I32(d, o + 12);
            if ((sFlags & ~1) != 0) throw new InvalidDataException($"a delta segment carries unknown flags 0x{sFlags:X}");
            if ((sFlags & 1) != (nm.Flags & 1)) throw new InvalidDataException("a delta segment uses a different compression mode than the file");
            int bodyEnd = (int)(o + segLen), p = o + SegHeaderSize;
            if (sBlob < 0 || p + sBlob > bodyEnd) throw new InvalidDataException("a delta segment's managed blob overruns its body");
            nm.ReadBlob(d, p, sBlob);
            p += sBlob;
            int ri = 0;
            while (p < bodyEnd)
            {
                if (p + RecordSize > bodyEnd) throw new InvalidDataException("a delta segment's records do not fill it");
                var rec = ReadRecord(d, p, nm.Compressed, true, ri++);
                if (p + RecordSize + rec[5] > bodyEnd) throw new InvalidDataException("a delta segment's records do not fill it");
                if ((rec[6] & 2) != 0) { if (tiles.Remove((rec[0], rec[1]))) nm.RemovedBySegments++; }
                else tiles[(rec[0], rec[1])] = (p + RecordSize, rec);
                p += RecordSize + rec[5];
            }
            nm.Segments++;
            o = bodyEnd;
        }
        foreach (var (key, (off, rec)) in tiles)
        {
            var raw = Expand(d, off, rec, nm.Compressed);
            var t = ParseTile(raw, rec[0], rec[1]);
            t.RawSize = rec[2]; t.StoredSize = rec[5]; t.LinksDropped = (rec[6] & 1) != 0;
            nm.Tiles[(t.X, t.Y, t.Layer)] = t;
            nm.Polys += t.PolyCount; nm.OffMeshCons += t.OffMeshConCount;
            if (t.DetailTriCount != null) foreach (var c in t.DetailTriCount) nm.DetailTris += c;
        }
        return nm;
    }

    void ReadBlob(byte[] d, int o, int size)
    {
        if (size < PayloadSize) { Warnings.Add($"managed payload is {size} bytes (expected {PayloadSize}+)"); return; }
        PayloadVer = I32(d, o);
        if (PayloadVer != PayloadVersion) { Warnings.Add($"managed payload version {PayloadVer} (this reader knows {PayloadVersion}): build params / tile grid not read"); return; }
        Params = ReadParams(d, o + 4);
        ParamsHiRes = ReadParams(d, o + 48);
        BoundsCX = F32(d, o + 92); BoundsCY = F32(d, o + 96); BoundsCZ = F32(d, o + 100); BoundsEX = F32(d, o + 104); BoundsEY = F32(d, o + 108); BoundsEZ = F32(d, o + 112);
        TilesX = I32(d, o + 116); TilesY = I32(d, o + 120);
        int pending = I32(d, o + 124);
        PendingTiles.Clear();
        if (pending < 0 || size != PayloadSize + pending * 8) { Warnings.Add($"managed payload size {size} does not match {pending} pending tiles"); return; }
        for (int i = 0; i < pending; i++) PendingTiles.Add((I32(d, o + PayloadSize + i * 8), I32(d, o + PayloadSize + i * 8 + 4)));
    }

    // rec: tx, ty, rawSize, linkOffset, linkBytes, storedSize, flags
    static int[] ReadRecord(byte[] d, int o, bool compressed, bool allowRemoval, int index)
    {
        var r = new int[7];
        for (int k = 0; k < 7; k++) r[k] = I32(d, o + k * 4);
        int allowed = allowRemoval ? 3 : 1;
        if ((r[6] & ~allowed) != 0) throw new InvalidDataException($"invalid tile record {index} ({r[0]},{r[1]})");
        if ((r[6] & 2) != 0)
        {
            if (r[2] != 0 || r[5] != 0) throw new InvalidDataException($"removal record {index} ({r[0]},{r[1]}) carries a payload");
            return r;
        }
        int raw = r[2], lo = r[3], lb = r[4], stored = r[5];
        int expect = (r[6] & 1) != 0 ? raw - lb : raw;
        if (raw < 100 || lo < 0 || lb < 0 || lo > raw || lb > raw - lo || expect <= 0 || stored <= 0 || (!compressed && stored != expect) || o + RecordSize + (long)stored > d.Length)
            throw new InvalidDataException($"invalid tile record {index} ({r[0]},{r[1]})");
        return r;
    }

    static byte[] Expand(byte[] d, int off, int[] r, bool compressed)
    {
        int raw = r[2], lo = r[3], lb = r[4], stored = r[5];
        bool dropped = (r[6] & 1) != 0;
        int expect = dropped ? raw - lb : raw;
        byte[] body;
        if (!compressed) body = d[off..(off + stored)];
        else
        {
            body = new byte[expect];
            int n = Lz4Decode(d, off, stored, body);
            if (n != expect)
            {
                if (stored == expect) body = d[off..(off + stored)];   // incompressible payload kept as is
                else throw new InvalidDataException($"tile ({r[0]},{r[1]}) payload failed to decompress ({n} of {expect} bytes)");
            }
        }
        if (!dropped) return body;
        var full = new byte[raw];
        Buffer.BlockCopy(body, 0, full, 0, lo);
        Buffer.BlockCopy(body, lo, full, lo + lb, expect - lo);
        return full;
    }

    // LZ4 block format decoder; returns the number of bytes written or -1 on malformed input.
    public static int Lz4Decode(byte[] src, int off, int len, byte[] dst)
    {
        int ip = off, end = off + len, op = 0;
        while (ip < end)
        {
            int token = src[ip++];
            int lit = token >> 4;
            if (lit == 15) { int b; do { if (ip >= end) return -1; b = src[ip++]; lit += b; } while (b == 255); }
            if (ip + lit > end || op + lit > dst.Length) return -1;
            Buffer.BlockCopy(src, ip, dst, op, lit); ip += lit; op += lit;
            if (ip >= end) break;   // last sequence has literals only
            if (ip + 2 > end) return -1;
            int offset = src[ip] | src[ip + 1] << 8; ip += 2;
            if (offset == 0 || offset > op) return -1;
            int ml = token & 15;
            if (ml == 15) { int b; do { if (ip >= end) return -1; b = src[ip++]; ml += b; } while (b == 255); }
            ml += 4;
            if (op + ml > dst.Length) return -1;
            int m = op - offset;
            for (int k = 0; k < ml; k++) dst[op++] = dst[m + k];
        }
        return op;
    }

    static int Align4(int x) => (x + 3) & ~3;

    public static Tile ParseTile(byte[] b, int tx, int ty)
    {
        if (b.Length < 100) throw new InvalidDataException($"tile ({tx},{ty}) is too small");
        uint magic = U32(b, 0); int ver = I32(b, 4);
        if (magic != DetourMagic) throw new InvalidDataException($"tile ({tx},{ty}) is not a Detour tile (magic {magic:X8})");
        if (ver != DetourVersion) throw new InvalidDataException($"tile ({tx},{ty}) is Detour version {ver}; Rust Build reads version {DetourVersion}");
        var t = new Tile { X = I32(b, 8), Y = I32(b, 12), Layer = I32(b, 16) };
        int polyCount = I32(b, 24), vertCount = I32(b, 28);
        t.MaxLinkCount = I32(b, 32);
        int dmCount = I32(b, 36), dvCount = I32(b, 40), dtCount = I32(b, 44);
        t.BvNodeCount = I32(b, 48); t.OffMeshConCount = I32(b, 52);
        t.WalkableHeight = F32(b, 60); t.WalkableRadius = F32(b, 64); t.WalkableClimb = F32(b, 68);
        t.BMinX = F32(b, 72); t.BMinY = F32(b, 76); t.BMinZ = F32(b, 80); t.BMaxX = F32(b, 84); t.BMaxY = F32(b, 88); t.BMaxZ = F32(b, 92);
        int headerSize = Align4(100), vertsSize = Align4(12 * vertCount), polysSize = Align4(32 * polyCount), linksSize = Align4(16 * t.MaxLinkCount),
            dmSize = Align4(12 * dmCount), dvSize = Align4(12 * dvCount), dtSize = Align4(4 * dtCount), bvSize = Align4(16 * t.BvNodeCount), omSize = Align4(36 * t.OffMeshConCount);
        long total = (long)headerSize + vertsSize + polysSize + linksSize + dmSize + dvSize + dtSize + bvSize + omSize;
        if (polyCount < 0 || vertCount < 0 || dmCount < 0 || dvCount < 0 || dtCount < 0 || total != b.Length)
            throw new InvalidDataException($"tile ({tx},{ty}) sizes do not add up ({total} vs {b.Length} bytes)");
        int o = headerSize;
        t.Verts = new float[vertCount * 3];
        Buffer.BlockCopy(b, o, t.Verts, 0, vertCount * 12); o += vertsSize;
        t.PolyVerts = new ushort[polyCount * 6]; t.PolyNeis = new ushort[polyCount * 6]; t.PolyFlags = new ushort[polyCount];
        t.PolyVertCount = new byte[polyCount]; t.PolyArea = new byte[polyCount]; t.PolyType = new byte[polyCount];
        for (int i = 0; i < polyCount; i++)
        {
            int p = o + i * 32;
            Buffer.BlockCopy(b, p + 4, t.PolyVerts, i * 12, 12);
            Buffer.BlockCopy(b, p + 16, t.PolyNeis, i * 12, 12);
            t.PolyFlags[i] = BitConverter.ToUInt16(b, p + 28);
            t.PolyVertCount[i] = b[p + 30];
            t.PolyArea[i] = (byte)(b[p + 31] & 0x3f);
            t.PolyType[i] = (byte)(b[p + 31] >> 6);
            if (t.PolyVertCount[i] > MaxVertsPerPoly) throw new InvalidDataException($"tile ({tx},{ty}) poly {i} has {t.PolyVertCount[i]} vertices");
            for (int k = 0; k < t.PolyVertCount[i]; k++) if (t.PolyVerts[i * 6 + k] >= vertCount) throw new InvalidDataException($"tile ({tx},{ty}) poly {i} uses vertex {t.PolyVerts[i * 6 + k]} of {vertCount}");
        }
        o += polysSize + linksSize;
        t.DetailVertBase = new uint[dmCount]; t.DetailTriBase = new uint[dmCount]; t.DetailVertCount = new byte[dmCount]; t.DetailTriCount = new byte[dmCount];
        for (int i = 0; i < dmCount; i++)
        {
            int p = o + i * 12;
            t.DetailVertBase[i] = U32(b, p); t.DetailTriBase[i] = U32(b, p + 4); t.DetailVertCount[i] = b[p + 8]; t.DetailTriCount[i] = b[p + 9];
            if (t.DetailVertBase[i] + t.DetailVertCount[i] > dvCount || t.DetailTriBase[i] + t.DetailTriCount[i] > dtCount)
                throw new InvalidDataException($"tile ({tx},{ty}) detail mesh {i} is out of range");
        }
        o += dmSize;
        t.DetailVerts = new float[dvCount * 3];
        Buffer.BlockCopy(b, o, t.DetailVerts, 0, dvCount * 12); o += dvSize;
        t.DetailTris = b[o..(o + dtCount * 4)]; o += dtSize;
        o += bvSize;
        t.OffMeshPos = new float[t.OffMeshConCount * 6]; t.OffMeshRad = new float[t.OffMeshConCount];
        for (int i = 0; i < t.OffMeshConCount; i++)
        {
            Buffer.BlockCopy(b, o + i * 36, t.OffMeshPos, i * 24, 24);
            t.OffMeshRad[i] = F32(b, o + i * 36 + 24);
        }
        return t;
    }

    // Area / flag names for the legend and stats.
    public static string AreaName(byte area) => area switch { AreaOrdinary => "walkable", AreaDoor => "door", AreaDoorLeaf => "door leaf", _ => "area " + area };
}
