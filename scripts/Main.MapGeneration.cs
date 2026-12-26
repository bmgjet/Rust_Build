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
    // ---- Procedural terrain generation (Rust client RustNative.dll generators) ----
    // Rust client generator: generate_height with the game's parameter defaults
    // (tiers 0.3/0.3/0.4, biomes arid/temperate/tundra/arctic 0.4/0.15/0.15/0.3), same
    // seed→height-range derivation ; same position/size semantics
    // (pos = (-size/2,-500,-size/2), size = (worldSize,1000,worldSize), Unity space).
    static int SeedRange(ref uint seed, int min, int max) { SeedXor(ref seed); return min + (int)(seed % (uint)(max - min)); }
    static int SeedSign(ref uint seed) { SeedXor(ref seed); return (seed & 1) != 0 ? -1 : 1; }
    static void SeedXor(ref uint x) { x ^= x << 13; x ^= x >> 17; x ^= x << 5; }

    unsafe void GenerateTerrainRust(uint seed)
    {
        if (_heightRaw == null) { GD.Print("[gen] no terrain loaded"); return; }
        RustNative.ClientRoot = ClientRoot;
        if (!RustNative.EnsureLoaded()) { GD.Print($"[gen] terrain generator not available (needs {System.IO.Path.Combine(ClientRoot, "RustClient_Data", "Plugins", "x86_64", "RustNative.dll")})"); return; }
        int res = _heightRes;
        float worldSize = _heightSize;
        // height range derivation (same seed drives it)
        uint s2 = seed;
        float minH = SeedRange(ref s2, 0, 4) * 90f;
        float maxH = minH + SeedRange(ref s2, -45, 46) + SeedSign(ref s2) * 90f;
        var pos = new RustNative.Vec3F(-worldSize * 0.5f, -500f, -worldSize * 0.5f);
        var size = new RustNative.Vec3F(worldSize, 1000f, worldSize);
        var before = (short[])_heightRaw.Clone();
        var buf = new short[res * res];   // zeroed, like ProceduralComponent.PreProcess clone
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            fixed (short* pbuf = buf)
                RustNative.GenerateHeight(pbuf, res, pos, size, seed, minH, 0.3f, 0.3f, 0.4f, maxH, 0.4f, 0.15f, 0.15f, 0.3f);
        }
        catch (Exception e) { GD.Print($"[gen] native call failed: {e.Message}"); return; }
        // Pipeline order: height -> biome -> topology -> splat.
        // Blob layouts : biome = byte[5*br^2] planar (k*br+z)*br+i;
        // topology = raw little-endian int32[tr^2] bitmask; splat = byte[8*sr^2] planar (= editor _splat).
        var biomeMap = _world?.maps.Find(mm => mm.name == "biome");
        var topoMap = _world?.maps.Find(mm => mm.name == "topology");
        int br = 0, tr = 0, sr = _splatRes;
        byte[] biomeBuf = null, splatBuf = null; int[] topoBuf = null;
        if (biomeMap?.data != null)
        {
            br = (int)System.Math.Round(System.Math.Sqrt(biomeMap.data.Length / 5.0));
            if (br * br * 5 != biomeMap.data.Length) br = (int)System.Math.Round(System.Math.Sqrt(biomeMap.data.Length / 4.0));
            if (br < 256) br = 2048;   // WC-import placeholder -> standard Rust biome resolution
            biomeBuf = new byte[br * br * 5];
        }
        if (topoMap?.data != null && biomeBuf != null)
        {
            tr = (int)System.Math.Round(System.Math.Sqrt(topoMap.data.Length / 4.0));
            if (tr * tr * 4 != topoMap.data.Length || tr < 256) tr = 2048;
            topoBuf = new int[tr * tr];
        }
        if (biomeBuf != null && topoBuf != null && _splat != null && sr > 0) splatBuf = new byte[sr * sr * 8];
        byte[] biomeOld = biomeMap?.data?.ToArray();
        byte[] topoOld = topoMap?.data?.ToArray();
        byte[] splatOld = _splat?.ToArray();
        try
        {
            fixed (short* pbuf = buf)
            fixed (byte* pb = biomeBuf) fixed (int* pt = topoBuf) fixed (byte* ps = splatBuf)
            {
                if (biomeBuf != null)
                    RustNative.GenerateBiome(pb, br, pos, size, seed, minH, 0.3f, 0.3f, 0.4f, maxH, 0.4f, 0.15f, 0.15f, 0.3f, 0.7f, pbuf, res);
                if (topoBuf != null)
                    RustNative.GenerateTopology(pt, tr, pos, size, seed, minH, 0.3f, 0.3f, 0.4f, maxH, 0.4f, 0.15f, 0.15f, 0.3f, pbuf, res, pb, br);
                if (splatBuf != null)
                    RustNative.GenerateSplat(ps, sr, pos, size, seed, minH, maxH, pbuf, res, pb, br, pt, tr);
            }
        }
        catch (Exception e) { GD.Print($"[gen] biome/topology/splat native call failed: {e.Message}"); return; }
        _heightRaw = buf;
        if (biomeBuf != null && biomeMap != null) biomeMap.data = biomeBuf;
        if (topoBuf != null && topoMap != null)
        {
            var tb = new byte[topoBuf.Length * 4];
            System.Buffer.BlockCopy(topoBuf, 0, tb, 0, tb.Length);
            topoMap.data = tb;
        }
        if (splatBuf != null) _splat = splatBuf;
        RecomputeDecimated();
        for (int cz = 0; cz < _chunksX; cz++)
            for (int cx = 0; cx < _chunksX; cx++) RebuildChunk(cx, cz);
        { float half = _heightSize * 0.5f; RebakeAlbedoRect(-half - 1, half + 1, -half - 1, half + 1); }
        // auto-adjust every prefab to the new terrain under it (relative height preserved)
        var moved = new List<Inst>(); var oldYs = new List<float>(); var newYs = new List<float>();
        float mps = (float)worldSize / (res - 1);
        foreach (var ins in instances)
        {
            if (!_autoAdjustPrefab) break;   // prefabs keep their heights unless auto-adjust is on
            if (ins.Deleted || ins.Node == null || !ins.Node.IsInsideTree()) continue;
            var p = ins.Node.GlobalPosition;
            int cj = (int)System.Math.Round((p.X + worldSize * 0.5f) / mps);
            int ci = (int)System.Math.Round((p.Z + worldSize * 0.5f) / mps);
            if (ci < 0 || cj < 0 || ci >= res || cj >= res) continue;
            float ny = YOff + buf[ci * res + cj] / 32766f * MaxH;
            moved.Add(ins); oldYs.Add(p.Y); newYs.Add(ny);
            ins.Node.GlobalPosition = new Vector3(p.X, ny, p.Z); ins.Modified = true;
        }
        if (_selected != null) Select(_selected);
        byte[] topoNewBytes = null;
        if (topoBuf != null) { topoNewBytes = new byte[topoBuf.Length * 4]; System.Buffer.BlockCopy(topoBuf, 0, topoNewBytes, 0, topoNewBytes.Length); }
        Push(new HeightGenOp(this, before, (short[])buf.Clone(), moved.ToArray(), oldYs.ToArray(), newYs.ToArray(),
            splatOld, splatBuf == null ? null : (byte[])splatBuf.Clone(), biomeOld, biomeBuf == null ? null : (byte[])biomeBuf.Clone(),
            topoOld, topoNewBytes, biomeMap, topoMap));
        float mn = float.MaxValue, mx = float.MinValue;
        for (int k = 0; k < buf.Length; k += 97) { float w = YOff + buf[k] / 32766f * MaxH; if (w < mn) mn = w; if (w > mx) mx = w; }
        GD.Print($"[gen] seed={seed} minH={minH} maxH={maxH} res={res} size={worldSize} biomeRes={br} topoRes={tr} splatRes={sr} heightWorldY[{mn:F1}..{mx:F1}] movedPrefabs={moved.Count} ({sw.ElapsedMilliseconds}ms)");
    }


    void DebugGenerate()
    {
        GenerateTerrainRust(12345u);
        GenerateTerrainRust(12345u);   // determinism probe: second call must match first
    }

    // ---- Map merge -------------------
    // Faithful semantics: sourceBounds/destBounds are XZ rects centered on srcC/dstC; delete prefabs in
    // destBounds, copy the terrain region, add source prefabs + path node-runs from sourceBounds offset by
    // (dst - src); path runs shorter than 2 nodes are dropped. Deviations: water blob not copied, the
    // custom-monument id remap is skipped, and the settings panel is not wired
    // yet (debug '*' runs a scripted merge of the loaded map onto itself).
    void MergeMapRegion(string sourcePath, float srcCx, float srcCz, float sizeX, float sizeZ, float dstCx, float dstCz)
        => MergeMapRegion(new MergeSettings { sourcePath = sourcePath, srcCx = srcCx, srcCz = srcCz, sizeX = sizeX, sizeZ = sizeZ, dstCx = dstCx, dstCz = dstCz });

    // Merge settings: centers, world-space size,
    // per-element toggles (Height/Splat/Biome/Topology/Alpha/Prefabs/Paths) + BilinearInterpolation.
    sealed class MergeSettings
    {
        public string sourcePath;
        public float srcCx, srcCz, sizeX, sizeZ, dstCx, dstCz;
        public bool height = true, splat = true, biome = true, topology = true, alpha = true, prefabs = true, paths = true, bilinear;
    }

    void MergeMapRegion(MergeSettings st)
    {
        string sourcePath = st.sourcePath;
        float srcCx = st.srcCx, srcCz = st.srcCz, sizeX = st.sizeX, sizeZ = st.sizeZ, dstCx = st.dstCx, dstCz = st.dstCz;
        if (_world == null || _heightRaw == null) { Notify("Merge Map: open a map first.", LogError); return; }
        WorldData src;
        try { src = WorldFile.Load(sourcePath, out _, out _); }
        catch (Exception e) { Notify($"Merge Map: the source map can't be read ({e.Message}).", LogError); return; }
        if (!MergeSourceAllowed(sourcePath, src)) return;   // MapPassword.cs
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Source terrain arrays + world size (same derivation as BuildTerrain).
        var srcHB = src.maps.Find(mm => mm.name == "height")?.data;
        if (srcHB == null) { Notify("Merge Map: the source map has no terrain.", LogError); return; }
        int sres = (int)System.Math.Round(System.Math.Sqrt(srcHB.Length / 2.0));
        float sMaxAbs = 0;
        foreach (var p in src.prefabs)
            if (p.position != null)
                sMaxAbs = System.Math.Max(sMaxAbs, System.Math.Max(System.Math.Abs(p.position.x), System.Math.Abs(p.position.z)));
        int ssize;
        if (src.size >= 512 && src.size <= MapSizeUnlockedMax && src.size != 0xFFFFFFFF && MapSizeFits(src, src.size)) ssize = (int)src.size;
        else { ssize = sres - 1; while (ssize < sMaxAbs * 2f) ssize *= 2; }

        // Validation (faithful MergeMap() order: InvalidSize, LargerSize, PasteOutOfBounds, CopyOutOfBounds).
        if (sizeX <= 0f || sizeZ <= 0f) { Notify("Merge Map: the size must be more than 0.", LogError); return; }
        if (sizeX > _heightSize || sizeZ > _heightSize) { Notify($"Merge Map: the area ({sizeX:0} × {sizeZ:0} m) is larger than this map ({_heightSize} m).", LogError); return; }
        float vhz = _heightSize * 0.5f;
        if (Mathf.Abs(dstCx) > vhz || Mathf.Abs(dstCz) > vhz) { Notify($"Merge Map: the target centre ({dstCx:0}, {-dstCz:0}) is outside this map. X and Z go from {-vhz:0} to {vhz:0}.", LogError); return; }
        if (Mathf.Abs(srcCx) > ssize * 0.5f || Mathf.Abs(srcCz) > ssize * 0.5f) { Notify($"Merge Map: the source centre ({srcCx:0}, {-srcCz:0}) is outside the source map. X and Z go from {-ssize * 0.5f:0} to {ssize * 0.5f:0}.", LogError); return; }

        var srcH = new short[sres * sres];
        System.Buffer.BlockCopy(srcHB, 0, srcH, 0, System.Math.Min(srcHB.Length, srcH.Length * 2));
        var srcSplat = src.maps.Find(mm => mm.name == "splat")?.data;
        int ssr = srcSplat != null ? (int)System.Math.Round(System.Math.Sqrt(srcSplat.Length / 8.0)) : 0;
        var srcBiome = src.maps.Find(mm => mm.name == "biome")?.data;
        int sbr = 0, sbiomeCh = 5;
        if (srcBiome != null)
        {
            sbr = (int)System.Math.Round(System.Math.Sqrt(srcBiome.Length / 5.0));
            if (sbr * sbr * 5 != srcBiome.Length) { sbr = (int)System.Math.Round(System.Math.Sqrt(srcBiome.Length / 4.0)); sbiomeCh = 4; }
        }
        var srcTopo = src.maps.Find(mm => mm.name == "topology")?.data;
        int str_ = srcTopo != null ? (int)System.Math.Round(System.Math.Sqrt(srcTopo.Length / 4.0)) : 0;
        if (srcTopo != null && str_ * str_ * 4 != srcTopo.Length) str_ = 0;

        // Orientation fix: source blobs arrive in Unity orientation (WorldFile.Load), but the merge samples
        // them with the RUNTIME (negate-Z, row-reversed) world mapping used for the dest (worldZ → row via
        // -shalf + si*smps). Reverse each source blob to runtime first so the sampled texel is the correct
        // physical location. (Same root cause as the save-orientation bug: the round-86 row-reverse was only
        // applied to the dest's own load/save, not to externally-loaded source blobs. Prefabs/paths below
        // already negate-Z their positions, so only the terrain blobs were missing it. X is NOT reversed —
        // negate-Z only flips Z. Verifier: DebugMergeSelf — a height-only self-merge onto the same centre
        // must leave the region byte-identical; a row-flip would mirror it.)
        ReverseRowsInPlace(srcH, sres, 1);
        if (srcSplat != null && ssr >= 2) ReverseRowsInPlace(srcSplat, ssr, 8);
        if (srcBiome != null && sbr >= 2) ReverseRowsInPlace(srcBiome, sbr, sbiomeCh);
        if (srcTopo != null && str_ >= 2) ReverseRowsInPlace4(srcTopo, str_);

        // 1) Delete existing prefabs inside destBounds (faithful order: delete first).
        var deletedByMerge = new List<Inst>(); var delParent = new Dictionary<Inst, Node>();   // a removed node has no parent: undo needs the old one
        if (st.prefabs)
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !ins.Node.IsInsideTree()) continue;
            var gp = ins.Node.GlobalPosition;
            if (Mathf.Abs(gp.X - dstCx) <= sizeX * 0.5f && Mathf.Abs(gp.Z - dstCz) <= sizeZ * 0.5f)
            {
                delParent[ins] = ins.Node.GetParent(); delParent[ins]?.RemoveChild(ins.Node);
                ins.Deleted = true;
                if (ins.MapIndex >= 0) deletedMapIndices.Add(ins.MapIndex);
                deletedByMerge.Add(ins);
            }
        }

        // 2) Copy terrain region (height always; splat/biome/topology when both sides have them).
        float dhalf = _heightSize * 0.5f, shalf = ssize * 0.5f;
        float dmps = _heightSize / (float)(_heightRes - 1), smps = ssize / (float)(sres - 1);
        var heightOld = (short[])_heightRaw.Clone();
        int di0 = System.Math.Max(0, (int)((dstCz - sizeZ * 0.5f + dhalf) / dmps)), di1 = System.Math.Min(_heightRes - 1, (int)((dstCz + sizeZ * 0.5f + dhalf) / dmps));
        int dj0 = System.Math.Max(0, (int)((dstCx - sizeX * 0.5f + dhalf) / dmps)), dj1 = System.Math.Min(_heightRes - 1, (int)((dstCx + sizeX * 0.5f + dhalf) / dmps));
        int texels = 0;
        bool hb = st.bilinear && System.Math.Abs(smps - dmps) > 1e-3f; // bilinear applies when resampling (scale != 1)
        if (st.height)
        for (int i = di0; i <= di1; i++)
        {
            float worldZ = -dhalf + i * dmps;
            for (int j = dj0; j <= dj1; j++)
            {
                float worldX = -dhalf + j * dmps;
                if (hb)
                {
                    float fx = (worldX - dstCx + srcCx + shalf) / smps - 0.5f, fy = (worldZ - dstCz + srcCz + shalf) / smps - 0.5f;
                    int fi = (int)System.Math.Floor(fy), fj = (int)System.Math.Floor(fx);
                    float ty = fy - fi, tx = fx - fj;
                    int bi0 = System.Math.Clamp(fi, 0, sres - 1), bi1 = System.Math.Clamp(fi + 1, 0, sres - 1);
                    int bj0 = System.Math.Clamp(fj, 0, sres - 1), bj1 = System.Math.Clamp(fj + 1, 0, sres - 1);
                    float ha = srcH[bi0 * sres + bj0], hbb = srcH[bi0 * sres + bj1], hc = srcH[bi1 * sres + bj0], hd = srcH[bi1 * sres + bj1];
                    _heightRaw[i * _heightRes + j] = (short)System.Math.Round(Godot.Mathf.Lerp(Godot.Mathf.Lerp(ha, hbb, tx), Godot.Mathf.Lerp(hc, hd, tx), ty));
                    texels++;
                    continue;
                }
                int si = (int)System.Math.Round((worldZ - dstCz + srcCz + shalf) / smps);
                if (si < 0 || si >= sres) continue;
                int sj = (int)System.Math.Round((worldX - dstCx + srcCx + shalf) / smps);
                if (sj < 0 || sj >= sres) continue;
                _heightRaw[i * _heightRes + j] = srcH[si * sres + sj];
                texels++;
            }
        }
        byte[] splatOld = null, biomeOld = null, topoOld = null;
        var biomeMap = _world.maps.Find(mm => mm.name == "biome");
        var topoMap = _world.maps.Find(mm => mm.name == "topology");
        if (st.splat && _splat != null && srcSplat != null && ssr > 0)
        {
            splatOld = _splat.ToArray();
            int sr = _splatRes; float sm = _splatSize / (float)sr, ssm = ssize / (float)ssr, sh = _splatSize * 0.5f;
            bool sbl = st.bilinear && System.Math.Abs(ssm - sm) > 1e-3f;
            int ri0 = System.Math.Max(0, (int)System.Math.Round((dstCz - sizeZ * 0.5f + sh) / sm)), ri1 = System.Math.Min(sr - 1, (int)System.Math.Round((dstCz + sizeZ * 0.5f + sh) / sm));
            int rj0 = System.Math.Max(0, (int)System.Math.Round((dstCx - sizeX * 0.5f + sh) / sm)), rj1 = System.Math.Min(sr - 1, (int)System.Math.Round((dstCx + sizeX * 0.5f + sh) / sm));
            int plane = sr * sr, splane = ssr * ssr;
            for (int i = ri0; i <= ri1; i++)
            {
                float worldZ = -sh + i * sm;
                for (int j = rj0; j <= rj1; j++)
                {
                    float worldX = -sh + j * sm;
                    int d = i * sr + j;
                    if (sbl)
                    {
                        float fx = (worldX - dstCx + srcCx + shalf) / ssm - 0.5f, fy = (worldZ - dstCz + srcCz + shalf) / ssm - 0.5f;
                        int fi = (int)System.Math.Floor(fy), fj = (int)System.Math.Floor(fx);
                        float ty = fy - fi, tx = fx - fj;
                        int bi0 = System.Math.Clamp(fi, 0, ssr - 1), bi1 = System.Math.Clamp(fi + 1, 0, ssr - 1);
                        int bj0 = System.Math.Clamp(fj, 0, ssr - 1), bj1 = System.Math.Clamp(fj + 1, 0, ssr - 1);
                        for (int k = 0; k < 8; k++)
                        {
                            float sa = srcSplat[k * splane + bi0 * ssr + bj0], sbb = srcSplat[k * splane + bi0 * ssr + bj1];
                            float se = srcSplat[k * splane + bi1 * ssr + bj0], sd = srcSplat[k * splane + bi1 * ssr + bj1];
                            _splat[k * plane + d] = (byte)System.Math.Clamp(System.Math.Round(Godot.Mathf.Lerp(Godot.Mathf.Lerp(sa, sbb, tx), Godot.Mathf.Lerp(se, sd, tx), ty)), 0, 255);
                        }
                        continue;
                    }
                    int si = (int)System.Math.Round((worldZ - dstCz + srcCz + shalf) / ssm);
                    if (si < 0 || si >= ssr) continue;
                    int sj = (int)System.Math.Round((worldX - dstCx + srcCx + shalf) / ssm);
                    if (sj < 0 || sj >= ssr) continue;
                    int s0 = si * ssr + sj;
                    for (int k = 0; k < 8; k++) _splat[k * plane + d] = srcSplat[k * splane + s0];
                }
            }
        }
        if (st.biome && biomeMap?.data != null && srcBiome != null && sbr > 0)
        {
            biomeOld = biomeMap.data.ToArray();
            int br = (int)System.Math.Round(System.Math.Sqrt(biomeMap.data.Length / 5.0));
            int dch = 5;
            if (br * br * 5 != biomeMap.data.Length) { br = (int)System.Math.Round(System.Math.Sqrt(biomeMap.data.Length / 4.0)); dch = 4; }
            if (br * br * dch == biomeMap.data.Length)
            {
                float bm = _heightSize / (float)br, sbm = ssize / (float)sbr, bh = _heightSize * 0.5f;
                int ri0 = System.Math.Max(0, (int)System.Math.Round((dstCz - sizeZ * 0.5f + bh) / bm)), ri1 = System.Math.Min(br - 1, (int)System.Math.Round((dstCz + sizeZ * 0.5f + bh) / bm));
                int rj0 = System.Math.Max(0, (int)System.Math.Round((dstCx - sizeX * 0.5f + bh) / bm)), rj1 = System.Math.Min(br - 1, (int)System.Math.Round((dstCx + sizeX * 0.5f + bh) / bm));
                int plane = br * br, splane = sbr * sbr, chs = System.Math.Min(dch, sbiomeCh);
                for (int k = 0; k < chs; k++)
                    for (int i = ri0; i <= ri1; i++)
                    {
                        float worldZ = -bh + i * bm;
                        int si = (int)System.Math.Round((worldZ - dstCz + srcCz + shalf) / sbm);
                        if (si < 0 || si >= sbr) continue;
                        for (int j = rj0; j <= rj1; j++)
                        {
                            float worldX = -bh + j * bm;
                            int sj = (int)System.Math.Round((worldX - dstCx + srcCx + shalf) / sbm);
                            if (sj < 0 || sj >= sbr) continue;
                            biomeMap.data[k * plane + i * br + j] = srcBiome[k * splane + si * sbr + sj];
                        }
                    }
            }
        }
        if (st.topology && topoMap?.data != null && srcTopo != null && str_ > 0 && topoMap.data.Length % 4 == 0)
        {
            topoOld = topoMap.data.ToArray();
            int tr = (int)System.Math.Round(System.Math.Sqrt(topoMap.data.Length / 4.0));
            if (tr * tr * 4 == topoMap.data.Length)
            {
                float tm = _heightSize / (float)tr, stm = ssize / (float)str_, th = _heightSize * 0.5f;
                int ri0 = System.Math.Max(0, (int)System.Math.Round((dstCz - sizeZ * 0.5f + th) / tm)), ri1 = System.Math.Min(tr - 1, (int)System.Math.Round((dstCz + sizeZ * 0.5f + th) / tm));
                int rj0 = System.Math.Max(0, (int)System.Math.Round((dstCx - sizeX * 0.5f + th) / tm)), rj1 = System.Math.Min(tr - 1, (int)System.Math.Round((dstCx + sizeX * 0.5f + th) / tm));
                for (int i = ri0; i <= ri1; i++)
                {
                    float worldZ = -th + i * tm;
                    int si = (int)System.Math.Round((worldZ - dstCz + srcCz + shalf) / stm);
                    if (si < 0 || si >= str_) continue;
                    for (int j = rj0; j <= rj1; j++)
                    {
                        float worldX = -th + j * tm;
                        int sj = (int)System.Math.Round((worldX - dstCx + srcCx + shalf) / stm);
                        if (sj < 0 || sj >= str_) continue;
                        for (int b = 0; b < 4; b++)
                            topoMap.data[(i * tr + j) * 4 + b] = srcTopo[(si * str_ + sj) * 4 + b];
                    }
                }
            }
        }
        // Alpha map (single byte plane, MergeMap.MergeAlphaMap toggle): blob len = ar*ar.
        byte[] alphaOld = null;
        var alphaMap = _world.maps.Find(mm => mm.name == "alpha");
        var srcAlpha = src.maps.Find(mm => mm.name == "alpha")?.data;
        if (st.alpha && alphaMap?.data != null && srcAlpha != null)
        {
            int ar = (int)System.Math.Round(System.Math.Sqrt(alphaMap.data.Length)), sar = (int)System.Math.Round(System.Math.Sqrt(srcAlpha.Length));
            if (ar * ar == alphaMap.data.Length && sar * sar == srcAlpha.Length)
            {
                ReverseRowsInPlace(srcAlpha, sar, 1);   // source alpha Unity→runtime (see blob-orientation note above)
                alphaOld = alphaMap.data.ToArray();
                float am = _heightSize / (float)ar, sam = ssize / (float)sar, ah = _heightSize * 0.5f;
                int ai0 = System.Math.Max(0, (int)System.Math.Round((dstCz - sizeZ * 0.5f + ah) / am)), ai1 = System.Math.Min(ar - 1, (int)System.Math.Round((dstCz + sizeZ * 0.5f + ah) / am));
                int aj0 = System.Math.Max(0, (int)System.Math.Round((dstCx - sizeX * 0.5f + ah) / am)), aj1 = System.Math.Min(ar - 1, (int)System.Math.Round((dstCx + sizeX * 0.5f + ah) / am));
                for (int i = ai0; i <= ai1; i++)
                {
                    float worldZ = -ah + i * am;
                    int si = (int)System.Math.Round((worldZ - dstCz + srcCz + shalf) / sam);
                    if (si < 0 || si >= sar) continue;
                    for (int j = aj0; j <= aj1; j++)
                    {
                        float worldX = -ah + j * am;
                        int sj = (int)System.Math.Round((worldX - dstCx + srcCx + shalf) / sam);
                        if (sj < 0 || sj >= sar) continue;
                        alphaMap.data[i * ar + j] = srcAlpha[si * sar + sj];
                    }
                }
            }
        }
        RecomputeDecimated();
        int sc = Step * Chunk;
        int ci0 = System.Math.Max(0, di0 / sc), ci1 = System.Math.Min(_chunksX - 1, di1 / sc);
        int cj0 = System.Math.Max(0, dj0 / sc), cj1 = System.Math.Min(_chunksX - 1, dj1 / sc);
        for (int cz = ci0; cz <= ci1; cz++)
            for (int cx = cj0; cx <= cj1; cx++) RebuildChunk(cx, cz);
        RebakeAlbedoRect(dstCx - sizeX * 0.5f - 1, dstCx + sizeX * 0.5f + 1, dstCz - sizeZ * 0.5f - 1, dstCz + sizeZ * 0.5f + 1);

        // 3) Add source prefabs inside sourceBounds, offset into the destination region.
        int prefabCountBefore = _world.prefabs.Count;
        var addedPrefabs = new List<PrefabData>();
        var addedInsts = new List<Inst>();
        int placedMerge = 0;
        if (st.prefabs)
        foreach (var p in src.prefabs)
        {
            if (p.position == null) continue;
            if (IsBlockGenerated(p)) continue;   // building-block skin copies are regenerated from the blocks
            float gx = p.position.x, gz = -p.position.z;
            if (Mathf.Abs(gx - srcCx) > sizeX * 0.5f || Mathf.Abs(gz - srcCz) > sizeZ * 0.5f) continue;
            gx += dstCx - srcCx; gz += dstCz - srcCz;
            var np = new PrefabData
            {
                category = p.category,
                id = p.id,
                position = new VectorData(gx, p.position.y, -gz),
                rotation = p.rotation == null ? null : new VectorData(p.rotation.x, p.rotation.y, p.rotation.z),
                scale = p.scale == null ? null : new VectorData(p.scale.x, p.scale.y, p.scale.z),
            };
            int ni = _world.prefabs.Count;
            _world.prefabs.Add(np); addedPrefabs.Add(np);
            string path = pool.TryGet(np.id);
            if (path == null || path.Contains("autospawn/mountain")) continue;
            var go = ResolveDataGo(path);
            if (go == null) continue;
            var node = BuildInstance(go, np, path);
            if (node != null && CountMeshes(node) == 0) AddPrefabGizmo(node, path);   // nothing to draw: a marker, as when the map is opened
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            world.AddChild(node);
            var ins2 = new Inst { Node = node, Id = np.id, MapIndex = ni, Orig = np };
            instances.Add(ins2); addedInsts.Add(ins2);
            _mapPaths.Add(path); pathToId[path] = np.id;
            placedMerge++; placed++;
        }

        // 4) Add source path node-runs inside sourceBounds (runs of consecutive in-region nodes, >=2 nodes).
        int pathCountBefore = _world.paths.Count;
        var addedPaths = new List<RustBuild.MapIO.PathData>();
        // Faithful ClearPaths: remove existing path nodes inside destBounds; paths left with <2 nodes are removed.
        var clearedPaths = new List<(RustBuild.MapIO.PathData pd, VectorData[] oldN, VectorData[] newN)>();
        var removedPaths = new List<RustBuild.MapIO.PathData>();
        if (st.paths)
            foreach (var pv in _pathVizes.ToList())
            {
                var pd = pv.Data;
                if (pd?.nodes == null) continue;
                var keep = pd.nodes.Where(n => n != null && !(Mathf.Abs(n.x - dstCx) <= sizeX * 0.5f && Mathf.Abs(-n.z - dstCz) <= sizeZ * 0.5f)).ToArray();
                if (keep.Length == pd.nodes.Length) continue;
                clearedPaths.Add((pd, pd.nodes, keep));
                if (keep.Length < 2)
                {
                    pd.nodes = keep;
                    removedPaths.Add(pd);
                    _world.paths.Remove(pd);
                    _pathVizes.Remove(pv);
                    pv.Mesh?.QueueFree();
                }
                else { pd.nodes = keep; RebuildPathViz(pv); }
            }
        _pathCount = _pathVizes.Count;
        if (st.paths)
        foreach (var spd in src.paths)
        {
            if (spd.nodes == null || spd.nodes.Length < 2) continue;
            var run = new List<VectorData>();
            for (int n = 0; n <= spd.nodes.Length; n++)
            {
                VectorData nd = null;
                if (n < spd.nodes.Length && spd.nodes[n] != null)
                {
                    float nx = spd.nodes[n].x, nz = -spd.nodes[n].z;
                    if (Mathf.Abs(nx - srcCx) <= sizeX * 0.5f && Mathf.Abs(nz - srcCz) <= sizeZ * 0.5f)
                        nd = new VectorData(spd.nodes[n].x + (dstCx - srcCx), spd.nodes[n].y, spd.nodes[n].z - (dstCz - srcCz));
                }
                if (nd != null) { run.Add(nd); continue; }
                if (run.Count >= 2) AddMergedPath(spd, run, addedPaths);
                run.Clear();
            }
        }

        // Undo/redo snapshot + closures (full terrain arrays like HeightGenOp; prefab/path lists by identity).
        var heightNew = (short[])_heightRaw.Clone();
        byte[] splatNew = _splat?.ToArray(), biomeNew = biomeMap?.data?.ToArray(), topoNew = topoMap?.data?.ToArray(), alphaNew = alphaMap?.data?.ToArray();
        float rx0 = dstCx - sizeX * 0.5f, rx1 = dstCx + sizeX * 0.5f, rz0 = dstCz - sizeZ * 0.5f, rz1 = dstCz + sizeZ * 0.5f;
        void Restore(short[] h, byte[] spl, byte[] bio, byte[] tp, byte[] al)
        {
            _heightRaw = (short[])h.Clone();
            if (spl != null && _splat != null) _splat = (byte[])spl.Clone();
            if (bio != null && biomeMap != null) biomeMap.data = (byte[])bio.Clone();
            if (tp != null && topoMap != null) topoMap.data = (byte[])tp.Clone();
            if (al != null && alphaMap != null) alphaMap.data = (byte[])al.Clone();
            RecomputeDecimated();
            for (int cz = 0; cz < _chunksX; cz++)
                for (int cx = 0; cx < _chunksX; cx++) RebuildChunk(cx, cz);
            RebakeAlbedoRect(rx0 - 1, rx1 + 1, rz0 - 1, rz1 + 1);
        }
        void ApplyPathState(bool cleared)
        {
            foreach (var cp in clearedPaths)
            {
                cp.pd.nodes = cleared ? cp.newN : cp.oldN;
                bool wasRemoved = removedPaths.Contains(cp.pd);
                var pv2 = _pathVizes.Find(v => v.Data == cp.pd);
                if (cleared)
                {
                    if (wasRemoved) { _world.paths.Remove(cp.pd); if (pv2 != null) { _pathVizes.Remove(pv2); pv2.Mesh?.QueueFree(); } }
                    else if (pv2 != null) RebuildPathViz(pv2);
                }
                else
                {
                    if (wasRemoved) { if (!_world.paths.Contains(cp.pd)) _world.paths.Add(cp.pd); AddMergedPathViz(cp.pd); }
                    else if (pv2 != null) RebuildPathViz(pv2); else AddMergedPathViz(cp.pd);
                }
            }
            _pathCount = _pathVizes.Count;
        }
        Push(new DelegateOp("merge map region",
            () =>
            {
                Restore(heightOld, splatOld, biomeOld, topoOld, alphaOld);
                foreach (var ins in deletedByMerge)
                {
                    if (!ins.Deleted) continue;
                    if (!ins.Node.IsInsideTree()) (delParent[ins] is Node dp && IsInstanceValid(dp) && dp.IsInsideTree() ? dp : world).AddChild(ins.Node);
                    ins.Deleted = false;
                    if (ins.MapIndex >= 0) deletedMapIndices.Remove(ins.MapIndex);
                }
                foreach (var ins in addedInsts) { if (ins.Node != null && ins.Node.IsInsideTree()) world.RemoveChild(ins.Node); instances.Remove(ins); }
                placed = System.Math.Max(0, placed - addedInsts.Count);
                foreach (var ap in addedPrefabs) _world.prefabs.Remove(ap);
                _pathVizes.RemoveAll(pv => { if (!addedPaths.Contains(pv.Data)) return false; pv.Mesh?.QueueFree(); return true; });
                foreach (var ap in addedPaths) _world.paths.Remove(ap);
                ApplyPathState(false);
                GD.Print($"[merge] undo region (prefabs={_world.prefabs.Count} paths={_world.paths.Count})");
            },
            () =>
            {
                Restore(heightNew, splatNew, biomeNew, topoNew, alphaNew);
                foreach (var ins in deletedByMerge)
                {
                    if (ins.Deleted) continue;
                    (ins.Node.GetParent() as Node3D)?.RemoveChild(ins.Node);
                    ins.Deleted = true;
                    if (ins.MapIndex >= 0) deletedMapIndices.Add(ins.MapIndex);
                }
                foreach (var ins in addedInsts) { if (!ins.Node.IsInsideTree()) world.AddChild(ins.Node); instances.Add(ins); }
                placed += addedInsts.Count;
                foreach (var pd in addedPrefabs) _world.prefabs.Add(pd);
                ApplyPathState(true);
                foreach (var pp in addedPaths) { _world.paths.Add(pp); AddMergedPathViz(pp); }
                GD.Print($"[merge] redo region (prefabs={_world.prefabs.Count} paths={_world.paths.Count})");
            }));
        GD.Print($"[merge] src='{System.IO.Path.GetFileName(sourcePath)}' srcC=({srcCx},{srcCz}) dstC=({dstCx},{dstCz}) size=({sizeX}x{sizeZ}) srcSize={ssize} texels={texels} toggles[H{st.height}S{st.splat}B{st.biome}T{st.topology}A{st.alpha}P{st.prefabs}Pa{st.paths}BL{st.bilinear}] deletedDest={deletedByMerge.Count} addedPrefabs={addedPrefabs.Count} (placed={placedMerge}) addedPaths={addedPaths.Count} clearedPaths={clearedPaths.Count} removedPaths={removedPaths.Count} ({sw.ElapsedMilliseconds}ms)");
    }

    void AddMergedPath(RustBuild.MapIO.PathData proto, List<VectorData> nodes, List<RustBuild.MapIO.PathData> added)
    {
        var np = new RustBuild.MapIO.PathData
        {
            name = proto.name, spline = proto.spline, start = proto.start, end = proto.end,
            width = proto.width, innerPadding = proto.innerPadding, outerPadding = proto.outerPadding,
            innerFade = proto.innerFade, outerFade = proto.outerFade, randomScale = proto.randomScale,
            meshOffset = proto.meshOffset, terrainOffset = proto.terrainOffset,
            splat = proto.splat, topology = proto.topology,
            nodes = nodes.ToArray(),
        };
        _world.paths.Add(np); added.Add(np);
        AddMergedPathViz(np);
    }

    void AddMergedPathViz(RustBuild.MapIO.PathData np)
    {
        var am = BuildPathMesh(np, out var bounds, out var mat);
        if (am == null) return;
        mat ??= RibbonMaterial(np);
        var mi = new MeshInstance3D
        {
            Name = $"Path_{np.name}_{_pathCount}",
            Mesh = am,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        _pathsRoot.AddChild(mi);
        _pathVizes.Add(new PathViz { Data = np, Mesh = mi, Index = _world.paths.Count - 1, Bounds = bounds });
        _pathCount++;
    }

    void DebugMerge() => MergeMapRegion(MapFile, -1500f, -1500f, 1024f, 1024f, 2800f, 2800f);

    float FullResHeight(float wx, float wz)
    {
        float mps = _heightSize / (float)(_heightRes - 1);
        int ci = (int)System.Math.Round((wz + _heightSize * 0.5f) / mps);
        int cj = (int)System.Math.Round((wx + _heightSize * 0.5f) / mps);
        return -500f + _heightRaw[ci * _heightRes + cj] / 32766f * 1000f;
    }

    void DebugMergeToggles()
    {
        if (_world == null) return;
        GD.Print($"[mergetest] before h(2800,2800)={FullResHeight(2800, 2800):F2} splat: {SplatDbg(2800f, 2800f)} prefabs={_world.prefabs.Count} paths={_world.paths.Count}");
        MergeMapRegion(new MergeSettings { sourcePath = MapFile, srcCx = -1500f, srcCz = -1500f, sizeX = 1024f, sizeZ = 1024f, dstCx = 2800f, dstCz = 2800f, splat = false, biome = false, topology = false, alpha = false, prefabs = false, paths = false });
        GD.Print($"[mergetest] after  h(2800,2800)={FullResHeight(2800, 2800):F2} splat: {SplatDbg(2800f, 2800f)} prefabs={_world.prefabs.Count} paths={_world.paths.Count} (expect: height changed, everything else identical)");
    }

    void DebugMergeBilinear()
    {
        string wc = System.IO.Path.Combine(UserDataDir, "wcexport", "map_edited.map");
        if (!System.IO.File.Exists(wc)) { GD.Print("[bilinear] no wcexport map — press # (WC import) first"); return; }
        // WC source: 65x65 height over 4096m = 64m/texel vs dest 2m/texel -> resampling -> bilinear != nearest.
        MergeMapRegion(new MergeSettings { sourcePath = wc, srcCx = 0f, srcCz = 0f, sizeX = 512f, sizeZ = 512f, dstCx = 2800f, dstCz = 2800f, splat = false, biome = false, topology = false, alpha = false, prefabs = false, paths = false });
        GD.Print($"[bilinear] NEAREST triple: {FullResHeight(2798, 2800):F2} {FullResHeight(2800, 2800):F2} {FullResHeight(2802, 2800):F2} (expect EQUAL — same 64m source texel)");
        Undo();
        MergeMapRegion(new MergeSettings { sourcePath = wc, srcCx = 0f, srcCz = 0f, sizeX = 512f, sizeZ = 512f, dstCx = 2800f, dstCz = 2800f, splat = false, biome = false, topology = false, alpha = false, prefabs = false, paths = false, bilinear = true });
        GD.Print($"[bilinear] BILINEAR triple: {FullResHeight(2798, 2800):F2} {FullResHeight(2800, 2800):F2} {FullResHeight(2802, 2800):F2} (expect DISTINCT — smooth interpolation)");
        Undo();
        GD.Print($"[bilinear] after 2x undo h(2800,2800)={FullResHeight(2800, 2800):F2} (expect ocean ~-53.78)");
    }


    // ================= RESIZE MAP =================
    static readonly int[] ResizeHRes = { 513, 1025, 2049, 4097 };   // heightmap dropdown res (splat res + 1)
    static readonly int[] ResizeARes = { 512, 1024, 2048, 4096 };   // alpha/splat dropdown res 

    // nearest — dst[z,i] = src[ceil(z*old/new), ceil(i*old/new)] clamped.
    static float[] ResampleNearest(float[] src, int oldRes, int newRes)
    {
        var dst = new float[newRes * newRes];
        float mod = (float)oldRes / newRes;
        for (int z = 0; z < newRes; z++)
        {
            int sz = System.Math.Clamp((int)System.Math.Ceiling(z * mod), 0, oldRes - 1);
            for (int i = 0; i < newRes; i++)
                dst[z * newRes + i] = src[sz * oldRes + System.Math.Clamp((int)System.Math.Ceiling(i * mod), 0, oldRes - 1)];
        }
        return dst;
    }

    // bilinear — src coord = i/newRes*(oldRes-1), rounded base + fractional blend.
    static float[] ResampleBilinear(float[] src, int oldRes, int newRes)
    {
        var dst = new float[newRes * newRes];
        if (oldRes == newRes) { System.Array.Copy(src, dst, dst.Length); return dst; }
        if (oldRes < 2) { float v0 = src.Length > 0 ? src[0] : 0f; for (int k = 0; k < dst.Length; k++) dst[k] = v0; return dst; }
        for (int z = 0; z < newRes; z++)
        {
            float fz = (float)z / newRes * (oldRes - 1);
            int nz = System.Math.Clamp((int)System.Math.Round(fz), 0, oldRes - 2);
            float dz = System.Math.Clamp(fz - nz, 0f, 1f);
            for (int i = 0; i < newRes; i++)
            {
                float fx = (float)i / newRes * (oldRes - 1);
                int nx = System.Math.Clamp((int)System.Math.Round(fx), 0, oldRes - 2);
                float dx = System.Math.Clamp(fx - nx, 0f, 1f);
                float a = src[nz * oldRes + nx], b = src[nz * oldRes + nx + 1], c = src[(nz + 1) * oldRes + nx], d = src[(nz + 1) * oldRes + nx + 1];
                dst[z * newRes + i] = (a * (1 - dx) + b * dx) * (1 - dz) + (c * (1 - dx) + d * dx) * dz;
            }
        }
        return dst;
    }

    // N passes of 5-point plus-cross average (double-buffered; edge windows shrink).
    static float[] SmoothPlane(float[] src, int res, int passes)
    {
        var cur = (float[])src.Clone();
        var tmp = new float[res * res];
        for (int p = 0; p < passes; p++)
        {
            for (int z = 0; z < res; z++)
            {
                int z0 = System.Math.Max(0, z - 1), z1 = System.Math.Min(res - 1, z + 1);
                for (int i = 0; i < res; i++)
                {
                    int i0 = System.Math.Max(0, i - 1), i1 = System.Math.Min(res - 1, i + 1);
                    float sum = 0f; int n = 0;
                    for (int zz = z0; zz <= z1; zz++)
                        for (int ii = i0; ii <= i1; ii++)
                        {
                            if (zz != z && ii != i) continue; // plus cross only (center + 4 neighbors, deduped at edges)
                            sum += cur[zz * res + ii]; n++;
                        }
                    tmp[z * res + i] = sum / n;
                }
            }
            System.Array.Copy(tmp, cur, cur.Length);
        }
        return cur;
    }

    // crop subrect [z0..z1]x[i0..i1] inclusive, clamped (square output assumed).
    static float[] CropPlane(float[] src, int oldRes, int z0, int z1, int i0, int i1)
    {
        z0 = System.Math.Clamp(z0, 0, oldRes - 1); z1 = System.Math.Clamp(z1, 0, oldRes - 1);
        i0 = System.Math.Clamp(i0, 0, oldRes - 1); i1 = System.Math.Clamp(i1, 0, oldRes - 1);
        if (z1 < z0) (z0, z1) = (z1, z0);
        if (i1 < i0) (i0, i1) = (i1, i0);
        int nr = z1 - z0 + 1, nc = i1 - i0 + 1;
        var dst = new float[nr * nc];
        for (int z = 0; z < nr; z++)
            for (int i = 0; i < nc; i++)
                dst[z * nc + i] = src[(z + z0) * oldRes + i + i0];
        return dst;
    }

    // edge-clamped centered 1:1 copy into a larger grid (extend borders).
    static float[] EdgeClampCopy(float[] src, int srcRes, int newRes)
    {
        var dst = new float[newRes * newRes];
        int off = (int)System.Math.Round((newRes - srcRes) / 2f);
        for (int z = 0; z < newRes; z++)
        {
            int sz = System.Math.Clamp(z - off, 0, srcRes - 1);
            for (int i = 0; i < newRes; i++)
                dst[z * newRes + i] = src[sz * srcRes + System.Math.Clamp(i - off, 0, srcRes - 1)];
        }
        return dst;
    }

    void BuildResizePanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _resizePanel = new PanelContainer { Name = "ResizePanel", Position = new Vector2(560, 64), Size = new Vector2(280, Mathf.Min(vs.Y - 80, 420)), Visible = false };
        _resizeWin = MakeFloating(_resizePanel, "Resize Map", 280, 460);
        var box = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 4);
        _resizePanel.AddChild(box);
        box.AddChild(new Label { Text = "Resize Map" });
        var grid = new GridContainer { Columns = 2 };
        grid.AddChild(new Label { Text = "New Map Size" }); _rsSize = new LineEdit { Text = "4096", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddChild(_rsSize);
        grid.AddChild(new Label { Text = "Resize Mode" }); _rsMode = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rsMode.AddItem("Scale"); _rsMode.AddItem("Extend Edges"); _rsMode.AddItem("Cut Edges"); grid.AddChild(_rsMode);
        grid.AddChild(new Label { Text = "Height Res" }); _rsHRes = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var r in ResizeHRes) _rsHRes.AddItem(r.ToString()); grid.AddChild(_rsHRes);
        grid.AddChild(new Label { Text = "Alpha Res" }); _rsARes = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var r in ResizeARes) _rsARes.AddItem(r.ToString()); grid.AddChild(_rsARes);
        grid.AddChild(new Label { Text = "Smoothing Passes" }); _rsSmooth = new LineEdit { Text = "0", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddChild(_rsSmooth);
        box.AddChild(grid);
        _rsBilinear = new CheckButton { Text = "Apply Bilinear Interpolation", ButtonPressed = true };
        box.AddChild(_rsBilinear);
        var btn = new Button { Text = "RESIZE" };
        btn.Pressed += () => SlowOp("Resizing map", DoResizeFromPanel);   // SlowOps.cs
        box.AddChild(btn);
        box.AddChild(new Label { Text = "Scale: stretch/shrink (XZ)\nExtend: keep + space around\nCut: crop center, remove outside\nValid size: 1000..6000 m" });
    }

    void SyncResizeDefaults()
    {
        if (_resizePanel == null || _world == null) return;
        _rsSize.Text = _heightSize.ToString();
        int hi = System.Array.IndexOf(ResizeHRes, _heightRes); _rsHRes.Selected = hi >= 0 ? hi : 3;
        int ai = System.Array.IndexOf(ResizeARes, _splatRes); _rsARes.Selected = ai >= 0 ? ai : 2;
    }

    void DoResizeFromPanel()
    {
        int sz = (int)ParseF(_rsSize, 0);
        int sm = (int)ParseF(_rsSmooth, 0);
        ResizeMap(sz, _rsMode.Selected, sm, ResizeHRes[System.Math.Clamp(_rsHRes.Selected, 0, ResizeHRes.Length - 1)], ResizeARes[System.Math.Clamp(_rsARes.Selected, 0, ResizeARes.Length - 1)], _rsBilinear.ButtonPressed);
    }

    void ResizeMap(int newSize, int modeIx, int smoothing, int hRes, int aRes, bool bilinear, float centerX = 0f, float centerZ = 0f)
    {
        if (_world == null || _heightRaw == null) { GD.Print("[resize] no map loaded"); return; }
        int curSize = _heightSize;
        string err = null;
        if (newSize == curSize) err = "SameSize";
        else if (newSize < 1000 || newSize > 6000) err = "InvalidSize: maps must be between 1000 and 6000";
        else if (modeIx == 1 && newSize < curSize) err = "ExtendSmaller: can't extend a map that is smaller than the original";
        else if (modeIx == 2 && newSize > curSize) err = "CutLarger: can't cut a map to a larger size";
        if (err == null && modeIx == 2)
        {
            float h = curSize * 0.5f, n = newSize * 0.5f;
            if (Mathf.Abs(centerX) + n > h + 0.01f || Mathf.Abs(centerZ) + n > h + 0.01f) err = "CropOutside: the crop rectangle is outside the current map";
        }
        if (err != null) { Notify($"Resize: {err}.", LogError); GD.Print($"[resize] ERROR {err} (current={curSize} requested={newSize} centre={centerX:F1},{centerZ:F1})"); if (_status != null) _status.Text = $"Resize: {err}"; return; }
        var swR = System.Diagnostics.Stopwatch.StartNew();
        string[] modeNames = { "Scale", "Extend", "Cut" };
        float newHalf = newSize * 0.5f;
        float godotCenterZ = -centerZ;
        bool crop = modeIx == 2, scale = modeIx == 0;
        float ratio = newSize / (float)curSize;
        (float x, float z) Moved(float x, float z) => scale ? (x * ratio, z * ratio) : (x - centerX, z - centerZ);   // Unity x, z

        int CropTex(float w, int r) => System.Math.Clamp((int)System.Math.Round((w + curSize * 0.5f) / curSize * (r - 1)), 0, r - 1);
        bool InCropGame(float x, float z) => x >= centerX - newHalf - 0.001f && x <= centerX + newHalf + 0.001f && z >= centerZ - newHalf - 0.001f && z <= centerZ + newHalf + 0.001f;
        bool InCropUnity(float ux, float uz) => !crop || InCropGame(ux, uz);
        bool InCropGodot(float x, float z) => !crop || InCropGame(x, -z);

        // Per-plane pipeline per mode :
        // Scale: resample (bilinear|nearest) + smoothing. Extend: resample to intermediate res then edge-clamp copy (no smoothing).
        // Cut: crop the selected ±newSize/2 window then resample (height honors bilinear; textures/topology nearest).
        float[] Pipe(float[] f, int oldRes, int newRes, bool useBilinear, bool smooth)
        {
            if (modeIx == 0)
            {
                var r = (oldRes == newRes) ? (float[])f.Clone() : (useBilinear ? ResampleBilinear(f, oldRes, newRes) : ResampleNearest(f, oldRes, newRes));
                return smooth && smoothing > 0 ? SmoothPlane(r, newRes, smoothing) : r;
            }
            if (modeIx == 1)
            {
                int inter = (int)System.Math.Round(newRes * (curSize / (float)newSize));
                if (inter < 2) inter = 2;
                var r = (oldRes == inter) ? (float[])f.Clone() : (useBilinear ? ResampleBilinear(f, oldRes, inter) : ResampleNearest(f, oldRes, inter));
                return EdgeClampCopy(r, inter, newRes);
            }
            int z0 = CropTex(godotCenterZ - newHalf, oldRes), z1 = CropTex(godotCenterZ + newHalf, oldRes);
            int x0 = CropTex(centerX - newHalf, oldRes), x1 = CropTex(centerX + newHalf, oldRes);
            int ch = z1 - z0, cw = x1 - x0;
            if (cw != ch) { if (cw > ch) x1 = x0 + ch; else z1 = z0 + cw; }
            var c = CropPlane(f, oldRes, z0, z1, x0, x1);
            int cr = z1 - z0 + 1;
            return (cr == newRes) ? c : (useBilinear ? ResampleBilinear(c, cr, newRes) : ResampleNearest(c, cr, newRes));
        }

        byte[] ResampleBytes(byte[] src, int channels, int oldRes, int newRes, bool useBilinear, bool smooth)
        {
            if (src == null || oldRes < 1 || src.Length != channels * oldRes * oldRes) return null;
            int plane = oldRes * oldRes, nplane = newRes * newRes;
            var dst = new byte[channels * nplane];
            var f = new float[plane];
            for (int ch = 0; ch < channels; ch++)
            {
                for (int k = 0; k < plane; k++) f[k] = src[ch * plane + k] / 255f;
                var r = Pipe(f, oldRes, newRes, useBilinear, smooth);
                for (int k = 0; k < nplane; k++) dst[ch * nplane + k] = (byte)System.Math.Clamp((int)System.Math.Round(System.Math.Clamp(r[k], 0f, 1f) * 255f), 0, 255);
            }
            return dst;
        }

        // Water is kept in the file's Unity orientation (row 0 = +Z), unlike the runtime terrain arrays.
        byte[] CropWater(byte[] src, int oldRes, int newRes)
        {
            if (newRes < 2) newRes = 2;
            var dst = new byte[newRes * newRes * 2];
            if (src == null || oldRes < 2 || src.Length != oldRes * oldRes * 2) return dst;
            for (int r = 0; r < newRes; r++)
            {
                float z = centerZ - newHalf + r * newSize / (float)(newRes - 1);
                int sr = System.Math.Clamp((int)System.Math.Round((z + curSize * 0.5f) / curSize * (oldRes - 1)), 0, oldRes - 1);
                for (int c = 0; c < newRes; c++)
                {
                    float x = centerX - newHalf + c * newSize / (float)(newRes - 1);
                    int sc = System.Math.Clamp((int)System.Math.Round((x + curSize * 0.5f) / curSize * (oldRes - 1)), 0, oldRes - 1);
                    int si = (sr * oldRes + sc) * 2, di = (r * newRes + c) * 2;
                    dst[di] = src[si]; dst[di + 1] = src[si + 1];
                }
            }
            return dst;
        }

        // Custom topology grids are held in runtime orientation (row 0 = Godot -Z).
        int[] CropRuntimeGrid(int[] src, int oldRes, int newRes)
        {
            if (src == null || oldRes < 2 || src.Length != oldRes * oldRes) return null;
            if (newRes < 2) newRes = 2;
            var dst = new int[newRes * newRes];
            for (int r = 0; r < newRes; r++)
            {
                float z = centerZ + newHalf - r * newSize / (float)(newRes - 1);
                int sr = System.Math.Clamp((int)System.Math.Round((curSize * 0.5f - z) / curSize * (oldRes - 1)), 0, oldRes - 1);
                for (int c = 0; c < newRes; c++)
                {
                    float x = centerX - newHalf + c * newSize / (float)(newRes - 1);
                    int sc = System.Math.Clamp((int)System.Math.Round((x + curSize * 0.5f) / curSize * (oldRes - 1)), 0, oldRes - 1);
                    dst[r * newRes + c] = src[sr * oldRes + sc];
                }
            }
            return dst;
        }

        // Height: normalized float short/32766; extend faithful nearest-only; smoothing only in Scale.
        int ohRes = _heightRes;
        var hf = new float[ohRes * ohRes];
        for (int k = 0; k < hf.Length; k++) hf[k] = _heightRaw[k] / 32766f;
        var hr = Pipe(hf, ohRes, hRes, modeIx != 1 && bilinear, modeIx == 0);
        var newHeight = new short[hr.Length];
        for (int k = 0; k < hr.Length; k++) newHeight[k] = (short)System.Math.Round(System.Math.Clamp(hr[k], 0f, 1f) * 32766f);

        bool texBil = modeIx == 2 ? false : bilinear;
        var newSplat = ResampleBytes(_splat, 8, _splatRes, aRes, texBil, modeIx == 0);
        var newBiome = ResampleBytes(_biomeMap?.data, _biomeChannels, _biomeRes, aRes, texBil, modeIx == 0);
        var newAlpha = ResampleBytes(_alphaMap?.data, 1, _alphaRes, aRes, texBil, modeIx == 0);
        // Topology must come from the runtime int32 grid that BuildOceanMask samples, not from the
        // MapData blob: the blob is only the save-format copy and can be in the file's row order.
        byte[] topoSrc = null;
        if (_topo != null && _topoRes >= 2 && _topo.Length == _topoRes * _topoRes)
        {
            topoSrc = new byte[_topo.Length * 4];
            System.Buffer.BlockCopy(_topo, 0, topoSrc, 0, topoSrc.Length);
        }
        else if (_topoMap?.data != null) topoSrc = _topoMap.data;
        int[] newTopoI = crop && _topo != null ? CropRuntimeGrid(_topo, _topoRes, aRes) : null;
        byte[] newTopoB;
        if (newTopoI != null)
        {
            newTopoB = new byte[newTopoI.Length * 4];
            System.Buffer.BlockCopy(newTopoI, 0, newTopoB, 0, newTopoB.Length);
        }
        else
        {
            newTopoB = ResampleBytes(topoSrc, 4, _topoRes, aRes, false, false); // 4 byte planes = lossless for int32 bitmasks
            newTopoI = newTopoB != null ? new int[newTopoB.Length / 4] : null;
            if (newTopoB != null) System.Buffer.BlockCopy(newTopoB, 0, newTopoI, 0, newTopoB.Length);
        }

        // Crop also brings water, custom topology, placed game entities and AI zones along. Everything here has
        // matching old/new snapshots so the resize's one undo step restores the whole crop.
        MapData waterMap = crop ? _world.maps?.Find(m => m.name == "water") : null;
        bool hadWaterMap = waterMap != null;
        byte[] waterOld = waterMap?.data;
        byte[] waterNew = null;
        CustomTopoLayer[] topoLayers = crop ? _customTopo.ToArray() : System.Array.Empty<CustomTopoLayer>();
        var topoGridOld = topoLayers.Select(c => c?.grid).ToArray();
        var topoResOld = topoLayers.Select(c => c?.res ?? 0).ToArray();
        var topoGridNew = new int[topoLayers.Length][];
        List<NpcSpawner> npcOld = null, npcNew = null;
        List<VehicleSpawn> vehicleOld = null, vehicleNew = null;
        List<IOEntityRec> ioOld = null, ioNew = null;
        List<AzZone> azOld = null, azNew = null;
        byte[] pdEntOld = null, pdEntNew = null;
        if (crop)
        {
            int wr = waterOld != null ? (int)System.Math.Round(System.Math.Sqrt(waterOld.Length / 2.0)) : 0;
            if (wr < 2 || wr * wr * 2 != (waterOld?.Length ?? 0)) wr = 0;
            waterNew = CropWater(waterOld, wr, hRes);
            for (int i = 0; i < topoLayers.Length; i++)
            {
                var c = topoLayers[i];
                if (c?.grid == null || c.res < 2 || c.grid.Length != c.res * c.res) continue;
                topoGridNew[i] = CropRuntimeGrid(c.grid, c.res, aRes);
            }
        }
        if (crop || scale)
        {
            npcOld = _npc.Where(x => x != null).Select(x => x.Clone()).ToList();
            npcNew = npcOld.Where(x => InCropUnity(x.ux, x.uz)).Select(x => { var c = x.Clone(); (c.ux, c.uz) = Moved(c.ux, c.uz); return c; }).ToList();
            vehicleOld = _vehicle.Where(x => x != null).Select(x => x.Clone()).ToList();
            vehicleNew = vehicleOld.Where(x => InCropUnity(x.ux, x.uz)).Select(x => { var c = x.Clone(); (c.ux, c.uz) = Moved(c.ux, c.uz); return c; }).ToList();
            ioOld = _io.Where(x => x != null).Select(x => x.Clone()).ToList();
            ioNew = ioOld.Where(x => InCropUnity(x.ux, x.uz)).Select(x =>
            {
                var c = x.Clone(); (c.ux, c.uz) = Moved(c.ux, c.uz);
                foreach (var q in c.inputs.Concat(c.outputs)) if (q != null) (q.x, q.z) = Moved(q.x, q.z);
                return c;
            }).ToList();
            azOld = _az.Where(x => x != null).Select(x => x.Clone()).ToList();
            azNew = azOld.Where(x => InCropGodot(x.Pos.X, x.Pos.Z)).Select(x =>
            {
                var c = x.Clone(); var (nx, nz) = Moved(c.Pos.X, -c.Pos.Z);   // the zone keeps its size, so its points go with it
                float dx = nx - c.Pos.X, dz = -nz - c.Pos.Z;
                c.Pos.X += dx; c.Pos.Z += dz;
                foreach (var q in c.Moves.Concat(c.Covers)) { q.P.X += dx; q.P.Z += dz; }
                return c;
            }).ToList();

            pdEntOld = scale || Mathf.Abs(centerX) > 0.0001f || Mathf.Abs(centerZ) > 0.0001f ? _pd?.Get(ProtectedData.Entities) : null;
            if (pdEntOld != null)
            {
                try
                {
                    var arr = PdJsonArray(pdEntOld, out bool wrapped);
                    if (arr != null)
                    {
                        void Walk(System.Text.Json.Nodes.JsonNode n)
                        {
                            if (n is not System.Text.Json.Nodes.JsonObject o) return;
                            if (PdProp(o, "Position") is System.Text.Json.Nodes.JsonObject p)
                            {
                                var (nx, nz) = Moved((float)PdNum(PdProp(p, "x")), (float)PdNum(PdProp(p, "z")));
                                PdSetProp(p, "x", System.Text.Json.Nodes.JsonValue.Create(nx));
                                PdSetProp(p, "z", System.Text.Json.Nodes.JsonValue.Create(nz));
                            }
                            if (PdProp(o, "Children") is System.Text.Json.Nodes.JsonArray ch) foreach (var c in ch) Walk(c);
                        }
                        foreach (var n in arr) Walk(n);
                        string json = arr.ToJsonString(PdJsonOpts);
                        if (wrapped) json = System.Text.Json.Nodes.JsonValue.Create(json).ToJsonString(PdJsonOpts);
                        pdEntNew = System.Text.Encoding.UTF8.GetBytes(json);
                    }
                }
                catch (System.Exception ex) { GD.Print($"[crop] entity records could not be moved: {ex.Message}"); pdEntOld = null; }
            }
        }

        var movePoints = crop || scale ? MapResizePoints(Moved, newSize) : null;   // MapResizePoints.cs

        // ---- undo snapshot (pre-state) ----
        var hOld = (short[])_heightRaw.Clone();
        var sOld = _splat?.ToArray(); var bOld = _biomeMap?.data?.ToArray(); var aOld = _alphaMap?.data?.ToArray(); var tOld = _topoMap?.data?.ToArray();
        var tOldI = _topo != null ? (int[])_topo.Clone() : null;
        int ohSize = _heightSize, ospR = _splatRes, obR = _biomeRes, oaR = _alphaRes, otR = _topoRes;
        uint oSizeField = _world.size;
        var insXf = new Dictionary<Inst, GTransform>(); var insDel = new Dictionary<Inst, bool>(); var insXfNew = new Dictionary<Inst, GTransform>();
        foreach (var ins in instances)
        {
            if (ins?.Node == null) continue;
            var xf = ins.Node.GlobalTransform;
            insXf[ins] = xf; insDel[ins] = ins.Deleted;
            if (modeIx == 0) { float rr = newSize / (float)curSize; var t = xf; t.Origin = new Vector3(xf.Origin.X * rr, xf.Origin.Y, xf.Origin.Z * rr); insXfNew[ins] = t; }
            else if (crop && InCropGodot(xf.Origin.X, xf.Origin.Z))
            {
                var t = xf;
                t.Origin = new Vector3(xf.Origin.X - centerX, xf.Origin.Y, xf.Origin.Z + centerZ);
                insXfNew[ins] = t;
            }
        }
        var delIdxOld = new HashSet<int>(deletedMapIndices);
        var pathsOrder = _world.paths.ToList();
        var pOld = new List<VectorData[]>(); var pNew = new List<VectorData[]>();
        foreach (var pd in pathsOrder)
        {
            pOld.Add(pd.nodes);
            if (modeIx == 0)
            {
                float rr = newSize / (float)curSize;
                var nn = new VectorData[pd.nodes.Length];
                for (int i = 0; i < nn.Length; i++) nn[i] = new VectorData(pd.nodes[i].x * rr, pd.nodes[i].y, pd.nodes[i].z * rr);
                pNew.Add(nn);
            }
            else if (crop)
            {
                var kept = new List<VectorData>();
                foreach (var n in pd.nodes) if (n != null && InCropUnity(n.x, n.z)) kept.Add(new VectorData(n.x - centerX, n.y, n.z - centerZ));
                pNew.Add(kept.ToArray());
            }
            else pNew.Add(pd.nodes);
        }
        var removedPaths = new List<PathData>();

        void ApplyState(short[] h, int hR, int hSize, byte[] sp, int spR, byte[] bi, int biR, byte[] al, int alR, byte[] tpB, int[] tpI, int tpR, uint sizeField)
        {
            _heightRaw = h; _heightRes = hR; _heightSize = hSize;
            _splat = sp; _splatRes = spR; _splatSize = spR > 0 ? hSize : 0;
            if (_terrainSplatMat != null)
            {
                _terrainSplatMat.SetShaderParameter("map_size", hSize);
                _terrainSplatMat.SetShaderParameter("grid_cells", GridShaderCells);
            }
            if (_biomeMap != null) { _biomeMap.data = bi; _biomeRes = biR; }
            if (_alphaMap != null) { _alphaMap.data = al; _alphaRes = alR; }
            if (_topoMap != null) { _topoMap.data = tpB; _topo = tpI; _topoRes = tpR; }
            _world.size = sizeField;
            int samples = (hR - 1) / Step + 1;
            _terrH = new float[samples * samples]; _terrSamples = samples;
            _terrScale = hSize / (float)(hR - 1) * Step; _terrHalf = hSize * 0.5f;
            RecomputeDecimated();
            int cx2 = (samples - 1 + Chunk - 1) / Chunk;
            if (_chunks == null || _chunksX != cx2)
            {
                if (_terrainRoot != null)
                    foreach (var c in _terrainRoot.GetChildren()) { _terrainRoot.RemoveChild(c); c.QueueFree(); }
                _chunks = new MeshInstance3D[cx2, cx2]; _chunksX = cx2;
            }
            for (int cz = 0; cz < cx2; cz++) for (int cx = 0; cx < cx2; cx++) RebuildChunk(cx, cz);
            if (_terrainSplatMat != null || (_realTerrainTex && _albedoBake != null)) RebakeAlbedoRect(-hSize * 0.5f - 1, hSize * 0.5f + 1, -hSize * 0.5f - 1, hSize * 0.5f + 1);
            BuildWaterMesh();   // topology-driven water follows the resized map
        }

        void MovePdEnts(bool redo)
        {
            if (_pdEnts.Count == 0) return;
            foreach (var o in _pdEnts)
            {
                if (PdProp(o, "Position") is not System.Text.Json.Nodes.JsonObject p) continue;
                float x = (float)PdNum(PdProp(p, "x")), z = (float)PdNum(PdProp(p, "z"));
                (x, z) = redo ? Moved(x, z) : scale ? (x / ratio, z / ratio) : (x + centerX, z + centerZ);
                PdSetProp(p, "x", System.Text.Json.Nodes.JsonValue.Create(x));
                PdSetProp(p, "z", System.Text.Json.Nodes.JsonValue.Create(z));
            }
            _pdOverlayDirty = true;
        }

        void ApplyCropData(bool redo)
        {
            if (!crop && !scale) return;
            if (!crop) { }
            else if (redo)
            {
                if (waterMap == null) waterMap = new MapData { name = "water" };
                if (!_world.maps.Contains(waterMap)) _world.maps.Add(waterMap);
                waterMap.data = waterNew;
            }
            else if (hadWaterMap)
            {
                if (waterMap == null) waterMap = new MapData { name = "water" };
                if (!_world.maps.Contains(waterMap)) _world.maps.Add(waterMap);
                waterMap.data = waterOld;
            }
            else if (waterMap != null) _world.maps.Remove(waterMap);

            for (int i = 0; i < topoLayers.Length; i++)
            {
                var c = topoLayers[i]; if (c == null) continue;
                if (redo && topoGridNew[i] != null) { c.grid = topoGridNew[i]; c.res = aRes; }
                else { c.grid = topoGridOld[i]; c.res = topoResOld[i]; }
            }
            if (topoLayers.Length > 0) _customTopoDirty = true;

            _npc.Clear(); _npc.AddRange(redo ? npcNew : npcOld);
            _vehicle.Clear(); _vehicle.AddRange(redo ? vehicleNew : vehicleOld);
            _io.Clear(); _io.AddRange(redo ? ioNew : ioOld);
            _az.Clear(); _az.AddRange(redo ? azNew : azOld);
            _npcDirty = _vehicleDirty = _ioDirty = true;
            AzChanged();
            if (pdEntOld != null && pdEntNew != null && _pd?.Plain != null)
            {
                PdSetBlock(_pd.Plain, ProtectedData.Entities, redo ? pdEntNew : pdEntOld);
                _pdOverlayDirty = true;
            }
            MovePdEnts(redo);
            movePoints(redo);
            RefreshWholeMapShiftViews();
        }

        void ApplyNew()
        {
            ApplyState(newHeight, hRes, newSize, newSplat, aRes, newBiome, aRes, newAlpha, aRes, newTopoB, newTopoI, aRes, (uint)newSize);
            foreach (var kv in insXf)
            {
                var ins = kv.Key; if (ins.Node == null || insDel[ins]) continue;
                if (!ins.Node.IsInsideTree()) world.AddChild(ins.Node);
                if (modeIx == 0 && insXfNew.TryGetValue(ins, out var nt)) { ins.Node.GlobalTransform = nt; ins.Modified = true; }
                if (crop)
                {
                    var p = ins.Node.GlobalPosition;
                    if (!InCropGodot(p.X, p.Z))
                    {
                        (ins.Node.GetParent() as Node3D)?.RemoveChild(ins.Node);
                        ins.Deleted = true;
                        if (ins.MapIndex >= 0) deletedMapIndices.Add(ins.MapIndex);
                    }
                    else if (insXfNew.TryGetValue(ins, out var ntCrop)) { ins.Node.GlobalTransform = ntCrop; ins.Modified = true; }
                }
            }
            for (int i = 0; i < pathsOrder.Count; i++) pathsOrder[i].nodes = pNew[i];
            removedPaths.Clear();
            for (int i = pathsOrder.Count - 1; i >= 0; i--)
            {
                var pd = pathsOrder[i];
                if (pd.nodes != null && pd.nodes.Length >= 2) continue;
                if (!_world.paths.Remove(pd)) continue;
                var pv = _pathVizes.Find(v => v.Data == pd);
                if (pv != null) { _pathVizes.Remove(pv); pv.Mesh.QueueFree(); _pathCount--; }
                removedPaths.Add(pd);
            }
            ApplyCropData(true);
            foreach (var pv in _pathVizes.ToList()) RebuildPathViz(pv);
            FrameCameraOnMap();
        }

        void RestoreOld()
        {
            ApplyState(hOld, ohRes, ohSize, sOld, ospR, bOld, obR, aOld, oaR, tOld, tOldI, otR, oSizeField);
            deletedMapIndices.Clear(); foreach (var d in delIdxOld) deletedMapIndices.Add(d);
            foreach (var kv in insXf)
            {
                var ins = kv.Key; if (ins.Node == null) continue;
                bool oldD = insDel[ins];
                ins.Deleted = oldD;
                if (!oldD && !ins.Node.IsInsideTree()) world.AddChild(ins.Node);
                else if (oldD && ins.Node.IsInsideTree()) (ins.Node.GetParent() as Node)?.RemoveChild(ins.Node);
                ins.Node.GlobalTransform = kv.Value;
            }
            for (int i = 0; i < pathsOrder.Count; i++) pathsOrder[i].nodes = pOld[i];
            foreach (var pd in removedPaths)
            {
                if (!_world.paths.Contains(pd)) _world.paths.Add(pd);
                AddMergedPathViz(pd);
            }
            removedPaths.Clear();
            ApplyCropData(false);
            foreach (var pv in _pathVizes.ToList()) RebuildPathViz(pv);
            FrameCameraOnMap();
        }

        ApplyNew();
        Push(new DelegateOp(crop ? "crop map" : "resize map", RestoreOld, ApplyNew));
        GD.Print($"[resize] mode={modeNames[modeIx]} size {curSize}->{newSize} hRes {ohRes}->{hRes} aRes {_splatRes}->{aRes} bilinear={bilinear} smoothing={smoothing} centre={(crop ? $"{centerX:F1},{centerZ:F1}" : "0,0")} live={instances.Count(i => !i.Deleted)} paths={_world.paths.Count} removedPaths={removedPaths.Count} ({swR.ElapsedMilliseconds}ms)");
    }


    sealed class DelegateOp : IUndoable
    {
        readonly string label; readonly System.Action undo, redo;
        public string Label => label;
        public DelegateOp(string label, System.Action undo, System.Action redo) { this.label = label; this.undo = undo; this.redo = redo; }
        public void DoUndo() => undo();
        public void DoRedo() => redo();
    }

    sealed class HeightGenOp : IUndoable
    {
        readonly Main m; readonly short[] olds, news;
        readonly Inst[] moved; readonly float[] oldY, newY;
        readonly byte[] splatO, splatN, biomeO, biomeN, topoO, topoN;
        readonly MapData biomeMap, topoMap;
        public string Label => "generate terrain";
        public HeightGenOp(Main m, short[] olds, short[] news, Inst[] moved, float[] oldY, float[] newY,
            byte[] splatO, byte[] splatN, byte[] biomeO, byte[] biomeN, byte[] topoO, byte[] topoN,
            MapData biomeMap, MapData topoMap)
        {
            this.m = m; this.olds = olds; this.news = news; this.moved = moved; this.oldY = oldY; this.newY = newY;
            this.splatO = splatO; this.splatN = splatN; this.biomeO = biomeO; this.biomeN = biomeN;
            this.topoO = topoO; this.topoN = topoN; this.biomeMap = biomeMap; this.topoMap = topoMap;
        }
        void Apply(short[] src, float[] ys, byte[] splatX, byte[] biomeX, byte[] topoX)
        {
            m._heightRaw = (short[])src.Clone();
            if (splatX != null) m._splat = (byte[])splatX.Clone();
            if (biomeMap != null && biomeX != null) biomeMap.data = (byte[])biomeX.Clone();
            if (topoMap != null && topoX != null) topoMap.data = (byte[])topoX.Clone();
            m.RecomputeDecimated();
            for (int cz = 0; cz < m._chunksX; cz++)
                for (int cx = 0; cx < m._chunksX; cx++) m.RebuildChunk(cx, cz);
            { float half = m._heightSize * 0.5f; m.RebakeAlbedoRect(-half - 1, half + 1, -half - 1, half + 1); }
            if (moved != null) for (int k = 0; k < moved.Length; k++)
            {
                var n = moved[k].Node; if (n == null || !n.IsInsideTree()) continue;
                var p = n.GlobalPosition; n.GlobalPosition = new Vector3(p.X, ys[k], p.Z); moved[k].Modified = true;
            }
            if (m._selected != null) m.Select(m._selected);
        }
        public void DoUndo() { Apply(olds, oldY, splatO, biomeO, topoO); }
        public void DoRedo() { Apply(news, newY, splatN, biomeN, topoN); }
    }

}
