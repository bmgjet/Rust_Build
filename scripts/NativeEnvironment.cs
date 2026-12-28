using Godot;
using AssetStudio;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ASMMat = AssetStudio.Material;
using ASM = AssetStudio.Mesh;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Native environment (Preferences ▸ Graphics ▸ Native environment, GfxSettings.NativeEnv): the game's own ground foliage
// (grass, flowers, ferns, moss, berries, coral and the small splat rocks) grown around the camera.
//  • What grows where comes from the game: the foliage prefab (Assets/Prefabs/World/foliage.procmap.v3.prefab, plus
//    foliage.tropical.v3 on tropical maps) lists FoliageSpawn components, each pointing at a FoliagePlacement asset:
//    Density (per m²), Filter (splat / biome bit masks, topology any / all / not), FilterCutoff / FilterFade (minimum
//    filter weight), FilterScaling, RandomScaling, Range / RangeFade (a window on a world noise value: the species of
//    one biome split the noise range between them, which gives the game's patches of tall grass, daisies, clover …),
//    DistanceDensity / DistanceScaling (thinner but larger far away), the material and three LOD meshes.
//    Read with ResolveDataGo, so the Unity bundles and the Ferrite packs work the same.
//  • Placement samples the editor's own terrain data (bilinear splat and height, biome weights, topology bits), so it
//    follows sculpting and painting (re-grown when the map changes, _editRev).
//  • Drawn as one MultiMesh per species per 24 m cell (LOD mesh by distance), cells within NeRadius of the camera,
//    generated on worker threads. Materials: the game material through the prefab material rules, tinted with the
//    cell's biome (the ground_plants atlases carry _TintBiome = grass). No shadows, not pickable.
//  • The MultiMeshes are reused: a cell that leaves, or changes its LOD, hands its own back to a pool and the next cell
//    fills them again. A moving camera used to create and free thousands of GPU buffers a second.
public partial class Main
{
    const float NeCell = 24f;
    const string NeProcmap = "assets/prefabs/world/foliage.procmap.v3.prefab";
    const string NeTropical = "assets/prefabs/world/foliage.tropical.v3.prefab";

    sealed class NePlace
    {
        public string Name;
        public float Density, Cut, Fade, FScale, RScale, R0, R1, RFade, DistDens, DistScale;
        public int Splat, Biome, TAny, TAll, TNot;
        public readonly ArrayMesh[] Lod = new ArrayMesh[3];
        public StandardMaterial3D Mat;
        public bool Underwater;   // offshore placements (coral, algae)
    }

    sealed class NeCellData
    {
        public int Cx, Cz, Gen, Biome;
        public float[][] Inst;   // per placement: x, y, z, yaw, scale, rank (6 floats each)
        public float Y0 = float.MaxValue, Y1 = float.MinValue;   // height range of the plants
        public NeCellData Was; public bool Same;   // the cell's data before, and whether this is the same
    }

    sealed class NeCellNode
    {
        public List<NeBatch> Batches; public int Lod = -1, Gen = -1; public float K = -1f;
        public NeCellData Data; public bool Pending;
    }

    List<NePlace> _nePlaces;
    string _neKey;                 // client + tropical: the placements loaded
    Node3D _neRoot;
    bool _neActive;
    int _neGen;                    // bumps when the terrain changed: cells re-grow
    string _neDataKey;
    object _neWorldRef;
    int _neTasks; ulong _neLookMs;
    bool _neTried;
    readonly Dictionary<(int, int), NeCellNode> _neCells = new();
    readonly ConcurrentQueue<NeCellData> _neDone = new();

    float NeRadius => Mathf.Clamp(_gfx.NativeEnvDist, 20f, 250f);   // Preferences ▸ Graphics ▸ Native environment distance

    // Hook (ApplyGraphics, map water set up): match the scene to the setting. Switching on only marks it wanted: the
    // game data is read by the next frame tick with a map open (not during boot, while the content is still loading).
    void NativeEnvApply()
    {
        _neTried = false;
        if (_neActive && !_gfx.NativeEnv) NeDeactivate();
        else if (_neActive) { NeClearNodes(); _neGen++; }   // vegetation / preset changed: re-grow at the new density
    }

