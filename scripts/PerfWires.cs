using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Powerline wires (PowerWires.cs) per 256 m cell instead of one map-wide mesh. The single mesh (2100 spans of a 6-sided,
// 12-segment tube: 300 k triangles, 900 k unshared vertices on a 3500 map) was never culled and never got simpler: 40 %
// of all primitives in a top view after terrain LOD. Per cell: frustum culling, shared ring vertices (same triangles and
// normals as AddTube), and two LOD index buffers Godot picks below Viewport.MeshLodThreshold — a 3-sided tube over 2
// segments, then over 6 — with their real geometric error as the LOD distance key.
public partial class Main
{
    sealed class WireChunk
    {
        public readonly List<Vector3> V = new(), N = new();
        public readonly List<int> I0 = new(), I1 = new(), I2 = new();
        public float E1, E2;
    }
    const float WireCellSize = 256f;
    bool _wiresChunkOff;   // A/B: the old single mesh

    // One span (WireSag points) as a tube: per segment one ring at each end, like AddTube.
    static void WireSpanAdd(Dictionary<(int, int), WireChunk> chunks, List<Vector3> pts, float r)
    {
        const int sides = 6;
        int segs = pts.Count - 1;
        if (segs < 1) return;
        var mid = (pts[0] + pts[^1]) * 0.5f;
        var key = ((int)Math.Floor(mid.X / WireCellSize), (int)Math.Floor(mid.Z / WireCellSize));
        if (!chunks.TryGetValue(key, out var c)) chunks[key] = c = new WireChunk();
        var baseOf = new int[segs];
        for (int i = 0; i < segs; i++)
        {
            var a = pts[i]; var b = pts[i + 1];
            var d = b - a;
            if (d.LengthSquared() < 1e-8f) { baseOf[i] = -1; continue; }
            d = d.Normalized();
            var u = Mathf.Abs(d.Y) < 0.95f ? d.Cross(Vector3.Up).Normalized() : d.Cross(Vector3.Right).Normalized();
            var v = d.Cross(u);
            baseOf[i] = c.V.Count;
            for (int end = 0; end < 2; end++)
                for (int s = 0; s < sides; s++)
                {
                    float an = Mathf.Tau * s / sides;
                    var n = u * Mathf.Cos(an) + v * Mathf.Sin(an);
                    c.V.Add((end == 0 ? a : b) + n * r); c.N.Add(n);
                }
        }
        // quad strip from the start ring of segment i0 to the end ring of segment i1 over every `step`-th side
        void Strip(List<int> idx, int i0, int i1, int step)
        {
            int A = baseOf[i0], B = baseOf[i1] + sides;
            for (int s = 0; s < sides; s += step)
            {
                int s1 = (s + step) % sides;
                idx.Add(A + s); idx.Add(B + s); idx.Add(B + s1);
                idx.Add(A + s); idx.Add(B + s1); idx.Add(A + s1);
            }
        }
        for (int i = 0; i < segs; i++) if (baseOf[i] >= 0) Strip(c.I0, i, i, 1);
        // coarser levels: groups of k segments as one 3-sided piece (any degenerate segment keeps its group at full detail)
        float sagDepth = (pts[segs / 2] - (pts[0] + pts[^1]) * 0.5f).Length();
        void Level(List<int> idx, int k, ref float err)
        {
            for (int g = 0; g < segs; g += k)
            {
                int e = Math.Min(segs, g + k) - 1;
                bool ok = true;
                for (int i = g; i <= e; i++) ok &= baseOf[i] >= 0;
                if (ok) Strip(idx, g, e, 2);
                else for (int i = g; i <= e; i++) if (baseOf[i] >= 0) Strip(idx, i, i, 1);
            }
            float dt = (float)k / segs;
            err = Math.Max(err, Math.Max(0.5f * r, sagDepth * dt * dt));   // hexagon → triangle; chord of the parabola over k segments
        }
        Level(c.I1, 2, ref c.E1);
        Level(c.I2, 6, ref c.E2);
    }

    // The cells as MeshInstance3Ds under root.
    static int WireChunksAdd(Node3D root, Dictionary<(int, int), WireChunk> chunks, Material mat)
    {
        int n = 0;
        foreach (var (key, c) in chunks)
        {
            if (c.I0.Count == 0) continue;
            var arr = new Godot.Collections.Array();
            arr.Resize((int)Mesh.ArrayType.Max);
            arr[(int)Mesh.ArrayType.Vertex] = c.V.ToArray();
            arr[(int)Mesh.ArrayType.Normal] = c.N.ToArray();
            arr[(int)Mesh.ArrayType.Index] = c.I0.ToArray();
            float e1 = Math.Max(c.E1, 1e-4f), e2 = Math.Max(c.E2, e1 * 1.01f);
            var lods = new Godot.Collections.Dictionary { [e1] = c.I1.ToArray(), [e2] = c.I2.ToArray() };
            var am = new ArrayMesh();
            am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr, null, lods);
            root.AddChild(new MeshInstance3D { Name = $"Wires_{key.Item1}_{key.Item2}", Mesh = am, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            n++;
        }
        return n;
    }

    public string DebugPerfWires(bool chunked)
    {
        _wiresChunkOff = !chunked;
        string r = RebuildPowerWires(true);
        var meshes = _wiresRoot?.GetChildren().OfType<MeshInstance3D>().ToList() ?? new();
        long tris = 0, lodTris = 0;
        foreach (var m in meshes)
            if (m.Mesh is ArrayMesh am && am.GetSurfaceCount() > 0)
            {
                var sd = RenderingServer.MeshGetSurface(am.GetRid(), 0);
                tris += am.SurfaceGetArrayIndexLen(0) is int il && il > 0 ? il / 3 : am.SurfaceGetArrayLen(0) / 3;
                if (sd.TryGetValue("lods", out var lv) && lv.AsGodotArray().Count > 0) lodTris += lv.AsGodotArray().Count;
            }
        return $"{r} meshes={meshes.Count} tris={tris} lodLevels={lodTris}";
    }
}
