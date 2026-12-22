using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Water rendering (replaces the topology-only BuildWaterMeshLegacy in Main.cs):
//  • OCEAN: Ocean|Oceanside|Offshore topology, dilated by OceanBufferM so the coast has no dry gaps where the seabed
//    is below 0 just outside the painted topology (buffer texels only where the terrain there dips below 0). Always
//    at y = 0; the shader fades the surface out where it meets the ground (no z-fighting, no raised water).
//  • INLAND: only Lake/River topology that is real standing water. Swamp topology alone is not water (bandit town /
//    swamps draw their water from the prefab's WaterBody), texels under a prefab WaterBody or a river path mesh are
//    skipped (no double surfaces / moving intersection blobs), ocean texels are skipped and blobs smaller than
//    MinInlandAreaM2 are dropped (stray monument-stamp texels = "random bits of water on the terrain").
//  • Prefab WaterBody renderers (Unity built-in cylinders/cubes scaled to the pool; water level = top) are drawn as
//    their top surface with the editor water shader instead of the cylinder with a lit Lake/Swamp material.
public partial class Main
{
    const float OceanBufferM = 12f;
    const float MinInlandAreaM2 = 300f, RiverBankM = 10f;
    const int RiverBit = 16384, LakeBit = 65536;
    bool[] _oceanFinal, _inlandFinal;   // last water masks at topology res (minimap + verifier)
    readonly List<MeshInstance3D> _waterBodies = new();
    ShaderMaterial _bodyWaterMat;
    int _dbgOceanBuffer, _dbgOceanDropped, _dbgInlandDropped, _dbgInlandBody, _dbgInlandRiverPath;

    void BuildWaterMesh()
    {
        if (_waterSpreadDbg) { BuildWaterMeshLegacy(); return; }   // DebugLakeFlatten instrumentation lives there
        if (_waterNode == null) return;
        var oceanMesh = new ArrayMesh();
        var inlandMesh = new ArrayMesh();
        _oceanFinal = _inlandFinal = null;
        if (_topo != null && _topoRes >= 2 && _heightSize > 0 && _topo.Length == _topoRes * _topoRes)
        {
            int tr = _topoRes;
            float mps = (float)_heightSize / tr, half = _heightSize * 0.5f;
            var ocean = BuildOceanMask(tr, mps, half);
            _oceanFinal = ocean;
            HideOceanCoveredBodies(ocean, tr, mps, half);
            AddWaterSurface(oceanMesh, BuildOceanQuads(ocean, tr, mps, half));
            var inl = BuildInlandMask(tr, mps, half, ocean);
            _inlandFinal = inl;
            AddWaterSurface(inlandMesh, BuildInlandQuads(inl, tr, mps, half));
            // the shader's baked masks must follow every rebuild (they were cached from map load: water painted later
            // was invisible / old shores stayed)
            _waterDepthTex = BakeOceanDepth(ocean, tr);
            _inlandShoreTex = BakeInlandShore(inl, tr);
            (_waterNode.MaterialOverride as ShaderMaterial)?.SetShaderParameter("water_depth", _waterDepthTex);
            (_inlandWaterNode?.MaterialOverride as ShaderMaterial)?.SetShaderParameter("water_depth", _inlandShoreTex);
        }
        else GD.Print("[water] no topology blob — no water rendered");
        _waterNode.Mesh = oceanMesh;
        if (_inlandWaterNode != null)
        {
            _inlandWaterNode.Mesh = inlandMesh;
            if (_inlandWaterNode.MaterialOverride is ShaderMaterial im) im.SetShaderParameter("bob", 0.0f);   // a bobbing sheet cuts through flat ground in moving blobs
        }
        RefreshMinimapWater();
        MarkLayerOverlayDirty();
        CoopTopologyWaterSnap();   // CoopTopologyWater.cs
        NativeWaterRebuilt();   // NativeWater.cs: sea mask + inland shore of the native water
    }