    void NeActivate()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        NeLoadPlaces();
        if (_nePlaces == null || _nePlaces.Count == 0) { GD.Print("[nenv] no foliage placements found in the game content"); return; }
        _neActive = true;
        _neGen++;
        NeLoadClimate();
        _neAtmoKey = null;
        ApplyTimeOfDay();   // NativeAtmosphere: the game's haze from now on
        GD.Print($"[nenv] on: {_nePlaces.Count} foliage placements ({_nePlaces.Count(p => p.Lod[0] != null)} with meshes), radius {NeRadius:0} m, climate {(_neClimate != null ? "yes" : "no")} ({sw.ElapsedMilliseconds} ms)");
    }

    void NeDeactivate()
    {
        _neActive = false;
        NeClearNodes(); NePoolClear();
        _nePlaces = null; _neKey = null;   // the plants' models and textures can be unloaded
        if (GodotObject.IsInstanceValid(_neRoot)) _neRoot.QueueFree();
        _neRoot = null; _neDust = null;
        if (_env != null) _env.VolumetricFogEnabled = false;
        if (_env != null && _sun != null) ApplyTimeOfDay();   // the editor's fog back
        GD.Print("[nenv] off");
    }

    // ---- the pool ----
    sealed class NeBatch { public MultiMeshInstance3D Node; public MultiMesh Mm; public ArrayMesh Mesh; public int Cap; }
    // Instance counts the buffers come in. 1365 instances fill 64 KB, what Direct3D 12 takes for any smaller buffer too.
    static readonly int[] NeCaps = { 64, 256, 1365, 2730, 5460, 10920, 21840 };
    const int NeSpareMax = 600;
    readonly Dictionary<(ArrayMesh, int), Stack<NeBatch>> _nePool = new();
    readonly Dictionary<int, float[]> _neBuf = new();
    int _neLive, _nePooled;

    static int NeCapFor(int n) { foreach (int c in NeCaps) if (n <= c) return c; return n; }
    bool NeUses(StandardMaterial3D m) => _neActive && _nePlaces != null && _nePlaces.Any(p => p.Mat == m);

    NeBatch NeRent(ArrayMesh mesh, int n)
    {
        int cap = NeCapFor(n);
        _neLive++;
        if (_nePool.TryGetValue((mesh, cap), out var st) && st.Count > 0) { _nePooled--; return st.Pop(); }
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = mesh };
        mm.InstanceCount = cap;
        var mmi = new MultiMeshInstance3D
        {
            Multimesh = mm, Visible = false,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
        };
        mmi.SetMeta(PickIgnoreMeta, true);
        _neRoot.AddChild(mmi);
        return new NeBatch { Node = mmi, Mm = mm, Mesh = mesh, Cap = cap };
    }

    static void NeFree(NeBatch b)
    {
        if (GodotObject.IsInstanceValid(b.Node)) { b.Node.Multimesh = null; b.Node.QueueFree(); }
        b.Mm?.Dispose();   // its GPU buffer now, not at some later collection
        b.Mm = null;
    }

    void NeReturn(NeCellNode cn)
    {
        if (cn.Batches == null) return;
        foreach (var b in cn.Batches)
        {
            _neLive--;
            if (!GodotObject.IsInstanceValid(b.Node)) { b.Mm?.Dispose(); continue; }
            if (_nePooled >= NeSpareMax) { NeFree(b); continue; }
            b.Node.Visible = false;
            if (!_nePool.TryGetValue((b.Mesh, b.Cap), out var st)) _nePool[(b.Mesh, b.Cap)] = st = new Stack<NeBatch>();
            st.Push(b); _nePooled++;
        }
        cn.Batches = null;
    }

    void NePoolClear()
    {
        foreach (var st in _nePool.Values) foreach (var b in st) NeFree(b);
        _nePool.Clear(); _nePooled = 0; _neBuf.Clear();
    }

    void NeClearNodes()
    {
        foreach (var c in _neCells.Values) NeReturn(c);
        _neCells.Clear();   // grows still running come back stale (generation) and are dropped
    }

    // ---------------------------------------------------------------- game data
    void NeLoadPlaces()
    {
        string key = (FerriteReady ? "ferrite:" : "unity:") + (ClientRoot ?? "") + (_tropic ? ":tropic" : "");
        if (_nePlaces != null && _neKey == key) return;
        _neKey = key;
        _nePlaces = new List<NePlace>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pf in _tropic ? new[] { NeProcmap, NeTropical } : new[] { NeProcmap })
        {
            try
            {
                var go = ResolveDataGo(pf);
                if (go == null) { GD.Print("[nenv] foliage prefab not found: " + pf); continue; }
                go.EnsureLinks();
                foreach (var cp in go.m_Components)
                {
                    if (!cp.TryGet(out var c) || c is not MonoBehaviour mb) continue;
                    var d = mb.ToType();
                    if (d == null || !d.Contains("Placement")) continue;
                    if (PPtrOf<MonoBehaviour>(d["Placement"], mb.assetsFile) is not { } pp || !pp.TryGet(out var pmb) || pmb == null) continue;
                    var f = pmb.ToType();
                    if (f == null) continue;
                    string name = pmb.m_Name ?? (f.Contains("m_Name") ? f["m_Name"]?.ToString() : "");
                    if (!seen.Add(name ?? "")) continue;
                    var p = NeParse(f, pmb.assetsFile, name);
                    if (p != null) _nePlaces.Add(p);
                }
            }
            catch (Exception e) { GD.PrintErr($"[nenv] {pf}: {e.Message}"); }
        }
    }

    NePlace NeParse(System.Collections.IDictionary f, SerializedFile sf, string name)
    {
        var flt = AsDict(f["Filter"]);
        int I(System.Collections.IDictionary d, string k, int def) { try { return d != null && d.Contains(k) && d[k] != null ? Convert.ToInt32(d[k]) : def; } catch { return def; } }
        var p = new NePlace
        {
            Name = name,
            Density = IOF(f, "Density", 1f), Cut = IOF(f, "FilterCutoff", 0.5f), Fade = IOF(f, "FilterFade", 0.1f),
            FScale = IOF(f, "FilterScaling", 1f), RScale = IOF(f, "RandomScaling", 0.2f), RFade = IOF(f, "RangeFade", 0f),
            DistDens = IOF(f, "DistanceDensity", 0f), DistScale = IOF(f, "DistanceScaling", 1f),
            Splat = I(flt, "SplatType", -1), Biome = I(flt, "BiomeType", -1),
            TAny = I(flt, "TopologyAny", -1), TAll = I(flt, "TopologyAll", 0), TNot = I(flt, "TopologyNot", 0),
            R0 = 0f, R1 = 1f,
        };
        if (f["Range"] is System.Collections.IDictionary rd) { p.R0 = IOF(rd, "x", 0f); p.R1 = IOF(rd, "y", 1f); }
        else if (f["Range"] is System.Collections.IList rl && rl.Count >= 2) { p.R0 = Convert.ToSingle(rl[0]); p.R1 = Convert.ToSingle(rl[1]); }
        p.Underwater = (p.TAll & (1 << 18)) != 0;   // Offshore
        if (p.Density <= 0f) return null;
        for (int i = 0; i < 3; i++) p.Lod[i] = NeMesh(f["mesh" + i], sf);
        if (p.Lod[0] == null) p.Lod[0] = p.Lod[1] ?? p.Lod[2];
        if (p.Lod[0] == null) return null;
        p.Lod[1] ??= p.Lod[0]; p.Lod[2] ??= p.Lod[1];
        if (AsDict(f["material"]) is { } md && md.Contains("m_PathID"))
            p.Mat = GetMaterial(new PPtr<ASMMat>(Convert.ToInt32(md["m_FileID"]), Convert.ToInt64(md["m_PathID"]), sf));
        return p;
    }

    ArrayMesh NeMesh(object field, SerializedFile sf)
    {
        if (AsDict(field) is not { } md || !md.Contains("m_PathID")) return null;
        long pid = Convert.ToInt64(md["m_PathID"]);
        if (pid == 0) return null;
        var am = FShimMesh(sf, pid);   // Ferrite RenderMesh
        if (am == null && new PPtr<ASM>(Convert.ToInt32(md["m_FileID"]), pid, sf).TryGet(out var mesh) && mesh != null) am = GetArrayMesh(mesh);
        return am != null && am.GetSurfaceCount() > 0 ? am : null;
    }

    // ---------------------------------------------------------------- per frame
    void NativeEnvTick()
    {
        if (!_neActive)
        {
            if (!_gfx.NativeEnv || world == null || _terrH == null || _heightSize <= 0 || _neTried) return;
            _neTried = true;   // a failed load is retried at the next settings change / map, not every frame
            NeActivate();
            if (!_neActive) return;
        }
        if (world == null || _terrH == null || _nePlaces == null) return;
        if (!GodotObject.IsInstanceValid(_neRoot) || !_neRoot.IsInsideTree() || _neRoot.GetParent() != world)
        {
            NeClearNodes(); NePoolClear();
            _neRoot = new Node3D { Name = "NativeEnvironment" };
            _neRoot.SetMeta(PickIgnoreMeta, true);
            world.AddChild(_neRoot);
        }
        // terrain changes (sculpt, paint, undo, a new map): re-grow, keeping the old cells until the new ones are ready
        if (Time.GetTicksMsec() - _neLookMs > 250 && !_sculpting && !_painting)
        {
            _neLookMs = Time.GetTicksMsec();
            string dk = $"{_editRev}:{_undoTop}:{_undoStack.Count}:{_heightSize}:{_splatRes}:{_topoRes}:{_tropic}";
            if (!ReferenceEquals(_neWorldRef, world)) { _neWorldRef = world; NeLoadPlaces(); dk += ":new"; NeClearNodes(); }
            if (dk != _neDataKey) { if (_neDataKey != null) _neGen++; _neDataKey = dk; }
        }
        var cam = GetViewport()?.GetCamera3D() ?? _cam;
        if (cam == null) return;
        var cp = cam.GlobalPosition;
        NeAtmosphereTick(cp);
        float R = NeRadius;
        int ccx = Mathf.FloorToInt(cp.X / NeCell), ccz = Mathf.FloorToInt(cp.Z / NeCell), rc = Mathf.CeilToInt(R / NeCell) + 1;
        var want = new HashSet<(int, int)>();
        var order = new List<((int, int) key, float d)>();
        for (int dz = -rc; dz <= rc; dz++)
            for (int dx = -rc; dx <= rc; dx++)
            {
                int cx = ccx + dx, cz = ccz + dz;
                float mx = (cx + 0.5f) * NeCell, mz = (cz + 0.5f) * NeCell;
                if (Mathf.Abs(mx) > _heightSize * 0.5f + NeCell || Mathf.Abs(mz) > _heightSize * 0.5f + NeCell) continue;
                // nearest point of the cell, at ground height: a camera high above the map grows nothing
                float nx = Mathf.Clamp(cp.X, cx * NeCell, (cx + 1) * NeCell), nz = Mathf.Clamp(cp.Z, cz * NeCell, (cz + 1) * NeCell);
                float d = new Vector3(nx - cp.X, NeHeight(nx, nz) - cp.Y, nz - cp.Z).Length();
                if (d > R) continue;
                want.Add((cx, cz));
                order.Add(((cx, cz), d));
            }
        foreach (var k in _neCells.Keys.Where(k => !want.Contains(k)).ToList())
        {
            NeReturn(_neCells[k]);
            _neCells.Remove(k);
        }
        while (_neDone.TryDequeue(out var cd))
        {
            _neTasks--;
            if (_neCells.TryGetValue((cd.Cx, cd.Cz), out var cn)) { cn.Pending = false; if (cd.Gen == _neGen) { if (cd.Same && ReferenceEquals(cd.Was, cn.Data) && cn.Gen == cn.Data.Gen) cn.Gen = cd.Gen; cd.Was = null; cn.Data = cd; } }
        }
        order.Sort((a, b) => a.d.CompareTo(b.d));
        int builds = 0;
        foreach (var (key, d) in order)
        {
            if (!_neCells.TryGetValue(key, out var cn)) _neCells[key] = cn = new NeCellNode();
            if ((cn.Data == null || cn.Data.Gen != _neGen) && !cn.Pending && _neTasks < 4)
            {
                cn.Pending = true; _neTasks++;
                int gen = _neGen, cx = key.Item1, cz = key.Item2;
                float dens = Mathf.Clamp(_gfx.Vegetation, 0f, 1f);
                var was = cn.Data;
                Task.Run(() => { var g = NeGrow(cx, cz, gen, dens); g.Was = was; g.Same = NeSame(was, g); _neDone.Enqueue(g); });
            }
            if (cn.Data == null || builds >= 3) continue;
            int lod = d < 22f ? 0 : d < 50f ? 1 : 2;
            float kk = Mathf.Clamp(28f / Mathf.Max(d, 1f), 0.25f, 1f);
            kk = Mathf.Round(kk * 8f) / 8f;   // steps, so a moving camera does not rebuild every frame
            if (cn.Batches != null && cn.Lod == lod && cn.Gen == cn.Data.Gen && Mathf.IsEqualApprox(cn.K, kk)) continue;
            NeBuildNode(cn, lod, kk);
            builds++;
        }
    }

    // Most edits (a moved prefab, a stroke elsewhere) leave a cell's plants as they were: its MultiMeshes stay.
    static bool NeSame(NeCellData a, NeCellData b)
    {
        if (a == null || a.Biome != b.Biome || a.Inst.Length != b.Inst.Length) return false;
        for (int i = 0; i < a.Inst.Length; i++) if (!a.Inst[i].AsSpan().SequenceEqual(b.Inst[i])) return false;
        return true;
    }

    // ---------------------------------------------------------------- growing (worker thread)
    NeCellData NeGrow(int cx, int cz, int gen, float dens)
    {
        var places = _nePlaces;   // switched off meanwhile: null
        var cd = new NeCellData { Cx = cx, Cz = cz, Gen = gen, Inst = new float[places?.Count ?? 0][] };
        if (places == null) return cd;
        try
        {
            float x0 = cx * NeCell, z0 = cz * NeCell, half = _heightSize * 0.5f;
            cd.Biome = BiomeAt(x0 + NeCell * 0.5f, z0 + NeCell * 0.5f);
            var buf = new List<float>(4096);
            for (int pi = 0; pi < places.Count; pi++)
            {
                var p = places[pi];
                float n = p.Density * NeCell * NeCell * dens;
                if (n <= 0f) continue;
                var rng = new Random(unchecked(cx * 73856093 ^ cz * 19349663 ^ pi * 83492791 ^ 7919));
                int count = (int)n + (rng.NextDouble() < n - (int)n ? 1 : 0);
                buf.Clear();
                for (int i = 0; i < count; i++)
                {
                    float x = x0 + (float)rng.NextDouble() * NeCell, z = z0 + (float)rng.NextDouble() * NeCell;
                    float r1 = (float)rng.NextDouble(), r2 = (float)rng.NextDouble(), r3 = (float)rng.NextDouble(), rank = (float)rng.NextDouble(), yaw = (float)rng.NextDouble() * Mathf.Tau;
                    if (x < -half || z < -half || x > half || z > half) continue;
                    int topo = NeTopo(x, z);
                    if (p.TAny != -1 && p.TAny != 0 && (topo & p.TAny) == 0) continue;
                    if (p.TNot != 0 && (topo & p.TNot) != 0) continue;
                    if (p.TAll != 0 && (topo & p.TAll) != p.TAll) continue;
                    float fac = NeSplat(x, z, p.Splat) * NeBiome(x, z, p.Biome);
                    if (fac <= 0f) continue;
                    if (fac < p.Cut) { if (p.Fade <= 0f || fac < p.Cut - p.Fade || r1 > (fac - (p.Cut - p.Fade)) / p.Fade) continue; }
                    if (p.R0 > 0f || p.R1 < 1f)
                    {
                        float nv = NeNoise(x, z);
                        float w = p.RFade > 0f ? Mathf.SmoothStep(p.R0 - p.RFade, p.R0, nv) * (1f - Mathf.SmoothStep(p.R1, p.R1 + p.RFade, nv)) : (nv >= p.R0 && nv <= p.R1 ? 1f : 0f);
                        if (r2 >= w) continue;
                    }
                    float y = NeHeight(x, z);
                    if (!p.Underwater && y < -0.3f) continue;   // land plants stay out of the sea
                    float k = Mathf.Clamp((fac - p.Cut) / Mathf.Max(1f - p.Cut, 0.05f), 0f, 1f);
                    float s = (1f + (r3 * 2f - 1f) * p.RScale) * Mathf.Lerp(1f, 0.55f + 0.45f * k, Mathf.Clamp(p.FScale, 0f, 1f));
                    if (y < cd.Y0) cd.Y0 = y; if (y > cd.Y1) cd.Y1 = y;
                    buf.Add(x); buf.Add(y); buf.Add(z); buf.Add(yaw); buf.Add(s); buf.Add(p.DistDens > 0f ? rank : -1f);
                }
                if (buf.Count > 0) cd.Inst[pi] = buf.ToArray();
            }
        }
        catch (Exception e) { GD.Print($"[nenv] cell {cx},{cz}: {e.Message}"); }   // a map swap mid-grow: the generation is stale anyway
        return cd;
    }

    void NeBuildNode(NeCellNode cn, int lod, float kk)
    {
        NeReturn(cn);
        var cd = cn.Data;
        cn.Batches = new List<NeBatch>();
        var box = new Aabb(new Vector3(cd.Cx * NeCell, cd.Y0 - 3f, cd.Cz * NeCell), new Vector3(NeCell, Mathf.Max(cd.Y1 - cd.Y0, 0f) + 9f, NeCell)).Grow(3f);
        int keepBiome = _curBiome;
        _curBiome = cd.Biome;
        try
        {
            for (int pi = 0; pi < cd.Inst.Length; pi++)
            {
                var a = cd.Inst[pi];
                if (a == null) continue;
                var p = _nePlaces[pi];
                int n = 0;
                for (int i = 0; i < a.Length; i += 6) if (a[i + 5] < 0f || a[i + 5] < kk) n++;
                if (n == 0) continue;
                float grow = p.DistDens > 0f && kk < 1f ? 1f + (1f / Mathf.Sqrt(kk) - 1f) * 0.5f * Mathf.Clamp(p.DistScale, 0f, 2f) : 1f;
                var bt = NeRent(p.Lod[lod], n);
                cn.Batches.Add(bt);
                if (!_neBuf.TryGetValue(bt.Cap, out var buf)) _neBuf[bt.Cap] = buf = new float[bt.Cap * 12];
                int o = 0;
                for (int i = 0; i < a.Length; i += 6)
                {
                    if (!(a[i + 5] < 0f || a[i + 5] < kk)) continue;
                    float s = a[i + 4] * (a[i + 5] < 0f ? 1f : grow), c = Mathf.Cos(a[i + 3]) * s, sn = Mathf.Sin(a[i + 3]) * s;
                    // rows of the 3×4 transform (basis rotated about Y, scaled) then the origin
                    buf[o++] = c; buf[o++] = 0f; buf[o++] = sn; buf[o++] = a[i];
                    buf[o++] = 0f; buf[o++] = s; buf[o++] = 0f; buf[o++] = a[i + 1];
                    buf[o++] = -sn; buf[o++] = 0f; buf[o++] = c; buf[o++] = a[i + 2];
                }
                bt.Mm.CustomAabb = box;   // set first: Godot then skips measuring every instance
                bt.Mm.Buffer = buf;       // what is past n is left over from another cell and not drawn
                bt.Mm.VisibleInstanceCount = n;
                bt.Node.MaterialOverride = p.Mat != null ? BiomeMaterial(p.Mat) : null;
                bt.Node.Visible = true;
            }
        }
        finally { _curBiome = keepBiome; }
        cn.Lod = lod; cn.K = kk; cn.Gen = cd.Gen;
    }

    // ---------------------------------------------------------------- terrain sampling (thread-safe reads)
    float NeHeight(float x, float z)
    {
        var h = _terrH; int n = _terrSamples;
        if (h == null || n < 2) return 0f;
        float fx = Mathf.Clamp((x + _terrHalf) / _terrScale, 0f, n - 1.001f), fz = Mathf.Clamp((z + _terrHalf) / _terrScale, 0f, n - 1.001f);
        int j = (int)fx, i = (int)fz; float u = fx - j, v = fz - i;
        return Mathf.Lerp(Mathf.Lerp(h[i * n + j], h[i * n + j + 1], u), Mathf.Lerp(h[(i + 1) * n + j], h[(i + 1) * n + j + 1], u), v);
    }

    int NeTopo(float x, float z)
    {
        var t = _topo; int tr = _topoRes;
        if (t == null || tr < 2) return 1;
        float mps = _heightSize / (float)tr, h0 = _heightSize * 0.5f;
        int c = Math.Clamp((int)((x + h0) / mps), 0, tr - 1), r = Math.Clamp((int)((z + h0) / mps), 0, tr - 1);
        return t[r * tr + c];
    }

    // Weight of the splat layers in the mask (bit i = editor layer i: dirt, snow, sand, rock, grass, forest, stones, gravel), bilinear.
    float NeSplat(float x, float z, int mask)
    {
        var s = _splat; int sr = _splatRes;
        if (s == null || sr < 2) return 1f;
        if ((mask & 0xFF) == 0xFF) return 1f;
        int plane = sr * sr;
        float mps = _splatSize / (float)sr, h0 = _splatSize * 0.5f;
        float fx = Mathf.Clamp((x + h0) / mps - 0.5f, 0f, sr - 1.001f), fz = Mathf.Clamp((z + h0) / mps - 0.5f, 0f, sr - 1.001f);
        int c = (int)fx, r = (int)fz; float u = fx - c, v = fz - r;
        float sum = 0f;
        for (int l = 0; l < 8; l++)
        {
            if ((mask & (1 << l)) == 0) continue;
            int o = l * plane + r * sr + c;
            sum += Mathf.Lerp(Mathf.Lerp(s[o], s[o + 1], u), Mathf.Lerp(s[o + sr], s[o + sr + 1], u), v);
        }
        return Mathf.Clamp(sum / 255f, 0f, 1f);
    }

    // Weight of the biomes in the mask (bit i: arid, temperate, tundra, arctic, jungle).
    float NeBiome(float x, float z, int mask)
    {
        var b = _biomeMap?.data; int br = _biomeRes;
        if (b == null || br < 2) return (mask & 2) != 0 ? 1f : 0f;
        if ((mask & 0x1F) == 0x1F) return 1f;
        int plane = br * br, chans = Math.Min(_biomeChannels, 5);
        float mps = _heightSize / (float)br, h0 = _heightSize * 0.5f;
        int c = Math.Clamp((int)((x + h0) / mps), 0, br - 1), r = Math.Clamp((int)((z + h0) / mps), 0, br - 1);
        int idx = r * br + c, sum = 0, all = 0;
        for (int k = 0; k < chans; k++) { int v = b[k * plane + idx]; all += v; if ((mask & (1 << k)) != 0) sum += v; }
        if (chans == 4 && (mask & 16) != 0) sum += Math.Max(0, 255 - all);   // jungle: what the four channels leave
        return Mathf.Clamp(sum / 255f, 0f, 1f);
    }

    // World noise the placements' Range windows read: two octaves of value noise, contrast-stretched so the whole 0..1
    // range occurs (each species of a biome owns a slice of it).
    static float NeNoise(float x, float z)
    {
        float n = NeVNoise(x * 0.045f, z * 0.045f) * 0.65f + NeVNoise(x * 0.16f + 31.7f, z * 0.16f - 12.3f) * 0.35f;
        return Mathf.Clamp((n - 0.5f) * 2.1f + 0.5f, 0f, 1f);
    }
    static float NeHash(int x, int z) { uint h = (uint)(x * 374761393 + z * 668265263); h = (h ^ (h >> 13)) * 1274126177u; return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777215f; }
    static float NeVNoise(float x, float z)
    {
        int ix = Mathf.FloorToInt(x), iz = Mathf.FloorToInt(z);
        float fx = x - ix, fz = z - iz;
        fx = fx * fx * (3f - 2f * fx); fz = fz * fz * (3f - 2f * fz);
        return Mathf.Lerp(Mathf.Lerp(NeHash(ix, iz), NeHash(ix + 1, iz), fx), Mathf.Lerp(NeHash(ix, iz + 1), NeHash(ix + 1, iz + 1), fx), fz);
    }

    // ---------------------------------------------------------------- atmosphere: haze, ground fog, dust
    // The game's climate (assets/bundled/prefabs/world/climate.prefab, Climate component): per biome AerialDensity (distance
    // haze), FogDensity and FogColorGrad (the low biome fog), each keyed Dawn / Noon / Dusk / Night, and FogHeightFalloff.
    // In clear weather the editor's fog becomes that, blended by the biomes under the camera and by the time of day
    // (scaled into Godot's exponential fog; the game's own fog model is not the same, so the densities are calibrated by
    // eye against the game). Other weather presets keep the editor's weather fog.
    sealed class NeBiomeAtmo { public float[] Aerial = new float[4], Fog = new float[4]; public Color[] Col = new Color[4]; public float Falloff = 0.09f; }
    NeBiomeAtmo[] _neClimate;   // arid, temperate, tundra, arctic, jungle
    string _neAtmoKey;
    int _neAtmoFrame;
    GpuParticles3D _neDust;
    int _neDustBiome = -1;
    static readonly string[] NeBiomeNames = { "Arid", "Temperate", "Tundra", "Arctic", "Jungle" };
    static readonly string[] NeTodKeys = { "Dawn", "Noon", "Dusk", "Night" };

    void NeLoadClimate()
    {
        if (_neClimate != null) return;
        try
        {
            var go = ResolveDataGo("assets/bundled/prefabs/world/climate.prefab");
            if (go == null) { GD.Print("[nenv] climate prefab not found"); return; }
            go.EnsureLinks();
            foreach (var cp in go.m_Components)
            {
                if (!cp.TryGet(out var c) || c is not MonoBehaviour mb) continue;
                var d = mb.ToType();
                if (d == null || !d.Contains("Temperate")) continue;
                var res = new NeBiomeAtmo[5];
                for (int b = 0; b < 5; b++)
                {
                    var bd = AsDict(d[NeBiomeNames[b]]);
                    if (bd == null) continue;
                    var a = new NeBiomeAtmo { Falloff = IOF(bd, "FogHeightFalloff", 0.09f) };
                    var ad = AsDict(bd["AerialDensity"]); var fd = AsDict(bd["FogDensity"]); var cd = AsDict(bd["FogColorGrad"]);
                    for (int t = 0; t < 4; t++)
                    {
                        a.Aerial[t] = IOF(ad, NeTodKeys[t], 0.004f);
                        a.Fog[t] = IOF(fd, NeTodKeys[t], 0.05f);
                        a.Col[t] = NeColor(cd?[NeTodKeys[t]], new Color(0.85f, 0.92f, 1f));
                    }
                    res[b] = a;
                }
                for (int b = 0; b < 5; b++) res[b] ??= res[1] ?? new NeBiomeAtmo();
                _neClimate = res;
                return;
            }
        }
        catch (Exception e) { GD.PrintErr("[nenv] climate: " + e.Message); }
    }

    static Color NeColor(object o, Color def)
    {
        if (AsDict(o) is { } d && d.Contains("r")) return new Color(IOF(d, "r", def.R), IOF(d, "g", def.G), IOF(d, "b", def.B));
        if (o is System.Collections.IList l && l.Count >= 3) return new Color(Convert.ToSingle(l[0]), Convert.ToSingle(l[1]), Convert.ToSingle(l[2]));
        return def;
    }

    // Biome weights at a point (0..1, sum 1).
    float[] NeBiomeWeights(float x, float z)
    {
        var w = new float[5];
        var b = _biomeMap?.data; int br = _biomeRes;
        if (b == null || br < 2) { w[1] = 1f; return w; }
        int plane = br * br, chans = Math.Min(_biomeChannels, 5);
        float mps = _heightSize / (float)br, h0 = _heightSize * 0.5f;
        int c = Math.Clamp((int)((x + h0) / mps), 0, br - 1), r = Math.Clamp((int)((z + h0) / mps), 0, br - 1);
        float sum = 0f;
        for (int k = 0; k < chans; k++) { w[k] = b[k * plane + r * br + c]; sum += w[k]; }
        if (chans == 4) { w[4] = Math.Max(0f, 255f - sum); sum += w[4]; }
        if (sum <= 0f) { w[1] = 1f; return w; }
        for (int k = 0; k < 5; k++) w[k] /= sum;
        return w;
    }

    // Hook (ApplyTimeOfDay, after the weather fog, before EnvFxBase captures it).
    void NativeAtmosphere()
    {
        if (!_neActive || _neClimate == null || _env == null || _weather != 0)
        {
            if (_env != null) { _env.VolumetricFogEnabled = false; _env.FogAerialPerspective = 0f; }   // the editor's fog
            return;
        }
        var cam = GetViewport()?.GetCamera3D() ?? _cam;
        var cp = cam?.GlobalPosition ?? Vector3.Zero;
        var bw = NeBiomeWeights(cp.X, cp.Z);
        // time of day keys: night 0 h, dawn 6 h, noon 12 h, dusk 18 h (linear between them)
        float h = _timeOfDay;
        var tw = new float[4];
        if (h < 6f) { tw[3] = 1f - h / 6f; tw[0] = h / 6f; }
        else if (h < 12f) { tw[0] = 1f - (h - 6f) / 6f; tw[1] = (h - 6f) / 6f; }
        else if (h < 18f) { tw[1] = 1f - (h - 12f) / 6f; tw[2] = (h - 12f) / 6f; }
        else { tw[2] = 1f - (h - 18f) / 6f; tw[3] = (h - 18f) / 6f; }
        float aerial = 0f, fog = 0f; var col = new Color(0, 0, 0);
        for (int b = 0; b < 5; b++)
        {
            if (bw[b] <= 0f) continue;
            var a = _neClimate[b];
            for (int t = 0; t < 4; t++)
            {
                float k = bw[b] * tw[t];
                aerial += a.Aerial[t] * k; fog += a.Fog[t] * k;
                col += a.Col[t] * k;
            }
        }
        float day = Mathf.Clamp(Mathf.Sin(Mathf.Pi * (h - 6f) / 12f), 0f, 1f);
        var lit = new Color(col.R, col.G, col.B) * (0.06f + 0.94f * day);
        // distance haze: Godot exponential fog, taking the sky's colour in the distance
        _env.FogDensity = Mathf.Max(aerial * 0.01f, 0.00003f);
        _env.FogLightColor = lit;
        _env.FogAerialPerspective = 0.35f;
        // low biome fog: a thin volumetric layer (Forward+ only; the Compatibility renderer ignores it)
        _env.VolumetricFogEnabled = true;
        _env.VolumetricFogDensity = Mathf.Clamp(fog * 0.0012f, 0f, 0.002f);
        _env.VolumetricFogAlbedo = new Color(col.R, col.G, col.B);
        _env.VolumetricFogLength = 96f;
        _env.VolumetricFogDetailSpread = 2f;
        _env.VolumetricFogSkyAffect = 0f;
        _env.VolumetricFogAmbientInject = 0.3f;
    }

    // Per frame (NativeEnvTick): the haze follows the biome under the camera (re-applied when it changes), the dust follows the camera.
    void NeAtmosphereTick(Vector3 cp)
    {
        if (++_neAtmoFrame % 15 == 0 && _neClimate != null && _weather == 0)
        {
            var bw = NeBiomeWeights(cp.X, cp.Z);
            string key = string.Join(",", bw.Select(v => Mathf.Round(v * 20f)));
            if (key != _neAtmoKey) { bool first = _neAtmoKey == null; _neAtmoKey = key; if (!first) ApplyTimeOfDay(); }
        }
        NeDustTick(cp);
    }

    // Dust drifting in the air around the camera: tiny lit motes (more and tan in arid land, few in snow), off in rain
    // and storms (their own effects) and underground.
    void NeDustTick(Vector3 cp)
    {
        if (!GodotObject.IsInstanceValid(_neRoot)) return;
        bool want = _weather == 0 || _weather == 1 || _weather == 3;
        int biome = BiomeAt(cp.X, cp.Z);
        if (!GodotObject.IsInstanceValid(_neDust))
        {
            _neDust = null;
            if (!want) return;
            var tex = new GradientTexture2D
            {
                Width = 32, Height = 32, Fill = GradientTexture2D.FillEnum.Radial,
                FillFrom = new Vector2(0.5f, 0.5f), FillTo = new Vector2(1f, 0.5f),
                Gradient = new Gradient { Colors = new[] { new Color(1, 1, 1, 1), new Color(1, 1, 1, 0) }, Offsets = new[] { 0f, 1f } },
            };
            var mat = new StandardMaterial3D
            {
                AlbedoTexture = tex, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles, VertexColorUseAsAlbedo = true,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.PerVertex, DisableReceiveShadows = false,
            };
            var ramp = new Gradient { Colors = new[] { new Color(1, 1, 1, 0), new Color(1, 1, 1, 1), new Color(1, 1, 1, 1), new Color(1, 1, 1, 0) }, Offsets = new[] { 0f, 0.2f, 0.8f, 1f } };
            var pm = new ParticleProcessMaterial
            {
                EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Box, EmissionBoxExtents = new Vector3(18f, 6f, 18f),
                Gravity = new Vector3(0f, -0.02f, 0f), Direction = new Vector3(1f, 0.2f, 0.3f), Spread = 180f,
                InitialVelocityMin = 0.05f, InitialVelocityMax = 0.35f,
                ScaleMin = 0.5f, ScaleMax = 1.6f,
                TurbulenceEnabled = true, TurbulenceNoiseStrength = 0.6f, TurbulenceNoiseScale = 6f,
                ColorRamp = new GradientTexture1D { Gradient = ramp },
            };
            _neDust = new GpuParticles3D
            {
                Name = "NativeDust", Amount = 700, Lifetime = 9.0, Preprocess = 9.0, LocalCoords = false,
                ProcessMaterial = pm, DrawPass1 = new QuadMesh { Size = new Vector2(0.04f, 0.04f), Material = mat },
                VisibilityAabb = new Aabb(new Vector3(-30f, -15f, -30f), new Vector3(60f, 30f, 60f)),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            _neDust.SetMeta(PickIgnoreMeta, true);
            _neRoot.AddChild(_neDust);
            _neDustBiome = -1;
        }
        float ground = NeHeight(cp.X, cp.Z);
        bool under = cp.Y < 0f && ground < 0f;   // underwater: the water effects take over
        _neDust.Emitting = want && !under && cp.Y - ground < 60f;
        _neDust.GlobalPosition = new Vector3(cp.X, Math.Max(cp.Y, ground + 4f), cp.Z);
        if (biome != _neDustBiome)
        {
            _neDustBiome = biome;
            // arid: dense tan dust; arctic: a few ice glints; else pale pollen-like motes
            var tint = biome == 0 ? new Color(0.92f, 0.80f, 0.62f, 0.55f) : biome == 3 ? new Color(0.95f, 0.97f, 1f, 0.4f) : new Color(1f, 0.97f, 0.88f, 0.45f);
            float amt = (biome == 0 ? 1f : biome == 3 ? 0.35f : 0.6f) * (_weather == 3 ? 1.6f : 1f) * Mathf.Clamp(_gfx.Vegetation, 0.3f, 1f);
            _neDust.AmountRatio = Mathf.Clamp(amt, 0.05f, 1f);
            if (_neDust.ProcessMaterial is ParticleProcessMaterial pm2) pm2.Color = tint;
        }
    }
}
