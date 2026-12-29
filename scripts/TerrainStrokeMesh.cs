using Godot;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Mesh = Godot.Mesh;

namespace RustBuild;

// The drawn ground while a height brush runs. Every frame of a stroke made new meshes for the chunks under the brush (66,000
// points and 400,000 indices each) and, seven times a second, for the full-resolution ground round the camera (263,000 points,
// 1.6 million indices), however small the brush was. Now the rows of points the brush touched are written into the meshes that
// are there. When the stroke ends the chunks are made anew once, with their distance levels.
public partial class Main
{
    readonly Dictionary<(int, int), Aabb> _chunkPatched = new();   // chunks whose mesh holds patched rows, with their bounds
    static int _smFmtOk;   // 0 not looked at, 1 the vertex buffer is laid out as written here, -1 it is not (chunks are rebuilt)
    public static bool StrokeMeshOff;   // checks: always rebuild

    // A brush changed the heights i0..i1 × j0..j1 (height-map texels).
    void SculptedRect(int i0, int i1, int j0, int j1)
    {
        RecomputeDecimated(i0, i1, j0, j1);
        int sc = Step * Chunk, m = 3 * Step;
        int jmin = Math.Max(0, (j0 - m) / sc), jmax = Math.Min(_chunksX - 1, Math.Max(0, j1 + m) / sc);
        int imin = Math.Max(0, (i0 - m) / sc), imax = Math.Min(_chunksX - 1, Math.Max(0, i1 + m) / sc);
        for (int cz = imin; cz <= imax; cz++)
            for (int cx = jmin; cx <= jmax; cx++)
                if (!_sculpting || !ChunkPatch(cx, cz, i0 / Step - 2, i1 / Step + 3)) RebuildChunk(cx, cz);
    }

    // Where the normals start in the mesh's vertex buffer: positions first (12 bytes each), then normal + tangent (4 + 4 bytes;
    // the engine makes the tangents itself when a mesh has none).
    static bool SmFormat(ArrayMesh am, int n, out int normalAt)
    {
        var f = (RenderingServer.ArrayFormat)(long)am.SurfaceGetFormat(0);
        normalAt = (int)RenderingServer.MeshSurfaceGetFormatOffset(f, n, (int)Mesh.ArrayType.Normal);
        bool ok = am.SurfaceGetArrayLen(0) == n && normalAt == n * 12 && RenderingServer.MeshSurfaceGetFormatVertexStride(f, n) == 12 && RenderingServer.MeshSurfaceGetFormatNormalTangentStride(f, n) == 8;
        if (_smFmtOk != 1) _smFmtOk = ok ? 1 : -1;
        return ok && !StrokeMeshOff;
    }

    static ulong SmNormal(Vector3 n)
    {
        static ulong U(float v) => (ushort)Math.Clamp(v * 65535f, 0f, 65535f);
        var o = n.OctahedronEncode(); var t = new Vector3(n.Z, -n.X, n.Y).Cross(n).Normalized().OctahedronEncode();   // the engine's own stand-in tangent
        return U(o.X) | U(o.Y) << 16 | U(t.X) << 32 | U(Math.Max(t.Y, 1f / 32767f) * 0.5f + 0.5f) << 48;
    }

    // Rows s0..s1 of the height grid into the chunk's mesh. False = make the mesh anew.
    bool ChunkPatch(int cx, int cz, int s0, int s1)
    {
        if (ChunkColours || _chunks[cx, cz]?.Mesh is not ArrayMesh am || am.GetSurfaceCount() != 1) return false;
        int samples = _terrSamples, x0 = cx * Chunk, z0 = cz * Chunk;
        int nx = Math.Min(Chunk, samples - 1 - x0), nz = Math.Min(Chunk, samples - 1 - z0), w = nx + 1, vs = w * (nz + 1);
        if (nx <= 0 || nz <= 0) return true;
        if (!SmFormat(am, vs, out int nAt)) return false;
        int a = Math.Max(0, s0 - z0), b = Math.Min(nz, s1 - z0);
        if (a > b) return true;
        var h = _terrH; float scale = _terrScale, half = _terrHalf, cell = scale * 2;
        var pos = new byte[(b - a + 1) * w * 12]; var nrm = new byte[(b - a + 1) * w * 8]; var lo = new float[b - a + 1]; var hi = new float[b - a + 1];
        Parallel.For(a, b + 1, i =>
        {
            var p = MemoryMarshal.Cast<byte, Vector3>(pos.AsSpan((i - a) * w * 12, w * 12)); var q = MemoryMarshal.Cast<byte, ulong>(nrm.AsSpan((i - a) * w * 8, w * 8));
            int gi = z0 + i, up = Math.Max(0, gi - 2) * samples, dn = Math.Min(samples - 1, gi + 2) * samples; float l = float.MaxValue, g = float.MinValue;
            for (int j = 0; j <= nx; j++)
            {
                int gj = x0 + j; float y = h[gi * samples + gj];
                var n = new Vector3((h[gi * samples + Math.Max(0, gj - 2)] - h[gi * samples + Math.Min(samples - 1, gj + 2)]) / (2 * cell), 1f, (h[up + gj] - h[dn + gj]) / (2 * cell));   // as RebuildChunk
                p[j] = new Vector3(-half + gj * scale, y, -half + gi * scale); q[j] = SmNormal(n.Normalized());
                if (y < l) l = y; if (y > g) g = y;
            }
            lo[i - a] = l; hi[i - a] = g;
        });
        float yl = float.MaxValue, yh = float.MinValue; foreach (float v in lo) yl = Math.Min(yl, v); foreach (float v in hi) yh = Math.Max(yh, v);
        var rid = am.GetRid();
        RenderingServer.MeshSurfaceUpdateVertexRegion(rid, 0, a * w * 12, pos);
        RenderingServer.MeshSurfaceUpdateVertexRegion(rid, 0, nAt + a * w * 8, nrm);
        bool had = _chunkPatched.TryGetValue((cx, cz), out var box); if (!had) box = am.GetAabb();
        var grown = new Aabb(new Vector3(box.Position.X, Math.Min(box.Position.Y, yl), box.Position.Z), new Vector3(box.Size.X, Math.Max(box.End.Y, yh) - Math.Min(box.Position.Y, yl), box.Size.Z));
        if (!had || grown != box) { am.CustomAabb = grown; _chunkPatched[(cx, cz)] = grown; }
        _tlodDirty.Remove((cx, cz)); _tlodArr.Remove((cx, cz));   // its levels are made after the stroke
        TerrLodTouched(cx, cz);
        return true;
    }

