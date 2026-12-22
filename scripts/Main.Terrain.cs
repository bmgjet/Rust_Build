using Godot;
using AssetStudio;
using System.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main
{
    // ---- Terrain -----------------------------------------------------------------------
    // .map "height" blob = int16[res*res] row-major [z][x], normalized = short/32766 (BitUtility.Short2Float),
    // world Y = normalized * 1000 (editor constant size.y), terrain origin = (-size/2, 0, -size/2).
    void BuildTerrain(WorldData w)
    {
        byte[] hb = null, sb = null;
        foreach (var m in w.maps)
        {
            if (m.name == "height") hb = m.data;
            else if (m.name == "splat") sb = m.data;
        }
        if (hb == null) { GD.Print("no height blob"); return; }
        int res = (int)System.Math.Round(System.Math.Sqrt(hb.Length / 2.0));
        bool bit8 = false;
        if (res * res * 2 != hb.Length)
        {
            // Foreign/other-tool maps may store Bit8 heights (len = res^2). Rust itself only
            // writes Bit16, but decode both so third-party maps still render (RustMapper parity).
            int r8 = (int)System.Math.Round(System.Math.Sqrt(hb.Length));
            if (r8 * r8 == hb.Length) { res = r8; bit8 = true; }
            else { GD.Print($"[terrain] height blob length {hb.Length} is neither Bit16 nor Bit8 square — cannot decode"); return; }
        }
        // World size: prefer the map's size field, but the game often writes 0xFFFFFFFF (unset).
        // Rust maps are power-of-two and centered on 0, so derive from prefab extent as fallback.
        float maxAbs = 0;
        foreach (var p in w.prefabs)
            if (p.position != null)
                maxAbs = System.Math.Max(maxAbs, System.Math.Max(System.Math.Abs(p.position.x), System.Math.Abs(p.position.z)));
        int size;
        // Accept any sane size field (WC imports write clamped non-pow2 sizes); reject the
        // 0xFFFFFFFF sentinel and sizes too small to contain the prefabs.
        if (w.size >= 512 && w.size <= MapSizeUnlockedMax && w.size != 0xFFFFFFFF && (w.size >= maxAbs * 1.8f || w.size * 0.5f + 600f >= maxAbs))   // procgen offshore monuments (oil rigs) sit 100–500 m past the edge
            size = (int)w.size;
        else if (_mapSizeHint >= 512 && (_mapSizeHint >= maxAbs * 1.8f || _mapSizeHint * 0.5f + 600f >= maxAbs))
            size = _mapSizeHint;                  // MapSizeHint.cs: the size the server ran it at (a demo's header), when the map has none
        else
        {
            size = res - 1;                       // heightmap base (res-1) samples
            while (size < maxAbs * 2f) size *= 2; // smallest power-of-two containing all prefabs
        }
        GD.Print($"terrain size: res={res} sizeField={w.size} maxAbs={maxAbs:F0} -> size={size} ({size / (res - 1)}m/sample)");
        float scale = size / (float)(res - 1) * Step;
        float half = size * 0.5f;
        int samples = (res - 1) / Step + 1;

        // full-res height (int16[res*res] row-major [z][x]) is the source of truth for sculpt + save
        _heightRaw = new short[res * res];
        if (bit8)
        {
            for (int i = 0; i < _heightRaw.Length; i++)
                _heightRaw[i] = (short)System.Math.Round(hb[i] / 255f * 32766);
            GD.Print($"[terrain] Bit8 heightmap detected (res={res}) — byte heights decoded, range {hb[0]}..{hb[^1]}");
        }
        else System.Buffer.BlockCopy(hb, 0, _heightRaw, 0, res * res * 2);
        _heightRes = res; _heightSize = size;

        // splat: 8 planar byte layers, layer j at offset j*splatRes^2, texel (row=z,col=x). Covers full world size.
        if (sb != null && sb.Length % 8 == 0)
        {
            int sr = (int)System.Math.Round(System.Math.Sqrt(sb.Length / 8.0));
            if (sr * sr * 8 == sb.Length) { _splat = sb; _splatRes = sr; _splatSize = size; GD.Print($"splat: res={sr} layers=8 size={size}"); }
        }

        // biome (5 planar byte layers), alpha (1 planar byte layer), topology (int32 bitmask) — all paintable
        _biomeMap = w.maps.Find(mm => mm.name == "biome"); _alphaMap = w.maps.Find(mm => mm.name == "alpha"); _topoMap = w.maps.Find(mm => mm.name == "topology");
        _biomeRes = _alphaRes = _topoRes = 0; _topo = null; _biomeChannels = 5;
        if (_biomeMap?.data != null)
        {
            int blen = _biomeMap.data.Length;
            int br = (int)System.Math.Round(System.Math.Sqrt(blen / 5.0));
            if (br * br * 5 == blen) _biomeRes = br;
            else
            {
                br = (int)System.Math.Round(System.Math.Sqrt(blen / 4.0));
                if (br * br * 4 == blen) { _biomeRes = br; _biomeChannels = 4; GD.Print($"[terrain] biome has 4 channels (Jungle layer absent) res={br}"); }
            }
        }
        if (_alphaMap?.data != null) { int ar = (int)System.Math.Round(System.Math.Sqrt(_alphaMap.data.Length)); if (ar * ar == _alphaMap.data.Length) _alphaRes = ar; }
        if (_topoMap?.data != null && _topoMap.data.Length % 4 == 0)
        {
            int tr = (int)System.Math.Round(System.Math.Sqrt(_topoMap.data.Length / 4.0));
            if (tr * tr * 4 == _topoMap.data.Length)
            {
                _topoRes = tr; _topo = new int[tr * tr];
                System.Buffer.BlockCopy(_topoMap.data, 0, _topo, 0, tr * tr * 4);
            }
        }
        GD.Print($"paint maps: biome={_biomeRes} alpha={_alphaRes} topo={_topoRes}");

        // Orientation fix (negate-Z frame): ROW-reverse every terrain blob so the data lines up with the
        // monuments in the negate-Z world (Godot = (ux, uy, -uz)). ALL five blobs (height/splat/biome/alpha/
        // topology) are kept in this row-reversed RUNTIME orientation in memory (so sampling, painting and
        // undo all address the same runtime index) and SaveTo reverses each back to Unity orientation before
        // writing — see the save maps loop. (Previously biome/alpha were reversed in place at load but saved
        // VERBATIM → saved 180° flipped, and topology paint wrote the Unity-orientation blob at the runtime
        // index → painted texels landed row-flipped on save. DebugBlobRoundtrip now guards this.)
        // EMPIRICAL (DebugTerrainOrient on NZNaval, 14466 prefabs): row-reverse puts 13363 on land vs
        // col-reverse 6750, none 4924, rot180 3556 → row-reverse is correct (the Z-mirror probe cannot
        // distinguish a Z-mirror from a 180° rotation, which is why the earlier col-reverse derivation looked
        // self-consistent but was 180° off; the prefab-on-land count is the decisive test).
        ReverseRowsInPlace(_heightRaw, res, 1);
        if (_splat != null && _splatRes >= 2) _splat = ReversedRows(_splat, _splatRes, 8);
        ReverseRowsInPlace(_topo, _topoRes, 1);
        if (_topoMap?.data != null && _topoRes >= 2) ReverseRowsInPlace4(_topoMap.data, _topoRes);   // keep blob in sync with _topo (runtime)
        if (_biomeMap?.data != null && _biomeRes >= 2) ReverseRowsInPlace(_biomeMap.data, _biomeRes, _biomeChannels);
        if (_alphaMap?.data != null && _alphaRes >= 2) ReverseRowsInPlace(_alphaMap.data, _alphaRes, 1);
        GD.Print("[orient] terrain blobs row-reversed (negate-Z orientation fix)");

        LoadCustomTopology(w);   // parse custom_topology_* + topology_layer_lookup (needs _topoRes known)
        PdLoadTopology();   // ProtectedData.cs: custom topology layers kept in protected map data

        _terrH = new float[samples * samples];
        _terrSamples = samples; _terrScale = scale; _terrHalf = half;
        RecomputeDecimated();

        LoadTerrainTextures(); // decode 8 albedo layers + bake world-space albedo from splat (sets _realTerrainTex)

        _terrainMat = new StandardMaterial3D { Roughness = 0.95f };
        // Anisotropic + mipmapped sampling: the terrain is viewed at grazing angles (top-down editor),
        // so anisotropy keeps distant ground sharp instead of shimmering/blurring into a mip.
        _terrainMat.TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic;
        // Double-sided terrain: guarantees the surface is never back-face-culled into invisibility on
        // GPUs/drivers with differing front-face conventions (root cause of "terrain invisible on another PC").
        _terrainMat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        ApplyBakedToTerrainMat();
        _terrainRoot = new Node3D { Name = "Terrain" };
        world.AddChild(_terrainRoot);
        _chunksX = (samples - 1 + Chunk - 1) / Chunk;
        _chunks = new MeshInstance3D[_chunksX, _chunksX];
        for (int cz = 0; cz < _chunksX; cz++)
            for (int cx = 0; cx < _chunksX; cx++)
                RebuildChunk(cx, cz);
        GD.Print($"terrain: res={res} size={size} samples={samples} chunks={_chunksX * _chunksX}");
        // Water rendered ONLY where the topology blob marks it:
        //  - OCEAN (Ocean|Oceanside|Offshore) locked at sea level y=0.
        //  - INLAND (River|Lake|Swamp) follows terrain height (any elevation).
        // A flat y=0 plane never floats above land (on land ground>0 the water is below
        // ground → hidden), so the topology mask alone prevents shore/canyon flooding.
        // Re-bake the water textures for THIS map (they are cached; without this a map reload
        // would reuse the previous map's depth/shore masks).
        _waterDepthTex = null; _inlandShoreTex = null;
        var water = new MeshInstance3D { Name = "Water", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = MakeWaterMaterial(true) };
        world.AddChild(water);
        _waterNode = water;
        // Open sea beyond the map edge (child of the ocean so View > Water toggles it): a ring of four big quads
        // from the map border out to the horizon, so the ocean no longer ends in a hard edge.
        {
            float h = _heightSize * 0.5f, far = 60000f;
            var v = new List<Vector3>();
            void Quad(float x0, float z0, float x1, float z1) { v.Add(new Vector3(x0, 0, z0)); v.Add(new Vector3(x1, 0, z0)); v.Add(new Vector3(x1, 0, z1)); v.Add(new Vector3(x0, 0, z0)); v.Add(new Vector3(x1, 0, z1)); v.Add(new Vector3(x0, 0, z1)); }
            Quad(-far, -far, far, -h); Quad(-far, h, far, far); Quad(-far, -h, -h, h); Quad(h, -h, far, h);
            var sarr = new Godot.Collections.Array(); sarr.Resize((int)Mesh.ArrayType.Max);
            sarr[(int)Mesh.ArrayType.Vertex] = v.ToArray();
            sarr[(int)Mesh.ArrayType.Normal] = Enumerable.Repeat(Vector3.Up, v.Count).ToArray();
            var sm = new ArrayMesh(); sm.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, sarr);
            var skirtMat = MakeWaterMaterial(true).Duplicate() as Godot.Material;
            (skirtMat as ShaderMaterial)?.SetShaderParameter("outside_map", 1.0f);
            water.AddChild(new MeshInstance3D { Name = "OpenSea", Mesh = sm, MaterialOverride = skirtMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
        var inland = new MeshInstance3D { Name = "InlandWater", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = MakeWaterMaterial(false) };
        world.AddChild(inland);
        _inlandWaterNode = inland;
        BuildWaterMesh();
        NativeWaterApply();   // NativeWater.cs: Preferences ▸ Graphics ▸ Native water
        NativeEnvApply();     // NativeEnvironment.cs: Preferences ▸ Graphics ▸ Native environment
        float mn = float.MaxValue, mx = float.MinValue; double sum = 0;
        for (int i = 0; i < _terrH.Length; i++) { if (_terrH[i] < mn) mn = _terrH[i]; if (_terrH[i] > mx) mx = _terrH[i]; sum += _terrH[i]; }
        GD.Print($"height range min={mn:F2} max={mx:F2} mean={sum / _terrH.Length:F2}");
        // sample at cluster-ish center (0,0 world) and a few spots
        foreach (var (sx, sz) in new[] { (0f, 0f), (-161f, 130f), (500f, 500f), (-800f, -800f) })
        {
            int gj = (int)((sx + half) / (size / (float)(res - 1)) / Step);
            int gi = (int)((sz + half) / (size / (float)(res - 1)) / Step);
            if (gi >= 0 && gi < samples && gj >= 0 && gj < samples)
                GD.Print($"  h at world({sx},{sz}) gi={gi} gj={gj} = {_terrH[gi * samples + gj]:F2}");
        }
        TerrainDiag();
    }

    // Diagnostic: splat decode + bake + alpha state at sample land points. Also written to
    // rustbuild_terrain.log (next to the executable) so a user on another machine can send it back
    // when terrain looks wrong there — it captures GPU/OS/renderer + realTex/alpha state.
    void TerrainDiag()
    {
        var lines = new System.Collections.Generic.List<string>();
        void Log(string s) { GD.Print(s); lines.Add(s); }
        Log($"[tdiag] realTex={_realTerrainTex} realNrm={_realTerrainNrm} splatRes={_splatRes} splatSize={_splatSize} bakeRes={_bakeRes} alphaRes={_alphaRes} alphaNull={_alphaMap?.data == null}");
        // alpha global stats
        if (_alphaMap?.data is byte[] ad && ad.Length > 0)
        {
            int mn = 255, mx = 0, zero = 0; long sum = 0;
            for (int i = 0; i < ad.Length; i++) { byte v = ad[i]; if (v < mn) mn = v; if (v > mx) mx = v; sum += v; if (v == 0) zero++; }
            Log($"[tdiag] alpha min={mn} max={mx} mean={sum / (double)ad.Length:F1} zero%={100.0 * zero / ad.Length:F2}");
        }
        foreach (var (px, pz) in new[] { (-1500f, -1500f), (-1000f, -1000f), (0f, -500f), (-2500f, -2500f), (-1500f, -1150f), (0f, 0f) })
        {
            var col = SplatColor(px, pz, new Color(-1, -1, -1));
            // baked texel
            string bake = "n/a";
            if (_albedoBake != null && _bakeRes > 0)
            {
                float half = _heightSize * 0.5f;
                int bi = (int)((px + half) / _heightSize * _bakeRes); bi = System.Math.Clamp(bi, 0, _bakeRes - 1);
                int bj = (int)((pz + half) / _heightSize * _bakeRes); bj = System.Math.Clamp(bj, 0, _bakeRes - 1);
                int o = (bj * _bakeRes + bi) * 4;
                bake = $"RGB({_albedoBake[o]},{_albedoBake[o + 1]},{_albedoBake[o + 2]}) A{_albedoBake[o + 3]}";
            }
            string av = "n/a";
            if (_alphaMap?.data is byte[] ad2 && _alphaRes >= 2)
            {
                float ahalf = _heightSize * 0.5f, amps = _heightSize / (float)_alphaRes;
                int ac = System.Math.Clamp((int)System.Math.Round((px + ahalf) / amps), 0, _alphaRes - 1);
                int ar = System.Math.Clamp((int)System.Math.Round((pz + ahalf) / amps), 0, _alphaRes - 1);
                av = ad2[ar * _alphaRes + ac].ToString();
            }
            Log($"[tdiag] {SplatDbg(px, pz)} | vcol=({col.R:F2},{col.G:F2},{col.B:F2}) | {bake} | alpha={av}");
        }
        WriteTerrainLog(lines);
    }

    // Persist terrain diagnostics + machine/GPU/renderer info for remote debugging of "terrain looks
    // wrong on another PC" reports. Written to rustbuild_terrain.log next to the executable.
    void WriteTerrainLog(System.Collections.Generic.IEnumerable<string> tdiagLines)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"=== RustBuild terrain diagnostics {System.DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
            sb.AppendLine($"map: {MapFile}");
            string gver;
            try { gver = Engine.GetVersionInfo()["string"].ToString(); } catch { gver = "?"; }
            sb.AppendLine($"godot: {gver}");
            sb.AppendLine($"os: {OS.GetName()} {OS.GetVersion()}");
            try { sb.AppendLine($"gpu: {RenderingServer.Singleton.GetVideoAdapterName()} (vendor={RenderingServer.Singleton.GetVideoAdapterVendor()})"); }
            catch (System.Exception ge) { sb.AppendLine($"gpu: <unavailable: {ge.Message}>"); }
            sb.AppendLine($"transparency: terrain AlphaScissor threshold 0.5 (opaque where alpha map=255, holes where alpha=0)");
            foreach (var l in tdiagLines) sb.AppendLine(l);
            sb.AppendLine();
            string path = System.IO.Path.Combine(ExeDir, "rustbuild_terrain.log");
            File.WriteAllText(path, sb.ToString());
        }
        catch { }
    }

    // Build the water mesh from the topology blob: one quad per horizontal run of texels whose int32
    // bitmask has the OCEAN bit set (384 = 128|256, ApplyWaterVectors.cs OceanTopology), at world y=0.
    // Consecutive ocean texels within a row merge into a single quad, so an archipelago row with a few
    // islands costs a handful of quads instead of thousands. Rebuilt on load, resize, topology paint
    // (undo/redo) and topology import.
    ImageTexture _waterDepthTex;
    ImageTexture _inlandShoreTex;
    ImageTexture BlackTex()
    {
        var img = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        img.SetPixel(0, 0, new Color(0, 0, 0, 1));
        return ImageTexture.CreateFromImage(img);
    }

    // Bake a world-space ocean-depth texture (R = clamp(floorDepth/fade,0,1)) from the
    // topology mask + terrain height, so the water shader can tint shallow→deep per pixel
    // on the cheap run-merged plane. World→texel mapping matches the shader's world→uv.
    ImageTexture WaterDepthTex()
    {
        if (_waterDepthTex != null) return _waterDepthTex;
        if (_topo == null || _topoRes < 2 || _heightSize <= 0) return null;
        int res = 512, tr = _topoRes;
        float half = _heightSize * 0.5f;
        const float fade = 30f;
        var img = Image.CreateEmpty(res, res, false, Image.Format.R8);
        for (int py = 0; py < res; py++)
        {
            float wz = -half + (py + 0.5f) / res * _heightSize;
            int trr = System.Math.Clamp((int)((wz + half) / _heightSize * tr), 0, tr - 1);
            for (int px = 0; px < res; px++)
            {
                float wx = -half + (px + 0.5f) / res * _heightSize;
                int tc = System.Math.Clamp((int)((wx + half) / _heightSize * tr), 0, tr - 1);
                if ((_topo[trr * tr + tc] & OceanMask) == 0) continue;   // R stays 0
                float floorH = SampleTerrain(wx, wz);
                float d01 = Mathf.Clamp(Mathf.Max(0f, -floorH) / fade, 0f, 1f);
                img.SetPixel(px, py, new Color(d01, 0, 0, 1));
            }
        }
        _waterDepthTex = ImageTexture.CreateFromImage(img);
        GD.Print($"[water] depth tex baked {res}² (fade={fade}m)");
        return _waterDepthTex;
    }

    // Bake an inland-water shoreline mask (G = interior: 0 at the land boundary, 1 one+ texels in)
    // at topology resolution, world-mapped like the depth tex. The shader multiplies alpha by it
    // (shore_fade=1 for inland) to soften the per-texel stair-step silhouette. A boundary texel gets
    // 0.5 so even a 1-texel pond stays visible; bilinear sampling smooths the ramp.
    ImageTexture InlandShoreTex()
    {
        if (_inlandShoreTex != null) return _inlandShoreTex;
        if (_topo == null || _topoRes < 2) return null;
        int tr = _topoRes;
        bool Inland(int r, int c) => r >= 0 && c >= 0 && r < tr && c < tr && (_topo[r * tr + c] & InlandMask) != 0;
        bool Ring(int r, int c, int rad)
        {
            for (int dr = -rad; dr <= rad; dr++) for (int dc = -rad; dc <= rad; dc++)
                if (!Inland(r + dr, c + dc)) return false;
            return true;
        }
        var img = Image.CreateEmpty(tr, tr, false, Image.Format.Rgba8);
        int nIn = 0;
        for (int r = 0; r < tr; r++)
            for (int c = 0; c < tr; c++)
            {
                if (!Inland(r, c)) continue;
                nIn++;
                // Distance-to-boundary ramp over ~3 texels (12m): boundary 0.3, 1-in 0.55, 2-in 0.8,
                // 3+-in 1.0. A wider soft band hides the 4m per-texel stair-step silhouette better than
                // a 1-texel feather while keeping the pool interior fully opaque.
                float shore = Ring(r, c, 3) ? 1f : (Ring(r, c, 2) ? 0.8f : (Ring(r, c, 1) ? 0.55f : 0.3f));
                img.SetPixel(c, r, new Color(0, shore, 0, 1));
            }
        _inlandShoreTex = ImageTexture.CreateFromImage(img);
        GD.Print($"[water] inland shore mask baked {tr}² (inland texels={nIn})");
        return _inlandShoreTex;
    }

    // ShaderMaterial from res://shaders/water.gdshader with ocean- vs inland-tuned uniforms.
    Godot.Material MakeWaterMaterial(bool ocean)
    {
        var sh = GD.Load<Godot.Shader>("res://shaders/water.gdshader");
        if (sh == null)
        {
            // Fallback so water still shows if the shader failed to import.
            return new StandardMaterial3D
            {
                AlbedoColor = ocean ? new Color(0.05f, 0.20f, 0.32f, 0.82f) : new Color(0.08f, 0.28f, 0.30f, 0.7f),
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                Roughness = 0.12f,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            };
        }
        var m = new ShaderMaterial { Shader = sh };
        m.SetShaderParameter("map_half", _heightSize * 0.5f);
        m.SetShaderParameter("map_size", _heightSize);
        m.SetShaderParameter("water_depth", ocean ? (WaterDepthTex() ?? BlackTex()) : (InlandShoreTex() ?? BlackTex()));
        m.SetShaderParameter("shore_fade", ocean ? 0.0 : 1.0);
        if (ocean)
        {
            m.SetShaderParameter("shallow_color", new Color(0.05f, 0.40f, 0.45f, 0.78f));
            m.SetShaderParameter("deep_color", new Color(0.010f, 0.055f, 0.150f, 0.96f));
            m.SetShaderParameter("depth_fade", 22.0f);
            m.SetShaderParameter("wave_speed", 0.6f);
            m.SetShaderParameter("wave_scale", 0.03f);
            m.SetShaderParameter("wave_strength", 0.30f);
            m.SetShaderParameter("roughness_val", 0.06f);
            m.SetShaderParameter("fresnel_gain", 0.14f);
            m.SetShaderParameter("bob", 0.0f);
            TropicWater(m);   // TropicalMap.cs: tropical shallows
        }
        else
        {
            // Inland: calmer, greener/teal, shallower depth fade, slight bob.
            m.SetShaderParameter("shallow_color", new Color(0.10f, 0.38f, 0.34f, 0.62f));
            m.SetShaderParameter("deep_color", new Color(0.03f, 0.16f, 0.17f, 0.86f));
            m.SetShaderParameter("depth_fade", 6.0f);
            m.SetShaderParameter("wave_speed", 0.35f);
            m.SetShaderParameter("wave_scale", 0.06f);
            m.SetShaderParameter("wave_strength", 0.12f);
            m.SetShaderParameter("roughness_val", 0.10f);
            m.SetShaderParameter("bob", 0.12f);
            m.SetShaderParameter("foam_amount", 0.0f);   // inland water lies flush with its bed: depth-based foam would cover it entirely
        }
        return m;
    }

    // Rebuild the water-cull volume list from the current map data + live placed volume instances.
    // Map-loaded volumes have no mesh so they are NOT in `instances` (skipped at load); they live only
    // in _world.prefabs. Newly placed volumes ARE live instances (IsNew). Iterating both covers all cases
    // without double-counting (a reloaded volume is map-loaded only; an edited one is instance-only).
    void RebuildWaterCullVolumes()
    {
        _waterCullVolumes.Clear();
        if (_world != null)
            foreach (var p in _world.prefabs)
            {
                string path = pool.TryGet(p.id);
                if (IsWaterCullVolume(path) && p.position != null && p.rotation != null && p.scale != null)
                    AddCullVol(new Vector3(p.position.x, p.position.y, p.position.z),
                               new Vector3(p.rotation.x, p.rotation.y, p.rotation.z),
                               new Vector3(p.scale.x, p.scale.y, p.scale.z));
            }
        foreach (var ins in instances)
        {
            if (!ins.IsNew || ins.Deleted || !Godot.GodotObject.IsInstanceValid(ins.Node) || !ins.Node.IsInsideTree()) continue;   // deleted / undone placements do not cut water
            if (!IsWaterCullVolume(ins.NewPath)) continue;
            var n = ins.Node;
            var eu = GodotQuatToUnityEuler(n.Quaternion);   // Godot basis → Unity euler (undo the negate-Z mirror)
            AddCullVol(new Vector3(n.GlobalPosition.X, n.GlobalPosition.Y, -n.GlobalPosition.Z), eu, n.Scale);
        }
        _cullUnionMin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        _cullUnionMax = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        foreach (var v in _waterCullVolumes)
        {
            _cullUnionMin = new Vector3(Mathf.Min(_cullUnionMin.X, v.umin.X), Mathf.Min(_cullUnionMin.Y, v.umin.Y), Mathf.Min(_cullUnionMin.Z, v.umin.Z));
            _cullUnionMax = new Vector3(Mathf.Max(_cullUnionMax.X, v.umax.X), Mathf.Max(_cullUnionMax.Y, v.umax.Y), Mathf.Max(_cullUnionMax.Z, v.umax.Z));
        }
        GD.Print($"[cull] water-cull volumes={_waterCullVolumes.Count}");
    }

    // Re-cut water only when the affected instance is a trigger volume (cheap guard so ordinary
    // prefab place/move/delete does not pay the ~100ms water rebuild).
    void RebuildWaterFor(Inst ins)
    {
        if (ins != null && IsTriggerVolume(PathOf(ins))) { if (_waterDefer > 0) { _waterPending = true; return; } RebuildWaterCullVolumes(); BuildWaterMesh(); }
    }

    // Unit-cube trigger volume at Unity-space center c, euler rot (YXZ deg), scale s → half-extents s/2.
    void AddCullVol(Vector3 cU, Vector3 rotEulerDegU, Vector3 scaleU)
    {
        var h = scaleU * 0.5f;
        var r = Basis.FromEuler(new Vector3(Mathf.DegToRad(rotEulerDegU.X), Mathf.DegToRad(rotEulerDegU.Y), Mathf.DegToRad(rotEulerDegU.Z)));
        var v = new WaterCullVol { c = cU, r = r, h = h, umin = cU, umax = cU };
        for (int i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? -h.X : h.X, (i & 2) == 0 ? -h.Y : h.Y, (i & 4) == 0 ? -h.Z : h.Z);
            var w = cU + r * corner;
            v.umin = new Vector3(Mathf.Min(v.umin.X, w.X), Mathf.Min(v.umin.Y, w.Y), Mathf.Min(v.umin.Z, w.Z));
            v.umax = new Vector3(Mathf.Max(v.umax.X, w.X), Mathf.Max(v.umax.Y, w.Y), Mathf.Max(v.umax.Z, w.Z));
        }
        _waterCullVolumes.Add(v);
    }

    // Is the water-surface point (Godot gx,yU,gz) inside any cull volume? yU = water surface height
    // (0 for ocean, terrain height for rivers/lakes). Union-AABB reject keeps this O(1) for far texels.
    bool InsideCull(float gx, float yU, float gz)
    {
        if (_waterCullVolumes.Count == 0) return false;
        float ux = gx, uz = -gz;   // Godot → Unity (negate-Z mirror is its own inverse)
        if (ux < _cullUnionMin.X || ux > _cullUnionMax.X || yU < _cullUnionMin.Y || yU > _cullUnionMax.Y ||
            uz < _cullUnionMin.Z || uz > _cullUnionMax.Z) return false;
        var u = new Vector3(ux, yU, uz);
        foreach (var v in _waterCullVolumes)
        {
            if (u.X < v.umin.X || u.X > v.umax.X || u.Y < v.umin.Y || u.Y > v.umax.Y || u.Z < v.umin.Z || u.Z > v.umax.Z) continue;
            var local = v.r.Transposed() * (u - v.c);
            if (Mathf.Abs(local.X) <= v.h.X && Mathf.Abs(local.Y) <= v.h.Y && Mathf.Abs(local.Z) <= v.h.Z) return true;
        }
        return false;
    }



    void BuildWaterMeshLegacy()   // superseded by BuildWaterMesh (WaterFixes.cs)
    {
        if (_waterNode == null) return;
        var oceanMesh = new Godot.ArrayMesh();
        var inlandMesh = new Godot.ArrayMesh();
        if (_topo != null && _topoRes >= 2 && _heightSize > 0)
        {
            int tr = _topoRes;
            float mps = _heightSize / (float)tr, half = _heightSize * 0.5f;
            var up = Vector3.Up;

            // ---- OCEAN: horizontal-run merge, flat y=0 (locked sea level) ----
            {
                var verts = new List<Vector3>();
                var norms = new List<Vector3>();
                var idx = new List<int>();
                int oceanTexels = 0;
                for (int row = 0; row < tr; row++)
                {
                    float z0 = row * mps - half, z1 = z0 + mps;
                    int baseIdx = row * tr;
                    int col = 0;
                    while (col < tr)
                    {
                        while (col < tr && ((_topo[baseIdx + col] & OceanMask) == 0 || InsideCull((col + 0.5f) * mps - half, 0f, (row + 0.5f) * mps - half))) col++;
                        if (col >= tr) break;
                        int c0 = col;
                        while (col < tr && (_topo[baseIdx + col] & OceanMask) != 0 && !InsideCull((col + 0.5f) * mps - half, 0f, (row + 0.5f) * mps - half)) { col++; oceanTexels++; }
                        float x0 = c0 * mps - half, x1 = col * mps - half;
                        int v = verts.Count;
                        verts.Add(new Vector3(x0, 0f, z0)); verts.Add(new Vector3(x1, 0f, z0));
                        verts.Add(new Vector3(x1, 0f, z1)); verts.Add(new Vector3(x0, 0f, z1));
                        norms.Add(up); norms.Add(up); norms.Add(up); norms.Add(up);
                        idx.Add(v); idx.Add(v + 2); idx.Add(v + 1);
                        idx.Add(v); idx.Add(v + 3); idx.Add(v + 2);
                    }
                }
                if (verts.Count > 0)
                {
                    var arr = new Godot.Collections.Array();
                    arr.Resize((int)Mesh.ArrayType.Max);
                    arr[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
                    arr[(int)Mesh.ArrayType.Normal] = norms.ToArray();
                    arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
                    oceanMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
                }
                _oceanTexels = oceanTexels;
                GD.Print($"[water] ocean texels={oceanTexels} quads={idx.Count / 6} topoRes={tr} cell={mps:F1}m at y=0");
            }

            // ---- INLAND (rivers/lakes/swamps): per-texel quad at water-surface height ----
            // Rust does not carve beds into the heightmap — the terrain height AT a river/swamp texel IS the
            // water surface, so sample it (+small offset to avoid z-fighting). LAKES, however, are a single
            // flat pool: when FlattenLakes is on, each connected LAKE body is levelled to the mean terrain
            // height of its texels (a real lake surface is flat, not a bumpy terrain-following sheet). Rivers
            // keep following terrain (they flow downhill). Corner heights are averaged from the 4 surrounding
            // texels' surface field so shared corners are identical → no cracks at lake/river junctions.
            {
                var verts = new List<Vector3>();
                var norms = new List<Vector3>();
                var idx = new List<int>();
                int inlandTexels = 0, lakeTexels = 0, lakeBodies = 0;
                const float off = 0.25f;
                const int LakeBit = 65536;
                // Per-texel water-surface field: river/swamp = terrain height; lake = its body's mean.
                var surf = new float[tr * tr];
                var lakeIx = new int[tr * tr];   // -1 = not lake / unvisited; else component index
                System.Array.Fill(lakeIx, -1);
                // Always label lake bodies (needed for the flatten AND for the DebugLakeFlatten measurement);
                // only APPLY the body-mean to the surface field when FlattenLakes is on.
                {
                    var stack = new List<int>();
                    for (int row = 0; row < tr; row++)
                    {
                        int bi = row * tr;
                        for (int col = 0; col < tr; col++)
                        {
                            int s0 = bi + col;
                            if ((_topo[s0] & LakeBit) == 0 || lakeIx[s0] >= 0) continue;
                            // BFS this lake body (4-connectivity), collect texel indices + mean terrain height.
                            stack.Clear(); stack.Add(s0); lakeIx[s0] = lakeBodies;
                            double sum = 0; int cnt = 0;
                            for (int sp = 0; sp < stack.Count; sp++)
                            {
                                int t = stack[sp]; int rr = t / tr, cc = t % tr;
                                sum += SampleTerrain((cc + 0.5f) * mps - half, (rr + 0.5f) * mps - half); cnt++;
                                if (cc > 0)      { int n = t - 1;  if ((_topo[n] & LakeBit) != 0 && lakeIx[n] < 0) { lakeIx[n] = lakeBodies; stack.Add(n); } }
                                if (cc < tr - 1) { int n = t + 1;  if ((_topo[n] & LakeBit) != 0 && lakeIx[n] < 0) { lakeIx[n] = lakeBodies; stack.Add(n); } }
                                if (rr > 0)      { int n = t - tr; if ((_topo[n] & LakeBit) != 0 && lakeIx[n] < 0) { lakeIx[n] = lakeBodies; stack.Add(n); } }
                                if (rr < tr - 1) { int n = t + tr; if ((_topo[n] & LakeBit) != 0 && lakeIx[n] < 0) { lakeIx[n] = lakeBodies; stack.Add(n); } }
                            }
                            float mean = cnt > 0 ? (float)(sum / cnt) : 0f;
                            if (FlattenLakes) for (int sp = 0; sp < stack.Count; sp++) surf[stack[sp]] = mean;
                            lakeBodies++;
                        }
                    }
                }
                // River/swamp texels (and lakes when flattening is off) → terrain height.
                for (int row = 0; row < tr; row++)
                {
                    int bi = row * tr;
                    for (int col = 0; col < tr; col++)
                    {
                        int s0 = bi + col;
                        if ((_topo[s0] & InlandMask) == 0) continue;
                        if (FlattenLakes && lakeIx[s0] >= 0) { lakeTexels++; continue; }   // already set to body mean
                        surf[s0] = SampleTerrain((col + 0.5f) * mps - half, (row + 0.5f) * mps - half);
                    }
                }
                // Corner height = mean surf of the up-to-4 inland texels touching corner (row,col); deterministic
                // so a corner shared by two quads gets the identical value (no cracks). Falls back to terrain.
                float CornerH(int row, int col)
                {
                    float sum = 0f; int cnt = 0;
                    for (int dr = -1; dr <= 0; dr++)
                        for (int dc = -1; dc <= 0; dc++)
                        {
                            int rr = row + dr, cc = col + dc;
                            if (rr < 0 || cc < 0 || rr >= tr || cc >= tr) continue;
                            int t = rr * tr + cc;
                            if ((_topo[t] & InlandMask) == 0) continue;
                            sum += surf[t]; cnt++;
                        }
                    return cnt > 0 ? sum / cnt : SampleTerrain(col * mps - half, row * mps - half);
                }
                for (int row = 0; row < tr; row++)
                {
                    float z0 = row * mps - half, z1 = z0 + mps;
                    int baseIdx = row * tr;
                    for (int col = 0; col < tr; col++)
                    {
                        if ((_topo[baseIdx + col] & InlandMask) == 0) continue;
                        float cx = (col + 0.5f) * mps - half, cz = (row + 0.5f) * mps - half;
                        if (InsideCull(cx, surf[baseIdx + col] + off, cz)) continue;   // river/lake inside a cull volume → no water
                        inlandTexels++;
                        float x0 = col * mps - half, x1 = x0 + mps;
                        int v = verts.Count;
                        verts.Add(new Vector3(x0, CornerH(row, col) + off, z0));
                        verts.Add(new Vector3(x1, CornerH(row, col + 1) + off, z0));
                        verts.Add(new Vector3(x1, CornerH(row + 1, col + 1) + off, z1));
                        verts.Add(new Vector3(x0, CornerH(row + 1, col) + off, z1));
                        norms.Add(up); norms.Add(up); norms.Add(up); norms.Add(up);
                        idx.Add(v); idx.Add(v + 2); idx.Add(v + 1);
                        idx.Add(v); idx.Add(v + 3); idx.Add(v + 2);
                    }
                }
                if (verts.Count > 0)
                {
                    var arr = new Godot.Collections.Array();
                    arr.Resize((int)Mesh.ArrayType.Max);
                    arr[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
                    arr[(int)Mesh.ArrayType.Normal] = norms.ToArray();
                    arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
                    inlandMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
                }
                if (_waterSpreadDbg)
                {
                    // Per-BODY lake spread (not global — the 12 bodies sit at different elevations): when
                    // flattened, every texel of a body shares the body mean → spread ~0; when off, surf =
                    // terrain → spread = that body's terrain relief. River spread is global (unflattened).
                    const int RiverBit = 16384;
                    double lakeSpreadSum = 0; int lakeBodiesMeasured = 0;
                    if (lakeBodies > 0)
                    {
                        var blo = new double[lakeBodies]; var bhi = new double[lakeBodies]; var bn = new int[lakeBodies];
                        for (int i = 0; i < lakeBodies; i++) { blo[i] = 1e30; bhi[i] = -1e30; }
                        for (int t = 0; t < tr * tr; t++)
                        {
                            int b = lakeIx[t]; if (b < 0) continue;
                            blo[b] = System.Math.Min(blo[b], surf[t]); bhi[b] = System.Math.Max(bhi[b], surf[t]); bn[b]++;
                        }
                        for (int b = 0; b < lakeBodies; b++) if (bn[b] > 1) { lakeSpreadSum += bhi[b] - blo[b]; lakeBodiesMeasured++; }
                    }
                    double rlo = 1e30, rhi = -1e30; int rn = 0;
                    for (int t = 0; t < tr * tr; t++) if ((_topo[t] & RiverBit) != 0) { rlo = System.Math.Min(rlo, surf[t]); rhi = System.Math.Max(rhi, surf[t]); rn++; }
                    _dbgLakeSpread = lakeBodiesMeasured > 0 ? lakeSpreadSum / lakeBodiesMeasured : 0; _dbgLakeN = lakeBodiesMeasured;
                    _dbgRiverSpread = rn > 1 ? rhi - rlo : 0; _dbgRiverN = rn;
                }
                _inlandTexels = inlandTexels;
                GD.Print($"[water] inland texels={inlandTexels} quads={idx.Count / 6} (rivers/swamps at terrain height, lakes flattened: {lakeTexels} texels / {lakeBodies} bodies, on={FlattenLakes})");
            }
        }
        else
        {
            GD.Print("[water] no topology blob — no water rendered");
        }
        _waterNode.Mesh = oceanMesh;
        if (_inlandWaterNode != null) _inlandWaterNode.Mesh = inlandMesh;
    }

    // ---- Real terrain textures -----------------------------------------------------------
    // Decode the 8 splat-layer albedo textures (soil/snow/sand/rock/grass/forest/stones/gravel) from the
    // client bundles and bake them into ONE world-space albedo texture (world -> [0,1] over map size),
    // blended per texel by the splat weights. Applied as the terrain material's AlbedoTexture (mesh UV0 =
    // world lookup). Falls back to vertex-color terrain if any layer texture is missing.
    void LoadTerrainTextures()
    {
        _realTerrainTex = false; _realTerrainNrm = false; _realTerrainMask = false;
        if (_splat == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _layerAlbedo = new byte[8][]; _layerAlbedoSize = new int[8];
        int ok = DecodeLayerSet(LayerTexNames, _layerAlbedo, _layerAlbedoSize);
        GD.Print($"terrain tex: decoded {ok}/8 albedo layers in {sw.ElapsedMilliseconds} ms");
        if (ok < 8) { _layerAlbedo = null; return; } // need all 8 for a clean bake
        if (UseSplatShader && BuildTerrainSplatMaterial())
        {
            GD.Print($"terrain tex: splat SHADER mode ON total {sw.ElapsedMilliseconds} ms");
            return; // no bake, no normal/mask decode — the shader composites per-pixel terrain shader
        }
        BakeTerrainFallback(sw);
    }

    // Legacy/baked path: decode normal+mask layer sets and bake splat-composited world-space textures.
    void BakeTerrainFallback(System.Diagnostics.Stopwatch sw)
    {
        if (sw == null) sw = System.Diagnostics.Stopwatch.StartNew();
        // Normals are optional: bake albedo regardless, add relief only if all 8 normal maps resolve.
        _layerNormal = new byte[8][]; _layerNormalSize = new int[8];
        int okN = DecodeLayerSet(LayerNrmNames, _layerNormal, _layerNormalSize);
        if (okN < 8) { _layerNormal = null; GD.Print($"terrain tex: {okN}/8 normal layers (relief off)"); }
        else GD.Print($"terrain tex: decoded {okN}/8 normal layers in {sw.ElapsedMilliseconds} ms");
        // Masks (metal/hm/ao/gloss) are optional: add PBR roughness+AO only if all 8 resolve.
        _layerMask = new byte[8][]; _layerMaskSize = new int[8];
        int okM = DecodeLayerSet(LayerMaskNames, _layerMask, _layerMaskSize);
        if (okM < 8) { _layerMask = null; GD.Print($"terrain tex: {okM}/8 mask layers (PBR off)"); }
        else GD.Print($"terrain tex: decoded {okM}/8 mask layers in {sw.ElapsedMilliseconds} ms");
        BakeTerrainAlbedo();
        _realTerrainTex = _albedoTex != null;
        _realTerrainNrm = _normalTex != null;
        _realTerrainMask = _maskTex != null;
        GD.Print($"terrain tex: bake res={_bakeRes} realTex={_realTerrainTex} realNrm={_realTerrainNrm} realMask={_realTerrainMask} total {sw.ElapsedMilliseconds} ms");
    }

    // ---- Rust terrain splat SHADER (per-pixel GPU compositing, no bake) -------------------------
    // albedo = Σ w_i·tex_i(worldXZ/Tiling_i)·Σ_b biomeW[b]·tint(i,b) (RustMapper RustStandardTerrain parity),
    // plus Rust's per-layer distance UV mix (TerrainConfig UVMixMult/Start/Dist) and blended per-layer normal
    // maps. Layer textures are raw Unity data (row 0 = Unity v 0), sampled at Unity (x, z) = Godot (x, -z).
    ShaderMaterial _terrainSplatMat;
    ImageTexture _splatTex0, _splatTex1, _biomeTex, _alphaTex;

    const string TerrainSplatShader = @"
shader_type spatial;
render_mode cull_disabled;

uniform sampler2D splat0 : filter_linear;
uniform sampler2D splat1 : filter_linear;
uniform sampler2D biome_map : filter_linear;
uniform bool jungle_ch = false;   // map has the Jungle biome layer (WhitesHelpers.cs)
uniform sampler2D alpha_map : filter_linear, hint_default_white;
uniform sampler2D tex0 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex1 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex2 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex3 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex4 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex5 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex6 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D tex7 : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm0 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm1 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm2 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm3 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm4 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm5 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm6 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D nrm7 : filter_linear_mipmap_anisotropic, repeat_enable;
uniform bool use_normals = false;
uniform float tiling[8];
uniform vec3 uvmix[8];   // TerrainConfig per layer: (UVMixMult, UVMixStart, UVMixDist)
uniform vec3 tints[40];
uniform float map_size = 8192.0;
uniform float rough = 0.95;
uniform bool grid_on = false;           // Rust map grid (View > Map Grid)
uniform float grid_cells = 56.0;        // map size / MapHelper cell size (cells per side, fractional)
uniform sampler2D grid_labels : filter_linear_mipmap, repeat_disable, hint_default_transparent;   // grid address atlas (UiStartAndCamera.cs)
uniform float grid_label_on = 0.0;
uniform float grid_label_n = 1.0;
uniform vec2 grid_label_size = vec2(0.42, 0.175);

varying vec3 wpos;

void vertex() {
    wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    // Unity terrain UV frame: u = +X, v = +Z(unity) = -Z(godot).
    TANGENT = normalize(vec3(1.0, 0.0, 0.0) - NORMAL * NORMAL.x);
    BINORMAL = normalize(cross(NORMAL, TANGENT));
}

// Distance UV mix (Rust terrain): far away each layer blends toward a sample at uv*UVMixMult,
// which breaks up visible tiling repetition.
float mixf(int i, float d) { return clamp((d - uvmix[i].y) / max(uvmix[i].z, 0.001), 0.0, 1.0); }

vec4 alb(sampler2D t, int i, vec2 tuv, float d) {   // rgb albedo, a = layer height (TerrainOverlay.cs)
    vec2 uv = tuv / tiling[i];
    vec4 a = texture(t, uv);
    float m = mixf(i, d);
    return m > 0.0 ? mix(a, texture(t, uv * uvmix[i].x), m) : a;
}

vec2 nrm(sampler2D t, int i, vec2 tuv, float d) {
    vec2 uv = tuv / tiling[i];
    vec2 n = texture(t, uv).rg;
    float m = mixf(i, d);
    if (m > 0.0) n = mix(n, texture(t, uv * uvmix[i].x).rg, m);
    return n * 2.0 - 1.0;
}

// Compatibility (OpenGL) lights in sRGB space and samples source_color textures unconverted: the LINEAR tints and
// constants are re-encoded there, else the terrain came out about half as bright as on Forward+ (gfx7).
vec3 lin_tint(vec3 c) {
#if CURRENT_RENDERER == RENDERER_COMPATIBILITY
    return pow(max(c, vec3(0.0)), vec3(1.0 / 2.2));
#else
    return c;
#endif
}

vec3 tint(int l, vec4 bw, float jg) {
    int o = l * 5;
    return lin_tint(tints[o] * bw.r + tints[o + 1] * bw.g + tints[o + 2] * bw.b + tints[o + 3] * bw.a + tints[o + 4] * jg);
}
" + TerrainOverlayGlsl + TerrainDetailGlsl + @"

void fragment() {
    if (detail_cut(wpos)) discard;   // TerrainDetail.cs: drawn by the full-res patch
    vec2 uv = wpos.xz / map_size + 0.5;
    if (texture(alpha_map, uv).r < 0.5) discard;
    vec4 s0 = texture(splat0, uv);
    vec4 s1 = texture(splat1, uv);
    vec4 bw = texture(biome_map, uv);
    float bsum = bw.r + bw.g + bw.b + bw.a;
    float jg;
    if (bsum < 0.001) { bw = jungle_ch ? vec4(0.0) : vec4(0.0, 1.0, 0.0, 0.0); jg = jungle_ch ? 1.0 : 0.0; }   // 5-channel maps: R..A = 0 is pure Jungle
    else jg = max(0.0, 1.0 - bsum);
    float d = distance(CAMERA_POSITION_WORLD, wpos);
    vec2 tuv = vec2(wpos.x, -wpos.z);
    vec3 a = vec3(0.0);
    if (s0.r > 0.002) a += lay(alb(tex0, 0, tuv, d), 0, bw, jg) * s0.r;
    if (s0.g > 0.002) a += lay(alb(tex1, 1, tuv, d), 1, bw, jg) * s0.g;
    if (s0.b > 0.002) a += lay(alb(tex2, 2, tuv, d), 2, bw, jg) * s0.b;
    if (s0.a > 0.002) a += lay(alb(tex3, 3, tuv, d), 3, bw, jg) * s0.a;
    if (s1.r > 0.002) a += lay(alb(tex4, 4, tuv, d), 4, bw, jg) * s1.r;
    if (s1.g > 0.002) a += lay(alb(tex5, 5, tuv, d), 5, bw, jg) * s1.g;
    if (s1.b > 0.002) a += lay(alb(tex6, 6, tuv, d), 6, bw, jg) * s1.b;
    if (s1.a > 0.002) a += lay(alb(tex7, 7, tuv, d), 7, bw, jg) * s1.a;
    float sw = s0.r + s0.g + s0.b + s0.a + s1.r + s1.g + s1.b + s1.a;
    ALBEDO = sw < 0.001 ? lin_tint(vec3(0.106)) : min(a, lin_tint(vec3(0.9)));
    if (grid_on) {
        vec2 gu = vec2(wpos.x / map_size + 0.5, wpos.z / map_size + 0.5) * grid_cells;   // cells from the north-west corner (MapHelper: A0 top-left)
        vec2 gw = fwidth(gu) * 1.5;
        vec2 gl = smoothstep(gw, vec2(0.0), abs(fract(gu + 0.5) - 0.5));
        float line = max(gl.x, gl.y);
        ALBEDO = mix(ALBEDO, vec3(0.02), line * 0.75);
        if (grid_label_on > 0.5) {
            vec2 gc = floor(gu), lp = (fract(gu) - vec2(0.03)) / grid_label_size;
            vec2 ldx = dFdx(gu) / (grid_label_size * grid_label_n), ldy = dFdy(gu) / (grid_label_size * grid_label_n);
            if (gc.x >= 0.0 && gc.y >= 0.0 && gc.x < grid_label_n && gc.y < grid_label_n && lp.x >= 0.0 && lp.y >= 0.0 && lp.x < 1.0 && lp.y < 1.0) {
                vec2 m = textureGrad(grid_labels, (gc + lp) / grid_label_n, ldx, ldy).rg;
                ALBEDO = mix(ALBEDO, vec3(0.01), m.g * 0.8);
                ALBEDO = mix(ALBEDO, vec3(0.92), m.r);
            }
        }
    }
    ROUGHNESS = rough;
    if (use_normals && sw > 0.001) {
        vec2 n = vec2(0.0);
        if (s0.r > 0.002) n += nrm(nrm0, 0, tuv, d) * s0.r;
        if (s0.g > 0.002) n += nrm(nrm1, 1, tuv, d) * s0.g;
        if (s0.b > 0.002) n += nrm(nrm2, 2, tuv, d) * s0.b;
        if (s0.a > 0.002) n += nrm(nrm3, 3, tuv, d) * s0.a;
        if (s1.r > 0.002) n += nrm(nrm4, 4, tuv, d) * s1.r;
        if (s1.g > 0.002) n += nrm(nrm5, 5, tuv, d) * s1.g;
        if (s1.b > 0.002) n += nrm(nrm6, 6, tuv, d) * s1.b;
        if (s1.a > 0.002) n += nrm(nrm7, 7, tuv, d) * s1.a;
        NORMAL_MAP = vec3(n / max(sw, 0.001) * 0.5 + 0.5, 1.0);
        NORMAL_MAP_DEPTH = 1.0;
    }
}
";

    // A square power-of-two image's full mip chain in Godot's layout (2x2 box filter down to 1x1), `ch` bytes a pixel. Plain
    // arrays, so it runs on worker threads (Image.GenerateMipmaps of eight 2048² layers stalled the main thread).
    static byte[] MipChain(byte[] top, int sz, int ch)
    {
        long total = 0; for (int s = sz; ; s = Math.Max(1, s / 2)) { total += (long)s * s * ch; if (s == 1) break; }
        var outp = new byte[total];
        Buffer.BlockCopy(top, 0, outp, 0, sz * sz * ch);
        long src = 0, dst = (long)sz * sz * ch;
        for (int s = sz; s > 1; s /= 2)
        {
            int h = s / 2;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < h; x++)
                {
                    long a = src + ((long)(y * 2) * s + x * 2) * ch, b = a + ch, c = a + (long)s * ch, d = c + ch, o = dst + ((long)y * h + x) * ch;
                    for (int k = 0; k < ch; k++) outp[o + k] = (byte)((outp[a + k] + outp[b + k] + outp[c + k] + outp[d + k] + 2) >> 2);
                }
            src = dst; dst += (long)h * h * ch;
        }
        return outp;
    }

    bool BuildTerrainSplatMaterial()
    {
        if (_layerAlbedo == null || _splat == null || _splatRes < 2) return false;
        try
        {
            var mat = new ShaderMaterial { Shader = new Godot.Shader { Code = TerrainSplatShader } };
            for (int j = 0; j < 8; j++) if (_layerAlbedoSize[j] < 2 || _layerAlbedo[j] == null) return false;
            TerrainLayerHeights();   // (read once here: the workers below only use them)
            // each layer with its height in alpha and its mip chain, made on worker threads; only the textures are made here
            var lay = new (byte[] top, byte[] all)[8];
            System.Threading.Tasks.Parallel.For(0, 8, j =>
            {
                int sz = _layerAlbedoSize[j];
                byte[] d = _layerAlbedo[j];
                if (d.Length > sz * sz * 4) d = d[..(sz * sz * 4)]; // DDS GetData() carries mip chain; CreateFromData wants mip0 only
                var top = TerrainLayerWithHeight(j, d, sz);
                lay[j] = (top, IsPo2(sz) ? MipChain(top, sz, 4) : null);
            });
            for (int j = 0; j < 8; j++)
            {
                int sz = _layerAlbedoSize[j];
                var ld = lay[j].top;
                var img = Image.CreateFromData(sz, sz, lay[j].all != null, Image.Format.Rgba8, lay[j].all ?? ld); // Rust layer albedo bytes are sRGB; source_color sampler converts to linear; a = height (TerrainOverlay.cs)
                var lt = ImageTexture.CreateFromImage(img);
                mat.SetShaderParameter("tex" + j, lt);
                TexCheckNoteLayer(j, lt, ld, sz);   // TexCheck.cs: compared with what the graphics card holds after the load
            }
            var til = new Godot.Collections.Array();
            foreach (float t in LayerTiling) til.Add(t);
            mat.SetShaderParameter("tiling", til);
            var mixes = new Godot.Collections.Array();
            foreach (var u in LayerUvMix) mixes.Add(new Vector3(u[0], u[1], u[2]));
            mat.SetShaderParameter("uvmix", mixes);
            // Per-layer normal maps (optional — albedo-only if any layer is missing).
            try
            {
                var nrms = new Godot.Texture2D[8];
                int okN = 0;
                if (FerriteReady)
                {
                    // FerriteAssets.cs: FGTX layer normals (soil_nrm, …) under Terrain/TextureSource
                    nrms = BuildFerriteNormalTextures(LayerNrmNames);
                    for (int j = 0; j < 8; j++) if (nrms[j] != null) okN++;
                }
                else
                {
                    var found = bundles.FindTexturesByName(new HashSet<string>(LayerNrmNames, StringComparer.OrdinalIgnoreCase));
                    for (int j = 0; j < 8; j++)
                        if (found.TryGetValue(LayerNrmNames[j], out var e) && bundles.Manager.LoadObjectByPathID(e.sf, e.pathID) is ASM2D nt
                            && (nrms[j] = BuildNormalTexture(nt)) != null) okN++;
                }
                if (okN == 8)
                {
                    for (int j = 0; j < 8; j++) mat.SetShaderParameter("nrm" + j, nrms[j]);
                    mat.SetShaderParameter("use_normals", true);
                }
                GD.Print($"terrain tex: {okN}/8 normal layers{(okN == 8 ? "" : " (normals off)")}");
            }
            catch (Exception ne) { GD.Print($"[splat] normal layers skipped: {ne.Message}"); }
            var tints = new Godot.Collections.Array(); // [layer*5 + biome], biome 0..4 = Arid,Temperate,Tundra,Arctic,Jungle — LINEAR space
            for (int l = 0; l < 8; l++)
                for (int b = 0; b < 5; b++)
                    tints.Add(new Vector3(TintLin(BiomeTint[l][b][0]), TintLin(BiomeTint[l][b][1]), TintLin(BiomeTint[l][b][2])));
            mat.SetShaderParameter("tints", tints);
            ApplyTerrainOverlay(mat);   // TerrainOverlay.cs
            TropicTerrain(mat);   // TropicalMap.cs: tropical map
            mat.SetShaderParameter("map_size", _heightSize);
            mat.SetShaderParameter("grid_on", _gridOn);
            mat.SetShaderParameter("grid_cells", GridShaderCells);
            _terrainSplatMat = mat;
            if (!UpdateShaderTerrainTextures()) { _terrainSplatMat = null; return false; }
            return true;
        }
        catch (Exception e) { GD.Print($"[splat] shader build failed: {e.Message}"); _terrainSplatMat = null; return false; }
    }

    // Re-pack splat (2×RGBA8), biome (RGBA8) and alpha (L8) planar byte maps into shader uniforms.
    // Called at build and after every paint/region op (cheap: ~100 ms at 2048²).
    bool UpdateShaderTerrainTextures()
    {
        if (_terrainSplatMat == null || _splat == null || _splatRes < 2) return false;
        int sr = _splatRes, plane = sr * sr;
        var d0 = new byte[plane * 4]; var d1 = new byte[plane * 4];
        for (int idx = 0; idx < plane; idx++)
        {
            int o = idx * 4;
            d0[o] = _splat[idx]; d0[o + 1] = _splat[plane + idx]; d0[o + 2] = _splat[2 * plane + idx]; d0[o + 3] = _splat[3 * plane + idx];
            d1[o] = _splat[4 * plane + idx]; d1[o + 1] = _splat[5 * plane + idx]; d1[o + 2] = _splat[6 * plane + idx]; d1[o + 3] = _splat[7 * plane + idx];
        }
        _shSplat0 = d0; _shSplat1 = d1; _shBiome = null;
        var t0 = ImageTexture.CreateFromImage(Image.CreateFromData(sr, sr, false, Image.Format.Rgba8, d0));
        var t1 = ImageTexture.CreateFromImage(Image.CreateFromData(sr, sr, false, Image.Format.Rgba8, d1));
        if (t0 == null || t1 == null) return false;
        _terrainSplatMat.SetShaderParameter("splat0", t0); _splatTex0 = t0;
        _terrainSplatMat.SetShaderParameter("splat1", t1); _splatTex1 = t1;
        if (_biomeMap?.data != null && _biomeRes >= 2)
        {
            int br = _biomeRes, bp = br * br; var bd = new byte[bp * 4];
            int chans = System.Math.Min(4, _biomeChannels); // planar Arid,Temperate,Tundra,Arctic (Jungle ch4 = 1-sum, computed in shader)
            for (int idx = 0; idx < bp; idx++)
            {
                int o = idx * 4;
                for (int c = 0; c < chans; c++) bd[o + c] = _biomeMap.data[c * bp + idx];
            }
            var bt = ImageTexture.CreateFromImage(Image.CreateFromData(br, br, false, Image.Format.Rgba8, bd));
            if (bt != null) { _terrainSplatMat.SetShaderParameter("biome_map", bt); _biomeTex = bt; _shBiome = bd; }
            _terrainSplatMat.SetShaderParameter("jungle_ch", _biomeChannels >= 5);   // WhitesHelpers.cs: pure-Jungle texels were drawn as Temperate
        }
        if (_alphaMap?.data != null && _alphaRes >= 2)
        {
            var at = ImageTexture.CreateFromImage(Image.CreateFromData(_alphaRes, _alphaRes, false, Image.Format.L8, (byte[])_alphaMap.data.Clone()));
            if (at != null) { _terrainSplatMat.SetShaderParameter("alpha_map", at); _alphaTex = at; }
        }
        SyncTerrainLayerMats();   // cliff/rock terrain-layer passes share these textures
        return true;
    }

    // Packed copies of the shader textures, so a brush stroke only re-packs the texels it touched.
    byte[] _shSplat0, _shSplat1, _shBiome;

    // Re-pack the world rect [wx0,wx1]×[wz0,wz1] of the splat / biome / alpha maps into the shader textures.
    // Falls back to the full re-pack when the cached copies don't match the current maps.
    bool UpdateShaderTerrainTexturesRect(float wx0, float wx1, float wz0, float wz1)
    {
        if (_terrainSplatMat == null || _splat == null || _splatRes < 2) return false;
        int sr = _splatRes, plane = sr * sr;
        if (_shSplat0 == null || _shSplat0.Length != plane * 4 || _splatTex0 == null || _splatTex1 == null) return UpdateShaderTerrainTextures();
        float half = _heightSize * 0.5f;
        void Rect(int res, float size, out int c0, out int c1, out int r0, out int r1)
        {
            float mps = size / res, h = size * 0.5f;
            c0 = System.Math.Clamp((int)((wx0 + h) / mps) - 1, 0, res - 1); c1 = System.Math.Clamp((int)((wx1 + h) / mps) + 1, 0, res - 1);
            r0 = System.Math.Clamp((int)((wz0 + h) / mps) - 1, 0, res - 1); r1 = System.Math.Clamp((int)((wz1 + h) / mps) + 1, 0, res - 1);
        }
        Rect(sr, _splatSize, out int sc0, out int sc1, out int sr0, out int sr1);
        if (sc1 < sc0 || sr1 < sr0) return true;
        for (int row = sr0; row <= sr1; row++)
            for (int col = sc0; col <= sc1; col++)
            {
                int idx = row * sr + col, o = idx * 4;
                _shSplat0[o] = _splat[idx]; _shSplat0[o + 1] = _splat[plane + idx]; _shSplat0[o + 2] = _splat[2 * plane + idx]; _shSplat0[o + 3] = _splat[3 * plane + idx];
                _shSplat1[o] = _splat[4 * plane + idx]; _shSplat1[o + 1] = _splat[5 * plane + idx]; _shSplat1[o + 2] = _splat[6 * plane + idx]; _shSplat1[o + 3] = _splat[7 * plane + idx];
            }
        _splatTex0.Update(Image.CreateFromData(sr, sr, false, Image.Format.Rgba8, _shSplat0));
        _splatTex1.Update(Image.CreateFromData(sr, sr, false, Image.Format.Rgba8, _shSplat1));
        if (_biomeMap?.data != null && _biomeRes >= 2 && _biomeTex != null && _shBiome != null && _shBiome.Length == _biomeRes * _biomeRes * 4)
        {
            int br = _biomeRes, bp = br * br, chans = System.Math.Min(4, _biomeChannels);
            Rect(br, _heightSize, out int bc0, out int bc1, out int br0, out int br1);
            for (int row = br0; row <= br1; row++)
                for (int col = bc0; col <= bc1; col++)
                {
                    int idx = row * br + col, o = idx * 4;
                    for (int c = 0; c < chans; c++) _shBiome[o + c] = _biomeMap.data[c * bp + idx];
                }
            _biomeTex.Update(Image.CreateFromData(br, br, false, Image.Format.Rgba8, _shBiome));
        }
        if (_alphaMap?.data != null && _alphaRes >= 2 && _alphaTex is ImageTexture at)
            at.Update(Image.CreateFromData(_alphaRes, _alphaRes, false, Image.Format.L8, _alphaMap.data));
        return true;
    }

    // Live preview of a held paint stroke: the touched world rect is pushed to the terrain textures a few
    // times a second (the stroke commit still does the final refresh).
    float _lpX0 = float.MaxValue, _lpX1 = float.MinValue, _lpZ0 = float.MaxValue, _lpZ1 = float.MinValue;
    double _lpNext;
    void MarkLivePaint(float wx, float wz, float r)
    {
        _lpX0 = System.Math.Min(_lpX0, wx - r); _lpX1 = System.Math.Max(_lpX1, wx + r);
        _lpZ0 = System.Math.Min(_lpZ0, wz - r); _lpZ1 = System.Math.Max(_lpZ1, wz + r);
    }
    void FlushLivePaint(bool force)
    {
        if (_lpX0 > _lpX1) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (!force && now < _lpNext) return;
        _lpNext = now + 0.1;
        float x0 = _lpX0, x1 = _lpX1, z0 = _lpZ0, z1 = _lpZ1;
        _lpX0 = _lpZ0 = float.MaxValue; _lpX1 = _lpZ1 = float.MinValue;
        RebakeAlbedoRect(x0, x1, z0, z1);
    }

    void ApplyTerrainChunkMaterial()
    {
        if (_chunks == null) return;
        Godot.Material mat = _layerViewOn ? (Godot.Material)_terrainMat : (_terrainSplatMat != null ? (Godot.Material)_terrainSplatMat : _terrainMat);
        foreach (var c in _chunks) if (c != null) c.MaterialOverride = mat;
        SyncTerrainLayerMats();
    }

    public void SetUseSplatShader(bool on)
    {
        if (UseSplatShader == on) return;
        UseSplatShader = on; SavePrefs();
        if (on && _layerAlbedo != null && BuildTerrainSplatMaterial())
            GD.Print("[splat] shader mode ON");
        else
        {
            _terrainSplatMat = null;
            if (_layerAlbedo != null && _albedoBake == null) BakeTerrainFallback(null);
            ApplyBakedToTerrainMat();
            GD.Print("[splat] shader mode OFF (baked-texture fallback)");
        }
        ApplyTerrainChunkMaterial();
    }

    // Assign the baked albedo/normal/mask textures to the fallback StandardMaterial3D (baked path + layer views).
    void ApplyBakedToTerrainMat()
    {
        if (_terrainMat == null) return;
        if (_realTerrainTex)
        {
            _terrainMat.AlbedoTexture = _albedoTex;
            _terrainMat.AlbedoTextureForceSrgb = false; // the bake is already sRGB-encoded (LinToSrgb); forcing converted it twice (dark, grey)
            _terrainMat.VertexColorUseAsAlbedo = false;
            // Alpha-map-driven transparency: opaque everywhere EXCEPT where the alpha map carves
            // (alpha 0). AlphaScissor discards those fragments in the opaque pipeline — no blend-sort artifacts.
            _terrainMat.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            _terrainMat.AlphaScissorThreshold = 0.5f;
        }
        else
        {
            _terrainMat.VertexColorUseAsAlbedo = true;
        }
        if (_realTerrainNrm)
        {
            _terrainMat.NormalEnabled = true;
            _terrainMat.NormalTexture = _normalTex;
            // Default NormalTextureType = Depth (tangent-space, no parallax) — relief comes from the normal itself.
        }
        if (_realTerrainMask)
        {
            // PBR from the metal/hm/ao/gloss mask bake: roughness from A (1-gloss), AO from B.
            // Metallic left off — natural terrain is non-metal and a metallic channel risks specular artifacts.
            _terrainMat.Roughness = 1.0f; // scalar multiplies the texture channel → 1.0 lets the texture fully drive it
            _terrainMat.RoughnessTexture = _maskTex;
            _terrainMat.RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Alpha;
            _terrainMat.AOEnabled = true;
            _terrainMat.AOTexture = _maskTex;
            _terrainMat.AOTextureChannel = BaseMaterial3D.TextureChannel.Blue;
        }
    }

    // Resolve+decode a set of 8 named textures (by m_Name) into RGBA8 byte[] per layer. Returns count decoded.
    int DecodeLayerSet(string[] names, byte[][] dst, int[] dstSize)
    {
        if (FerriteReady) return FerriteDecodeLayerSet(names, dst, dstSize);   // FerriteAssets.cs: GpuTexture assets by name
        var set = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var found = bundles.FindTexturesByName(set);
        int ok = 0;
        for (int j = 0; j < 8; j++)
        {
            if (!found.TryGetValue(names[j], out var e)) continue;
            if (bundles.Manager.LoadObjectByPathID(e.sf, e.pathID) is not ASM2D t2) continue;
            byte[] raw; try { raw = t2.image_data?.GetData(); } catch { continue; }
            if (raw == null || raw.Length == 0) continue;
            int w = t2.m_Width, h = t2.m_Height;
            if (w <= 0 || h <= 0 || w > 4096 || h > 4096 || w != h) continue;
            byte[] dds = DdsBuilder.BuildCompressed(w, h, t2.m_MipCount, (int)t2.m_TextureFormat, raw);
            if (dds == null) continue;
            var img = new Image();
            if (DdsLoad(img, dds) != Error.Ok) continue;
            img.Decompress();
            if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
            GfxCapLayer(img);   // GraphicsSettings.cs terrain textures
            dst[j] = img.GetData(); dstSize[j] = img.GetWidth(); ok++;
        }
        return ok;
    }

    void BakeTerrainAlbedo()
    {
        int br = _terrainBakeRes > 0 ? _terrainBakeRes : 2048;
        _bakeRes = br;
        _albedoBake = new byte[br * br * 4];
        bool wantNrm = _layerNormal != null;
        _normalBake = wantNrm ? new byte[br * br * 4] : null;
        bool wantMask = _layerMask != null;
        _maskBake = wantMask ? new byte[br * br * 4] : null;
        // Row-parallel: BakeTexel is pure (read-only inputs, disjoint outputs). ~8-16× faster bake,
        // which makes the 4096 default affordable (loading bar covers it).
        System.Threading.Tasks.Parallel.For(0, br, bj => { for (int bi = 0; bi < br; bi++) BakeTexel(bi, bj); });
        var img = Image.CreateFromData(br, br, false, Image.Format.Rgba8, _albedoBake);
        img?.GenerateMipmaps();   // Po2 bake → mipmaps for the anisotropic terrain sampler (kills distant shimmer)
        _albedoTex = img == null ? null : ImageTexture.CreateFromImage(img);
        if (wantNrm)
        {
            var nimg = Image.CreateFromData(br, br, false, Image.Format.Rgba8, _normalBake);
            nimg?.GenerateMipmaps();
            _normalTex = nimg == null ? null : ImageTexture.CreateFromImage(nimg);
        }
        if (wantMask)
        {
            var mimg = Image.CreateFromData(br, br, false, Image.Format.Rgba8, _maskBake);
            mimg?.GenerateMipmaps();
            _maskTex = mimg == null ? null : ImageTexture.CreateFromImage(mimg);
        }
    }

    // Alpha map (byte 0..255) sampled at a world position → terrain albedo alpha. 255=opaque, 0=carved/transparent.
    // Returns 255 when there is no alpha map so terrain stays fully opaque by default.
    byte AlphaAt(float wx, float wz)
    {
        if (_alphaMap?.data == null || _alphaRes < 2) return 255;
        float ahalf = _heightSize * 0.5f, amps = _heightSize / (float)_alphaRes;
        int ac = (int)System.Math.Round((wx + ahalf) / amps); ac = ac < 0 ? 0 : ac >= _alphaRes ? _alphaRes - 1 : ac;
        int ar = (int)System.Math.Round((wz + ahalf) / amps); ar = ar < 0 ? 0 : ar >= _alphaRes ? _alphaRes - 1 : ar;
        return _alphaMap.data[ar * _alphaRes + ac];
    }

    // Recompute one bake texel from the current _splat + decoded layer albedos (and normals if present).
    void BakeTexel(int bi, int bj)
    {
        int br = _bakeRes, sr = _splatRes, plane = sr * sr;
        float half = _heightSize * 0.5f;
        float wz = -half + (bj + 0.5f) * _heightSize / br;
        float wx = -half + (bi + 0.5f) * _heightSize / br;
        float sum = 0;
        Span<float> wgt = stackalloc float[8];
        // Bilinear splat weights (Unity samples alphamaps bilinearly; nearest gave 2 m stair-steps).
        float sfx = (wx + half) / _splatSize * sr - 0.5f, sfy = (wz + half) / _splatSize * sr - 0.5f;
        int six0 = (int)System.Math.Floor(sfx), siy0 = (int)System.Math.Floor(sfy);
        float sfxT = sfx - six0, sfyT = sfy - siy0;
        int six1 = six0 + 1, siy1 = siy0 + 1;
        six0 = six0 < 0 ? 0 : six0 >= sr ? sr - 1 : six0; six1 = six1 < 0 ? 0 : six1 >= sr ? sr - 1 : six1;
        siy0 = siy0 < 0 ? 0 : siy0 >= sr ? sr - 1 : siy0; siy1 = siy1 < 0 ? 0 : siy1 >= sr ? sr - 1 : siy1;
        for (int j = 0; j < 8; j++)
        {
            int p0 = j * plane;
            float v = BilinearByte(_splat, p0 + siy0 * sr + six0, p0 + siy0 * sr + six1, p0 + siy1 * sr + six0, p0 + siy1 * sr + six1, sfxT, sfyT);
            wgt[j] = v; sum += v;
        }
        int o = (bj * br + bi) * 4;
        bool wantNrm = _normalBake != null;
        bool wantMask = _maskBake != null;
        if (sum < 0.001f)
        {
            _albedoBake[o] = 90; _albedoBake[o + 1] = 90; _albedoBake[o + 2] = 90; _albedoBake[o + 3] = AlphaAt(wx, wz);
            if (wantNrm) { _normalBake[o] = 128; _normalBake[o + 1] = 128; _normalBake[o + 2] = 255; _normalBake[o + 3] = 255; }
            if (wantMask) { _maskBake[o] = 0; _maskBake[o + 1] = 0; _maskBake[o + 2] = 255; _maskBake[o + 3] = 230; } // metal0 ao1 rough0.9
            return;
        }
        float r = 0, g = 0, b = 0;
        float nx = 0, ny = 0, nz = 0;
        float metal = 0, ao = 0, gloss = 0;
        // biome weights (raw bytes/255, NOT renormalized; jungle = 1−sum, shader L359).
        BiomeWeights(wx, wz, out float bw0, out float bw1, out float bw2, out float bw3, out float bw4);
        for (int j = 0; j < 8; j++)
        {
            if (wgt[j] <= 0f) continue;
            float wt = wgt[j] / sum;
            SampleLayer(j, wx, wz, out float lr, out float lg, out float lb);
            if (UseSplatPalette)
            {
                // Legacy look: hue from the palette, brightness detail from the decoded texture (sRGB space).
                var pal = LayerPalette[j];
                float luma = 0.299f * lr + 0.587f * lg + 0.114f * lb;
                float f = 1f - PaletteDetail + PaletteDetail * 2f * luma; // ~0.05..1.9 at luma 0..0.95
                if (f < 0.35f) f = 0.35f; else if (f > 1.6f) f = 1.6f;
                r += pal[0] * f * wt; g += pal[1] * f * wt; b += pal[2] * f * wt;
            }
            else
            {
                // RustStandardTerrain.shader L428-436: linear-space Σ w·tex·tint, tint = Σ biomeW·SplatColor (sRGB→linear).
                var tt = BiomeTint[j];
                float tsr = bw0 * tt[0][0] + bw1 * tt[1][0] + bw2 * tt[2][0] + bw3 * tt[3][0] + bw4 * tt[4][0];
                float tsg = bw0 * tt[0][1] + bw1 * tt[1][1] + bw2 * tt[2][1] + bw3 * tt[3][1] + bw4 * tt[4][1];
                float tsb = bw0 * tt[0][2] + bw1 * tt[1][2] + bw2 * tt[2][2] + bw3 * tt[3][2] + bw4 * tt[4][2];
                r += SrgbToLin(lr) * TintLin(tsr) * wt;
                g += SrgbToLin(lg) * TintLin(tsg) * wt;
                b += SrgbToLin(lb) * TintLin(tsb) * wt;
            }

            if (wantNrm)
            {
                SampleLayerNrm(j, wx, wz, out float dr, out float dg, out float db);
                nx += (dr * 2f - 1f) * wt; ny += (dg * 2f - 1f) * wt; nz += (db * 2f - 1f) * wt;
            }
            if (wantMask)
            {
                SampleLayerMask(j, wx, wz, out float mm, out float aa, out float gg);
                metal += mm * wt; ao += aa * wt; gloss += gg * wt;
            }
        }
        if (UseSplatPalette)
        {
            _albedoBake[o] = (byte)(r * 255f < 0 ? 0 : r * 255f > 255 ? 255 : r * 255f);
            _albedoBake[o + 1] = (byte)(g * 255f < 0 ? 0 : g * 255f > 255 ? 255 : g * 255f);
            _albedoBake[o + 2] = (byte)(b * 255f < 0 ? 0 : b * 255f > 255 ? 255 : b * 255f);
        }
        else
        {
            // Encode the linear-space accumulation once (shader writes o.Albedo after a single encode).
            _albedoBake[o] = (byte)(LinToSrgb(r) * 255f);
            _albedoBake[o + 1] = (byte)(LinToSrgb(g) * 255f);
            _albedoBake[o + 2] = (byte)(LinToSrgb(b) * 255f);
        }
        _albedoBake[o + 3] = AlphaAt(wx, wz);
        if (wantNrm)
        {
            float len = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-5f) { nx = 0; ny = 0; nz = 1; } else { nx /= len; ny /= len; nz /= len; }
            float ur = nx * 0.5f + 0.5f, ug = ny * 0.5f + 0.5f, ub = nz * 0.5f + 0.5f;
            _normalBake[o] = (byte)(ur * 255f); _normalBake[o + 1] = (byte)(ug * 255f); _normalBake[o + 2] = (byte)(ub * 255f); _normalBake[o + 3] = 255;
        }
        if (wantMask)
        {
            // Pack: R=metallic (unused by material), G=0, B=ambient occlusion, A=roughness (1-gloss).
            float rough = 1f - gloss; rough = rough < 0 ? 0 : rough > 1 ? 1 : rough;
            float aoC = ao < 0 ? 0 : ao > 1 ? 1 : ao;
            _maskBake[o] = (byte)(metal * 255f); _maskBake[o + 1] = 0; _maskBake[o + 2] = (byte)(aoC * 255f); _maskBake[o + 3] = (byte)(rough * 255f);
        }
    }

    // Bilinear lerp of 4 byte samples (indices precomputed, same plane) → 0..1.
    static float BilinearByte(byte[] d, int i00, int i01, int i10, int i11, float tx, float ty)
    {
        float a = d[i00], b = d[i01], c = d[i10], e = d[i11];
        return (a + (b - a) * tx + ((c + (e - c) * tx) - a) * ty) / 255f;
    }

    // Bilinear 4-channel biome weights at world (wx,wz), same planar-byte layout/orientation as splat.
    // Shader parity: raw bytes/255, NOT renormalized; jungle weight = 1−(R+G+B+A) clamped ≥0 (Terrain_Biome1 ignored).
    void BiomeWeights(float wx, float wz, out float w0, out float w1, out float w2, out float w3, out float w4)
    {
        if (_biomeMap?.data == null || _biomeRes < 2)
        {
            w0 = 0; w1 = 1; w2 = 0; w3 = 0; w4 = 0;   // no biome data → Temperate
            return;
        }
        int br2 = _biomeRes, plane2 = br2 * br2;
        float half2 = _heightSize * 0.5f;
        float fx = (wx + half2) / _heightSize * br2 - 0.5f, fy = (wz + half2) / _heightSize * br2 - 0.5f;
        int x0 = (int)System.Math.Floor(fx), y0 = (int)System.Math.Floor(fy);
        float tx = fx - x0, ty = fy - y0;
        int x1 = x0 + 1, y1 = y0 + 1;
        x0 = x0 < 0 ? 0 : x0 >= br2 ? br2 - 1 : x0; x1 = x1 < 0 ? 0 : x1 >= br2 ? br2 - 1 : x1;
        y0 = y0 < 0 ? 0 : y0 >= br2 ? br2 - 1 : y0; y1 = y1 < 0 ? 0 : y1 >= br2 ? br2 - 1 : y1;
        var d = _biomeMap.data;
        w0 = BilinearByte(d, y0 * br2 + x0, y0 * br2 + x1, y1 * br2 + x0, y1 * br2 + x1, tx, ty);
        w1 = BilinearByte(d, plane2 + y0 * br2 + x0, plane2 + y0 * br2 + x1, plane2 + y1 * br2 + x0, plane2 + y1 * br2 + x1, tx, ty);
        w2 = BilinearByte(d, 2 * plane2 + y0 * br2 + x0, 2 * plane2 + y0 * br2 + x1, 2 * plane2 + y1 * br2 + x0, 2 * plane2 + y1 * br2 + x1, tx, ty);
        w3 = BilinearByte(d, 3 * plane2 + y0 * br2 + x0, 3 * plane2 + y0 * br2 + x1, 3 * plane2 + y1 * br2 + x0, 3 * plane2 + y1 * br2 + x1, tx, ty);
        w4 = 1f - (w0 + w1 + w2 + w3); if (w4 < 0f) w4 = 0f;
    }

    // Biome splat colours are plain sRGB multipliers. (They used to be doubled to make up for the terrain being
    // lit by ambient light only — its triangles faced down; with real sun light the doubled tint was far too bright.)
    static float TintLin(float t) => Mathf.Pow(Mathf.Max(0f, t), 2.2f);
    static float SrgbToLin(float c) => c <= 0.04045f ? c / 12.92f : Mathf.Pow((c + 0.055f) / 1.055f, 2.4f);
    static float LinToSrgb(float c)
    {
        if (c < 0f) c = 0f; else if (c > 1f) c = 1f;
        return c <= 0.0031308f ? c * 12.92f : 1.055f * Mathf.Pow(c, 1f / 2.4f) - 0.055f;
    }

    // Sample layer j's decoded albedo at world (wx,wz) with per-layer tiling, wrapped, BILINEAR (GPU parity).
    void SampleLayer(int j, float wx, float wz, out float r, out float g, out float b)
    {
        var px = _layerAlbedo[j]; int sz = _layerAlbedoSize[j];
        float tile = LayerTiling[j];
        float fx = wx / tile * sz - 0.5f, fy = wz / tile * sz - 0.5f;
        int x0 = (int)System.Math.Floor(fx), y0 = (int)System.Math.Floor(fy);
        float tx = fx - x0, ty = fy - y0;
        int x0w = ((x0 % sz) + sz) % sz, x1w = (((x0 + 1) % sz) + sz) % sz;
        int y0w = ((y0 % sz) + sz) % sz, y1w = (((y0 + 1) % sz) + sz) % sz;
        int o00 = (y0w * sz + x0w) * 4, o01 = (y0w * sz + x1w) * 4, o10 = (y1w * sz + x0w) * 4, o11 = (y1w * sz + x1w) * 4;
        r = Bilinear4(px, o00, o01, o10, o11, tx, ty, 0);
        g = Bilinear4(px, o00, o01, o10, o11, tx, ty, 1);
        b = Bilinear4(px, o00, o01, o10, o11, tx, ty, 2);
    }

    // Bilinear of 4 RGBA8 pixel offsets, channel ch (0..2), → 0..1.
    static float Bilinear4(byte[] px, int o00, int o01, int o10, int o11, float tx, float ty, int ch)
    {
        float a = px[o00 + ch], b = px[o01 + ch], c = px[o10 + ch], e = px[o11 + ch];
        return (a + (b - a) * tx + ((c + (e - c) * tx) - a) * ty) / 255f;
    }

    // Sample layer j's decoded tangent-space normal at world (wx,wz) with the SAME tiling as its albedo.
    void SampleLayerNrm(int j, float wx, float wz, out float r, out float g, out float b)
    {
        var px = _layerNormal[j]; int sz = _layerNormalSize[j];
        float tile = LayerTiling[j];
        float fx = wx / tile * sz - 0.5f, fy = wz / tile * sz - 0.5f;
        int x0 = (int)System.Math.Floor(fx), y0 = (int)System.Math.Floor(fy);
        float tx = fx - x0, ty = fy - y0;
        int x0w = ((x0 % sz) + sz) % sz, x1w = (((x0 + 1) % sz) + sz) % sz;
        int y0w = ((y0 % sz) + sz) % sz, y1w = (((y0 + 1) % sz) + sz) % sz;
        int o00 = (y0w * sz + x0w) * 4, o01 = (y0w * sz + x1w) * 4, o10 = (y1w * sz + x0w) * 4, o11 = (y1w * sz + x1w) * 4;
        // Unity normal maps pack x = R·A, y = G (DecodeNormalImage); raw R/B tilted every baked normal toward +x (gfx7).
        float nx = Bilinear4(px, o00, o01, o10, o11, tx, ty, 0) * Bilinear4(px, o00, o01, o10, o11, tx, ty, 3) * 2f - 1f;
        float ny = Bilinear4(px, o00, o01, o10, o11, tx, ty, 1) * 2f - 1f;
        float nz = (float)System.Math.Sqrt(System.Math.Max(0f, 1f - nx * nx - ny * ny));
        r = nx * 0.5f + 0.5f; g = ny * 0.5f + 0.5f; b = nz * 0.5f + 0.5f;
    }

    // Sample layer j's metal/hm/ao/gloss mask at world (wx,wz) with the SAME tiling as its albedo.
    // Channel packing (per texture name): R=metal, G=heightmap, B=ao, A=gloss. Returns metal, ao, gloss.
    void SampleLayerMask(int j, float wx, float wz, out float metal, out float ao, out float gloss)
    {
        var px = _layerMask[j]; int sz = _layerMaskSize[j];
        float tile = LayerTiling[j];
        int tx = (int)System.Math.Floor(wx / tile * sz); tx = ((tx % sz) + sz) % sz;
        int ty = (int)System.Math.Floor(wz / tile * sz); ty = ((ty % sz) + sz) % sz;
        int o = (ty * sz + tx) * 4;
        metal = px[o] / 255f; ao = px[o + 2] / 255f; gloss = px[o + 3] / 255f;
    }

    // After a paint stroke, recompute the bake texels under the brush and refresh the texture.
    void RebakeAlbedoWorld(float wx, float wz, float radius)
        => RebakeAlbedoRect(wx - radius, wx + radius, wz - radius, wz + radius);

    void RebakeAlbedoRect(float wx0, float wx1, float wz0, float wz1)
    {
        if (_terrainSplatMat != null) { UpdateShaderTerrainTexturesRect(wx0, wx1, wz0, wz1); return; } // shader reads live byte maps — re-pack the touched rect
        if (!_realTerrainTex || _albedoTex == null) return;
        int br = _bakeRes; float half = _heightSize * 0.5f;
        int bi0 = (int)((wx0 + half) / _heightSize * br), bi1 = (int)((wx1 + half) / _heightSize * br);
        int bj0 = (int)((wz0 + half) / _heightSize * br), bj1 = (int)((wz1 + half) / _heightSize * br);
        bi0 = System.Math.Max(0, bi0); bj0 = System.Math.Max(0, bj0);
        bi1 = System.Math.Min(br - 1, bi1); bj1 = System.Math.Min(br - 1, bj1);
        for (int bj = bj0; bj <= bj1; bj++)
            for (int bi = bi0; bi <= bi1; bi++)
                BakeTexel(bi, bj);
        var img = Image.CreateFromData(br, br, false, Image.Format.Rgba8, _albedoBake);
        if (img != null) { img.GenerateMipmaps(); _albedoTex.Update(img); }
        if (_normalTex != null && _normalBake != null)
        {
            var nimg = Image.CreateFromData(br, br, false, Image.Format.Rgba8, _normalBake);
            if (nimg != null) { nimg.GenerateMipmaps(); _normalTex.Update(nimg); }
        }
        if (_maskTex != null && _maskBake != null)
        {
            var mimg = Image.CreateFromData(br, br, false, Image.Format.Rgba8, _maskBake);
            if (mimg != null) { mimg.GenerateMipmaps(); _maskTex.Update(mimg); }
        }
    }

    // Rebake the world region covered by a chunk rect (i = Z chunks, j = X chunks) — used by PaintOp undo/redo.
    void RebakeChunkWorldRect(int imin, int imax, int jmin, int jmax)
    {
        if (!_realTerrainTex && _terrainSplatMat == null) return;
        float mpsH = _heightSize / (float)(_heightRes - 1), h0 = _heightSize * 0.5f; int sc = Step * Chunk;
        RebakeAlbedoRect(-h0 + jmin * sc * mpsH, -h0 + (jmax + 1) * sc * mpsH, -h0 + imin * sc * mpsH, -h0 + (imax + 1) * sc * mpsH);
    }

}