    static bool TopoTouchesWater(int[] olds, int[] news)
    {
        const int m = OceanMask | RiverBit | LakeBit;
        for (int k = 0; k < olds.Length; k++) if (((olds[k] ^ news[k]) & m) != 0) return true;
        return false;
    }

    static void AddWaterSurface(ArrayMesh mesh, (List<Vector3> v, List<int> idx) q)
    {
        if (q.v.Count == 0) return;
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = q.v.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = Enumerable.Repeat(Vector3.Up, q.v.Count).ToArray();
        arr[(int)Mesh.ArrayType.Index] = q.idx.ToArray();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
    }

    // Ocean topology + a buffer ring (separable sliding-window dilation, O(n)) kept only where the seabed is below 0.
    bool[] BuildOceanMask(int tr, float mps, float half)
    {
        int n = tr * tr, r = System.Math.Clamp((int)System.Math.Ceiling(OceanBufferM / mps), 1, 64);
        var src = new bool[n];
        int nOcean = 0;
        for (int i = 0; i < n; i++) if ((_topo[i] & OceanMask) != 0) { src[i] = true; nOcean++; }
        var tmp = new bool[n]; var dil = new bool[n];
        for (int row = 0; row < tr; row++)
        {
            int b = row * tr, cnt = 0;
            for (int c = 0; c < System.Math.Min(r, tr); c++) if (src[b + c]) cnt++;
            for (int c = 0; c < tr; c++)
            {
                int add = c + r, rem = c - r - 1;
                if (add < tr && src[b + add]) cnt++;
                if (rem >= 0 && src[b + rem]) cnt--;
                tmp[b + c] = cnt > 0;
            }
        }
        for (int c = 0; c < tr; c++)
        {
            int cnt = 0;
            for (int row = 0; row < System.Math.Min(r, tr); row++) if (tmp[row * tr + c]) cnt++;
            for (int row = 0; row < tr; row++)
            {
                int add = row + r, rem = row - r - 1;
                if (add < tr && tmp[add * tr + c]) cnt++;
                if (rem >= 0 && tmp[rem * tr + c]) cnt--;
                dil[row * tr + c] = cnt > 0;
            }
        }
        int nBuf = 0;
        if (nOcean > 0)
            for (int row = 0; row < tr; row++)
                for (int c = 0; c < tr; c++)
                {
                    int i = row * tr + c;
                    if (src[i] || !dil[i]) continue;
                    float x0 = c * mps - half, z0 = row * mps - half;
                    float lo = Mathf.Min(Mathf.Min(SampleTerrain(x0, z0), SampleTerrain(x0 + mps, z0)), Mathf.Min(SampleTerrain(x0, z0 + mps), SampleTerrain(x0 + mps, z0 + mps)));
                    if (Mathf.Min(lo, SampleTerrain(x0 + mps * 0.5f, z0 + mps * 0.5f)) < 0f) { src[i] = true; nBuf++; }
                }
        _dbgOceanBuffer = nBuf;
        _dbgOceanDropped = RemoveSmallBlobs(src, tr, System.Math.Max(4, (int)(MinInlandAreaM2 / (mps * mps))));   // stray ocean texels in inland dips
        return src;
    }

    (List<Vector3>, List<int>) BuildOceanQuads(bool[] ocean, int tr, float mps, float half)
    {
        var verts = new List<Vector3>(); var idx = new List<int>();
        int texels = 0;
        bool Wet(int row, int col) => ocean[row * tr + col] && !InsideCull((col + 0.5f) * mps - half, 0f, (row + 0.5f) * mps - half);
        for (int row = 0; row < tr; row++)
        {
            float z0 = row * mps - half, z1 = z0 + mps;
            int col = 0;
            while (col < tr)
            {
                while (col < tr && !Wet(row, col)) col++;
                if (col >= tr) break;
                int c0 = col;
                while (col < tr && Wet(row, col)) { col++; texels++; }
                float x0 = c0 * mps - half, x1 = col * mps - half;
                int v = verts.Count;
                verts.Add(new Vector3(x0, 0f, z0)); verts.Add(new Vector3(x1, 0f, z0));
                verts.Add(new Vector3(x1, 0f, z1)); verts.Add(new Vector3(x0, 0f, z1));
                idx.Add(v); idx.Add(v + 2); idx.Add(v + 1);
                idx.Add(v); idx.Add(v + 3); idx.Add(v + 2);
            }
        }
        _oceanTexels = texels;
        GD.Print($"[water] ocean texels={texels} (buffer +{_dbgOceanBuffer}, stray -{_dbgOceanDropped}) quads={idx.Count / 6} topoRes={tr} cell={mps:F1}m at y=0");
        return (verts, idx);
    }