    // Every frame (TerrLodTick): a moment after the stroke the patched chunks are made anew, one a frame.
    void ChunkPatchSettle()
    {
        if (_chunkPatched.Count == 0 || _sculpting || Time.GetTicksMsec() - _tlodEditMs < 250) return;
        (int cx, int cz) k = default; foreach (var q in _chunkPatched.Keys) { k = q; break; }
        _chunkPatched.Remove(k);
        if (_chunks == null || k.cx >= _chunks.GetLength(0) || k.cz >= _chunks.GetLength(1)) return;
        ulong t = _tlodEditMs; RebuildChunk(k.cx, k.cz); if (_chunkPatched.Count > 0) _tlodEditMs = t;
    }

    // ---- the full-resolution ground round the camera (TerrainDetail.cs) ----
    byte[] _tdPos, _tdNrm;   // what its mesh holds
    sealed class TdOut { public Godot.Collections.Array Arr; public byte[] Pos, Nrm; public int PosRow, NrmRow; public float Lo, Hi; public bool Patch; }

    // Worker: the patch's points; with `patch`, only the rows that differ from what the mesh holds.
    TdOut TdMake(int i0, int j0, int i1, int j1, bool patch)
    {
        var o = new TdOut { Arr = TdBuild(i0, j0, i1, j1) };
        if (o.Arr == null) return null;
        int w = j1 - j0 + 1, rows = i1 - i0 + 1, vs = w * rows; var v = _tdVerts; var n = _tdNorms;
        if (_tdNoReuse || v == null || v.Length != vs) return o;
        if (_tdPos == null || _tdPos.Length != vs * 12) { _tdPos = new byte[vs * 12]; _tdNrm = new byte[vs * 8]; patch = false; }
        var pd = new bool[rows]; var nd = new bool[rows]; var lo = new float[rows]; var hi = new float[rows];
        Parallel.For(0, rows, r =>
        {
            var src = MemoryMarshal.AsBytes(v.AsSpan(r * w, w)); var dst = _tdPos.AsSpan(r * w * 12, w * 12);
            if (!src.SequenceEqual(dst)) { src.CopyTo(dst); pd[r] = true; }
            var q = MemoryMarshal.Cast<byte, ulong>(_tdNrm.AsSpan(r * w * 8, w * 8)); bool ch = false; float l = float.MaxValue, g = float.MinValue;
            for (int c = 0; c < w; c++)
            {
                ulong e = SmNormal(n[r * w + c]); if (q[c] != e) { q[c] = e; ch = true; }
                float y = v[r * w + c].Y; if (y < l) l = y; if (y > g) g = y;
            }
            nd[r] = ch; lo[r] = l; hi[r] = g;
        });
        o.Lo = float.MaxValue; o.Hi = float.MinValue; foreach (float y in lo) o.Lo = Math.Min(o.Lo, y); foreach (float y in hi) o.Hi = Math.Max(o.Hi, y);
        if (!patch) return o;
        byte[] Cut(bool[] d, byte[] all, int stride, out int first)
        {
            first = Array.IndexOf(d, true); if (first < 0) return null;
            int last = Array.LastIndexOf(d, true); return all.AsSpan(first * w * stride, (last - first + 1) * w * stride).ToArray();
        }
        o.Patch = true; o.Arr = null; o.Pos = Cut(pd, _tdPos, 12, out o.PosRow); o.Nrm = Cut(nd, _tdNrm, 8, out o.NrmRow);
        return o;
    }

    bool TdPatch(TdOut o)
    {
        if (_tdMesh?.Mesh is not ArrayMesh am || am.GetSurfaceCount() != 1) return false;
        int w = _tdTaskJ1 - _tdTaskJ0 + 1, vs = w * (_tdTaskI1 - _tdTaskI0 + 1);
        if (!SmFormat(am, vs, out int nAt)) return false;
        var rid = am.GetRid();
        if (o.Pos != null) RenderingServer.MeshSurfaceUpdateVertexRegion(rid, 0, o.PosRow * w * 12, o.Pos);
        if (o.Nrm != null) RenderingServer.MeshSurfaceUpdateVertexRegion(rid, 0, nAt + o.NrmRow * w * 8, o.Nrm);
        var b = am.GetAabb(); am.CustomAabb = new Aabb(new Vector3(b.Position.X, o.Lo, b.Position.Z), new Vector3(b.Size.X, Math.Max(0.01f, o.Hi - o.Lo), b.Size.Z));
        return true;
    }
}