    bool[] BuildInlandMask(int tr, float mps, float half, bool[] ocean)
    {
        int n = tr * tr;
        var inl = new bool[n];
        var river = RiverPathCoverage(tr, mps, half);
        var bodies = WaterBodyFootprints();
        int cand = 0; _dbgInlandBody = _dbgInlandRiverPath = 0;
        for (int row = 0; row < tr; row++)
            for (int col = 0; col < tr; col++)
            {
                int i = row * tr + col, bits = _topo[i];
                if ((bits & (RiverBit | LakeBit)) == 0 || ocean[i]) continue;
                if (river != null && river[i] && (bits & LakeBit) == 0) { _dbgInlandRiverPath++; continue; }
                float x = (col + 0.5f) * mps - half, z = (row + 0.5f) * mps - half;
                if (bodies.Count > 0 && InsideWaterBody(bodies, x, z)) { _dbgInlandBody++; continue; }
                inl[i] = true; cand++;
            }
        int dropped = RemoveSmallBlobs(inl, tr, System.Math.Max(4, (int)(MinInlandAreaM2 / (mps * mps))));
        _dbgInlandDropped = dropped;
        return inl;
    }

    // Clears 4-connected components smaller than minTexels; returns the number of texels removed.
    static int RemoveSmallBlobs(bool[] mask, int tr, int minTexels)
    {
        int n = tr * tr, dropped = 0;
        var seen = new bool[n]; var stack = new List<int>();
        for (int s = 0; s < n; s++)
        {
            if (!mask[s] || seen[s]) continue;
            stack.Clear(); stack.Add(s); seen[s] = true;
            for (int sp = 0; sp < stack.Count; sp++)
            {
                int t = stack[sp], rr = t / tr, cc = t % tr;
                if (cc > 0 && mask[t - 1] && !seen[t - 1]) { seen[t - 1] = true; stack.Add(t - 1); }
                if (cc < tr - 1 && mask[t + 1] && !seen[t + 1]) { seen[t + 1] = true; stack.Add(t + 1); }
                if (rr > 0 && mask[t - tr] && !seen[t - tr]) { seen[t - tr] = true; stack.Add(t - tr); }
                if (rr < tr - 1 && mask[t + tr] && !seen[t + tr]) { seen[t + tr] = true; stack.Add(t + tr); }
            }
            if (stack.Count < minTexels) { foreach (int t in stack) mask[t] = false; dropped += stack.Count; }
        }
        return dropped;
    }

    // River path meshes (Rust's river_mesh template) already draw the river: their footprint is not re-drawn from topology.
    bool[] RiverPathCoverage(int tr, float mps, float half)
    {
        if (_world?.paths == null) return null;
        bool[] cov = null;
        foreach (var p in _world.paths)
        {
            if (p?.nodes == null || p.nodes.Length < 2 || p.name == null || !p.name.StartsWith("River", System.StringComparison.OrdinalIgnoreCase)) continue;
            var path = RustPathOf(p);
            if (path == null || path.Length < 1f) continue;
            cov ??= new bool[tr * tr];
            {
                // the drawn mesh's own spline and width: a river gets wider downstream (RustPathRadius)
                int steps = System.Math.Max(1, (int)(path.Length / (mps * 0.75f)));
                for (int s = 0; s <= steps; s++)
                {
                    float at = path.Length * s / steps;
                    var u = path.Hermite(at); var q = new Godot.Vector2(u.X, -u.Z);
                    float rad = Mathf.Max(2f, RustPathRadius(at, path.Length, p.width * 0.5f, p.randomScale, true)) + 2f;
                    int rt = (int)System.Math.Ceiling(rad / mps);
                    int c0 = (int)((q.X + half) / mps), r0 = (int)((q.Y + half) / mps);
                    for (int dr = -rt; dr <= rt; dr++)
                        for (int dc = -rt; dc <= rt; dc++)
                        {
                            int rr = r0 + dr, cc = c0 + dc;
                            if (rr < 0 || cc < 0 || rr >= tr || cc >= tr || (dr * dr + dc * dc) * mps * mps > rad * rad) continue;
                            cov[rr * tr + cc] = true;
                        }
                }
            }
        }
        // River topology is painted a little wider than the mesh. A strip of it left over along the bank drew a second sheet up to
        // a metre above the river, with straight edges, that hid the river under it: rectangular gaps in the water. Topology
        // that touches a river belongs to it for RiverBankM.
        if (cov != null)
        {
            var cur = new List<int>(); var next = new List<int>();
            for (int i = 0; i < cov.Length; i++) if (cov[i]) cur.Add(i);
            for (int step = (int)System.Math.Ceiling(RiverBankM / mps); step > 0 && cur.Count > 0; step--)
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
                void Take(int i) { if (!cov[i] && (_topo[i] & (RiverBit | LakeBit)) == RiverBit) { cov[i] = true; next.Add(i); } }
            }
        }
        return cov;
    }

    (List<Vector3>, List<int>) BuildInlandQuads(bool[] inl, int tr, float mps, float half)
    {
        var verts = new List<Vector3>(); var idx = new List<int>();
        const float off = 0.25f;
        int n = tr * tr, texels = 0, lakeTexels = 0, lakeBodies = 0;
        var surf = new float[n];
        var lakeIx = new int[n]; System.Array.Fill(lakeIx, -1);
        var stack = new List<int>();
        for (int s0 = 0; s0 < n; s0++)
        {
            if (!inl[s0] || (_topo[s0] & LakeBit) == 0 || lakeIx[s0] >= 0) continue;
            stack.Clear(); stack.Add(s0); lakeIx[s0] = lakeBodies;
            double sum = 0;
            for (int sp = 0; sp < stack.Count; sp++)
            {
                int t = stack[sp], rr = t / tr, cc = t % tr;
                sum += SampleTerrain((cc + 0.5f) * mps - half, (rr + 0.5f) * mps - half);
                void Try(int m) { if (inl[m] && (_topo[m] & LakeBit) != 0 && lakeIx[m] < 0) { lakeIx[m] = lakeBodies; stack.Add(m); } }
                if (cc > 0) Try(t - 1); if (cc < tr - 1) Try(t + 1); if (rr > 0) Try(t - tr); if (rr < tr - 1) Try(t + tr);
            }
            float mean = (float)(sum / stack.Count);
            if (FlattenLakes) foreach (int t in stack) surf[t] = mean;
            lakeBodies++;
        }
        for (int i = 0; i < n; i++)
        {
            if (!inl[i]) continue;
            if (FlattenLakes && lakeIx[i] >= 0) { lakeTexels++; continue; }
            surf[i] = SampleTerrain((i % tr + 0.5f) * mps - half, (i / tr + 0.5f) * mps - half);
        }
        _envInlandSurf = surf;   // EnvFx.cs: underwater test
        float CornerH(int row, int col)
        {
            float sum = 0f; int cnt = 0;
            for (int dr = -1; dr <= 0; dr++)
                for (int dc = -1; dc <= 0; dc++)
                {
                    int rr = row + dr, cc = col + dc;
                    if (rr < 0 || cc < 0 || rr >= tr || cc >= tr || !inl[rr * tr + cc]) continue;
                    sum += surf[rr * tr + cc]; cnt++;
                }
            return cnt > 0 ? sum / cnt : SampleTerrain(col * mps - half, row * mps - half);
        }
        for (int row = 0; row < tr; row++)
        {
            float z0 = row * mps - half, z1 = z0 + mps;
            for (int col = 0; col < tr; col++)
            {
                int i = row * tr + col;
                if (!inl[i]) continue;
                if (InsideCull((col + 0.5f) * mps - half, surf[i] + off, (row + 0.5f) * mps - half)) continue;
                texels++;
                float x0 = col * mps - half, x1 = x0 + mps;
                int v = verts.Count;
                verts.Add(new Vector3(x0, CornerH(row, col) + off, z0));
                verts.Add(new Vector3(x1, CornerH(row, col + 1) + off, z0));
                verts.Add(new Vector3(x1, CornerH(row + 1, col + 1) + off, z1));
                verts.Add(new Vector3(x0, CornerH(row + 1, col) + off, z1));
                idx.Add(v); idx.Add(v + 2); idx.Add(v + 1);
                idx.Add(v); idx.Add(v + 3); idx.Add(v + 2);
            }
        }
        _inlandTexels = texels;
        GD.Print($"[water] inland texels={texels} quads={idx.Count / 6} (lake/river topology; lakes flattened {lakeTexels}/{lakeBodies} bodies; skipped body={_dbgInlandBody} riverPath={_dbgInlandRiverPath} smallBlobs={_dbgInlandDropped})");
        return (verts, idx);
    }

    ImageTexture BakeOceanDepth(bool[] ocean, int tr)
    {
        const int res = 512; const float fade = 30f;
        float half = _heightSize * 0.5f;
        var img = Image.CreateEmpty(res, res, false, Image.Format.R8);
        for (int py = 0; py < res; py++)
        {
            float wz = -half + (py + 0.5f) / res * _heightSize;
            int row = System.Math.Clamp((int)((wz + half) / _heightSize * tr), 0, tr - 1);
            for (int px = 0; px < res; px++)
            {
                float wx = -half + (px + 0.5f) / res * _heightSize;
                if (!ocean[row * tr + System.Math.Clamp((int)((wx + half) / _heightSize * tr), 0, tr - 1)]) continue;
                img.SetPixel(px, py, new Color(Mathf.Clamp(-SampleTerrain(wx, wz) / fade, 0f, 1f), 0, 0, 1));
            }
        }
        return ImageTexture.CreateFromImage(img);
    }

    // G = interior ramp over 3 texels from the inland-water edge (softens the per-texel stair-step silhouette)
    ImageTexture BakeInlandShore(bool[] inl, int tr)
    {
        var img = Image.CreateEmpty(tr, tr, false, Image.Format.Rgba8);
        bool In(int r, int c) => r >= 0 && c >= 0 && r < tr && c < tr && inl[r * tr + c];
        bool Ring(int r, int c, int rad)
        {
            for (int d = -rad; d <= rad; d++)
                if (!In(r - rad, c + d) || !In(r + rad, c + d) || !In(r + d, c - rad) || !In(r + d, c + rad)) return false;
            return true;
        }
        for (int r = 0; r < tr; r++)
            for (int c = 0; c < tr; c++)
            {
                if (!inl[r * tr + c]) continue;
                float g = !Ring(r, c, 1) ? 0.3f : !Ring(r, c, 2) ? 0.55f : !Ring(r, c, 3) ? 0.8f : 1f;
                img.SetPixel(c, r, new Color(0, g, 0, 1));
            }
        return ImageTexture.CreateFromImage(img);
    }

    // ---- prefab WaterBody renderers -------------------------------------------------------------------------------
    readonly Dictionary<(SerializedFile, long), bool> _waterBodyGo = new();
    bool IsWaterBodyGo(GameObject go, MeshInstance3D mi)
    {
        if (go == null || mi?.Mesh == null) return false;
        string rn = mi.Mesh.ResourceName ?? "", nm = go.m_Name ?? "";
        if (rn != "Cylinder" && rn != "Cube" && rn != "Plane" && rn != "Quad" && nm.IndexOf("water", System.StringComparison.OrdinalIgnoreCase) < 0 && nm.IndexOf("lake", System.StringComparison.OrdinalIgnoreCase) < 0) return false;
        var key = (go.assetsFile, go.m_PathID);
        if (_waterBodyGo.TryGetValue(key, out bool yes)) return yes;
        yes = false;
        foreach (var cp in go.m_Components)
            if (cp.TryGet(out var c) && c is AssetStudio.MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "WaterBody") { yes = true; break; }
        _waterBodyGo[key] = yes;
        return yes;
    }

    // Hook (Main.cs Recurse): a WaterBody's renderer becomes its water surface. Built-in cylinder/cube → top cap.
    void ConvertWaterBody(GameObject go, MeshInstance3D mi)
    {
        if (!IsWaterBodyGo(go, mi)) return;
        string rn = mi.Mesh.ResourceName ?? "";
        if (rn == "Cylinder") mi.Mesh = WaterDisc(0.5f, 1f);
        else if (rn == "Cube") mi.Mesh = WaterTopQuad(0.5f, 0.5f);
        mi.MaterialOverride = BodyWaterMatFor(go) ?? BodyWaterMat();   // MaterialsFoliageWater.cs: colours from the body's Unity material
        mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        mi.SetMeta("water_body", rn);
        _waterBodies.Add(mi);
    }

    static ArrayMesh _discMesh, _quadMesh;
    static ArrayMesh WaterDisc(float r, float y)
    {
        if (_discMesh != null) return _discMesh;
        const int seg = 64;
        var v = new List<Vector3> { new Vector3(0, y, 0) }; var idx = new List<int>();
        for (int i = 0; i < seg; i++) { float a = i * Mathf.Tau / seg; v.Add(new Vector3(Mathf.Cos(a) * r, y, Mathf.Sin(a) * r)); }
        for (int i = 0; i < seg; i++) { idx.Add(0); idx.Add(1 + (i + 1) % seg); idx.Add(1 + i); }
        _discMesh = new ArrayMesh(); AddWaterSurface(_discMesh, (v, idx)); _discMesh.ResourceName = "WaterDisc";
        return _discMesh;
    }
    static ArrayMesh WaterTopQuad(float h, float y)
    {
        if (_quadMesh != null) return _quadMesh;
        var v = new List<Vector3> { new(-h, y, -h), new(h, y, -h), new(h, y, h), new(-h, y, h) };
        _quadMesh = new ArrayMesh(); AddWaterSurface(_quadMesh, (v, new List<int> { 0, 2, 1, 0, 3, 2 })); _quadMesh.ResourceName = "WaterQuad";
        return _quadMesh;
    }

    ShaderMaterial BodyWaterMat()
    {
        if (_bodyWaterMat != null) return _bodyWaterMat;
        var m = new ShaderMaterial { Shader = GD.Load<Godot.Shader>("res://shaders/water.gdshader") };
        m.SetShaderParameter("water_depth", BlackTex());
        m.SetShaderParameter("map_half", 1e6f); m.SetShaderParameter("map_size", 2e6f);
        m.SetShaderParameter("shore_fade", 0.0f);
        m.SetShaderParameter("shallow_color", new Color(0.10f, 0.36f, 0.33f, 0.66f));
        m.SetShaderParameter("deep_color", new Color(0.03f, 0.15f, 0.16f, 0.88f));
        m.SetShaderParameter("depth_fade", 6.0f);
        m.SetShaderParameter("wave_speed", 0.35f);
        m.SetShaderParameter("wave_scale", 0.06f);
        m.SetShaderParameter("wave_strength", 0.16f);
        m.SetShaderParameter("roughness_val", 0.16f);
        m.SetShaderParameter("bob", 0.0f);
        m.SetShaderParameter("foam_amount", 0.0f);
        return _bodyWaterMat = m;
    }

    // A WaterBody whose surface sits at sea level over the ocean would be a second transparent sheet on the ocean plane
    // (sorting flicker): the ocean already draws it. Also follows View ▸ Water.
    void HideOceanCoveredBodies(bool[] ocean, int tr, float mps, float half)
    {
        _waterBodies.RemoveAll(b => !GodotObject.IsInstanceValid(b));
        foreach (var b in _waterBodies)
        {
            if (!b.IsInsideTree()) continue;
            var top = b.GlobalTransform * new Vector3(0, b.Mesh.GetAabb().End.Y, 0);
            bool covered = false;
            if (Mathf.Abs(top.Y) < 0.5f)
            {
                int col = System.Math.Clamp((int)((top.X + half) / mps), 0, tr - 1), row = System.Math.Clamp((int)((top.Z + half) / mps), 0, tr - 1);
                covered = ocean[row * tr + col];
            }
            b.SetMeta("ocean_covered", covered);
            b.Visible = !covered && (!GodotObject.IsInstanceValid(_waterNode) || _waterNode.Visible);
        }
    }

    bool _bodiesShownFor = true;
    void SyncWaterBodyVisibility()
    {
        bool on = !GodotObject.IsInstanceValid(_waterNode) || _waterNode.Visible;
        if (on == _bodiesShownFor) return;
        _bodiesShownFor = on;
        _waterBodies.RemoveAll(b => !GodotObject.IsInstanceValid(b));
        foreach (var b in _waterBodies) b.Visible = on && !(bool)b.GetMeta("ocean_covered", false);
    }

    List<(Transform3D inv, bool disc, Godot.Aabb aabb)> WaterBodyFootprints()
    {
        var list = new List<(Transform3D, bool, Godot.Aabb)>();
        _waterBodies.RemoveAll(b => !GodotObject.IsInstanceValid(b));
        foreach (var b in _waterBodies)
            if (b.IsInsideTree() && !(bool)b.GetMeta("ocean_covered", false) && b.GetParent() is Node3D pn && pn.IsVisibleInTree())
                list.Add((b.GlobalTransform.AffineInverse(), (string)b.GetMeta("water_body", "") == "Cylinder", b.Mesh.GetAabb()));
        return list;
    }
    // XZ footprint (bodies are only ever yawed, so the probe height does not matter)
    static bool InsideWaterBody(List<(Transform3D inv, bool disc, Godot.Aabb aabb)> bodies, float x, float z)
    {
        foreach (var (inv, disc, aabb) in bodies)
        {
            var lp = inv * new Vector3(x, 0, z);
            if (disc ? lp.X * lp.X + lp.Z * lp.Z <= 0.255f : lp.X >= aabb.Position.X && lp.X <= aabb.End.X && lp.Z >= aabb.Position.Z && lp.Z <= aabb.End.Z) return true;
        }
        return false;
    }

    // ---- minimap: water only where the 3D view draws water ---------------------------------------------------------
    Color MinimapColorAt(float wx, float wz)
    {
        float h = SampleTerrain(wx, wz);
        if (_oceanFinal == null || _topoRes < 2) return h < 0f ? new Color(0.40f, 0.38f, 0.30f) : MinimapColor(h);
        int tr = _topoRes; float mps = (float)_heightSize / tr, half = _heightSize * 0.5f;
        int col = System.Math.Clamp((int)((wx + half) / mps), 0, tr - 1), row = System.Math.Clamp((int)((wz + half) / mps), 0, tr - 1);
        int i = row * tr + col;
        if (_oceanFinal[i] && h < 0f) return MinimapColor(h);
        if (_inlandFinal != null && _inlandFinal[i]) return new Color(0.28f, 0.52f, 0.70f);
        return h < 0f ? new Color(0.40f, 0.38f, 0.30f) : MinimapColor(h);
    }

    void RefreshMinimapWater()
    {
        if (_minimapImg == null || _minimapTex == null || _heightSize <= 0) return;
        int mm = MinimapSize; float half = _heightSize * 0.5f;
        for (int py = 0; py < mm; py++)
        {
            float wz = -half + (py + 0.5f) / mm * _heightSize;
            for (int px = 0; px < mm; px++) _minimapImg.SetPixel(px, py, MinimapColorAt(-half + (px + 0.5f) / mm * _heightSize, wz));
        }
        _minimapTex.Update(_minimapImg);
    }




}
