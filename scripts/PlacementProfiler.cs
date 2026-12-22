using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Prefab placement profiler (batch 15 place15). DebugPlace(...) → "started"; poll DebugPlaceResult().
// mapPath: opened first when it exists; otherwise genSize > 0 generates a procedural map (genSeed) and saves it there.
// phases (comma list): single (each of singlePaths: library arm + click cold, then 3 warm clicks), monument (same for
// `monument`), brush (Prefab Brush stroke with brushPaths until brushCount are placed, undo), paste / dup (copy+paste and
// duplicate of pasteCount small prefabs, undo), custom (save customCount prefabs as a custom prefab, load + place, undo),
// copypaste (CopyPaste import of `cpFile`), mcp (prefab_place batch of pasteCount). Each op: ms of the call, ms of the next
// 3 frames, MB allocated, and the build-phase split (PlacementProfile buckets).
public partial class Main
{
    string _placementProfilerResult = "";


    async Task<string> PlacementProfilerOp(string name, System.Action a, int after = 3)
    {
        await LvFrames(2);
        PlacementProfile.Reset();
        long b0 = System.GC.GetAllocatedBytesForCurrentThread();
        double tx0 = _swTex.Elapsed.TotalMilliseconds, tn0 = _swNrm.Elapsed.TotalMilliseconds; int miss0 = _pwTexMiss;
        double t0 = _peSw.Elapsed.TotalMilliseconds;
        a();
        double t1 = _peSw.Elapsed.TotalMilliseconds;
        double texMs = _swTex.Elapsed.TotalMilliseconds - tx0, nrmMs = _swNrm.Elapsed.TotalMilliseconds - tn0;
        long b1 = System.GC.GetAllocatedBytesForCurrentThread();
        string split = PlacementProfile.Report() + (texMs + nrmMs >= 0.5 ? $" (textures {texMs:0.0} normals {nrmMs:0.0}, {_pwTexMiss - miss0} decoded here)" : "");
        var fr = new List<double>(); double last = t1;
        for (int i = 0; i < after; i++) { await LvFrames(1); double now = _peSw.Elapsed.TotalMilliseconds; fr.Add(now - last); last = now; }
        string s = $"{name}={t1 - t0:0.0}ms (+{string.Join("/", fr.Select(x => x.ToString("0")))}) {(b1 - b0) / 1048576.0:0.0}MB [{split}]";
        GD.Print("[placement] " + s);
        return s;
    }

    // "map:N" = the N-th most common small prefab of the open map (0-based); anything else is a prefab path.
    string PlacementProfilerPath(string t)
    {
        if (!t.StartsWith("map:")) return t;
        int n = int.Parse(t.Substring(4));
        return PeLive().Where(i => !PeBig(i)).GroupBy(i => PathOf(i)).OrderByDescending(g => g.Count()).Skip(n).Select(g => g.Key).FirstOrDefault();
    }

    // Screenshot compare (eval between gd.py shots): mode 0 = fresh build of `path` at the test spot (templates off) with the
    // camera on it, 1 = the same through a template copy, 2 = remove it.
    Node3D _placementProfilerShot;


    Vector3 PlacementProfilerLandSpot()
    {
        float h = _heightSize > 0 ? _heightSize : 1000f;
        Vector3 best = Vector3.Zero; float bd = float.MaxValue;
        for (float x = -h * 0.4f; x <= h * 0.4f; x += h / 40f)
            for (float z = -h * 0.4f; z <= h * 0.4f; z += h / 40f)
            {
                float y = SampleTerrain(x, z);
                if (y < 8f || y > 80f) continue;
                float d = x * x + z * z;
                if (d < bd) { bd = d; best = new Vector3(x, y, z); }
            }
        return best;
    }

    void PlacementProfilerView(Vector3 c) { float y = SampleTerrain(c.X, c.Z); LvLookAt(new Vector3(c.X, y, c.Z), new Vector3(c.X, y + 60f, c.Z + 100f)); }

    async Task PlacementProfilerRun(string phases, string singlePaths, string brushPaths, int brushCount, int pasteCount, string monument, int customCount, int genSize, int genSeed, string mapPath)
    {
        var lines = new List<string>();
        var ph = new HashSet<string>(phases.Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries));
        double cap0 = _memCapGb;
        if (MemCapGb < 28) _memCapGb = 28;   // the shared-prefs RAM cap must not unload caches while measuring
        try
        {
            if (!string.IsNullOrEmpty(mapPath) && System.IO.File.Exists(mapPath))
            {
                if (MapFile != mapPath)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    _ = ReloadMapAsync(mapPath);
                    for (int k = 0; k < 5; k++) await LvFrames(1);
                    for (int k = 0; k < 40000 && (MapLoading || BusyActive); k++) await LvFrames(1);
                    await LvFrames(30);
                    lines.Add($"opened {System.IO.Path.GetFileName(mapPath)} in {sw.Elapsed.TotalSeconds:0} s");
                }
            }
            else if (genSize > 0)
            {
                if (_genValues.Count == 0) LoadGenSettings();
                _genValues["map.size"] = genSize.ToString(); _genValues["map.seed"] = genSeed.ToString();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await RunProcGen();
                for (int k = 0; k < 5; k++) await LvFrames(1);
                for (int k = 0; k < 40000 && (MapLoading || BusyActive); k++) await LvFrames(1);
                await LvFrames(30);
                lines.Add($"gen {genSize}/{genSeed}: {instances.Count} prefabs in {sw.Elapsed.TotalSeconds:0} s");
                if (!string.IsNullOrEmpty(mapPath)) { System.IO.File.Copy(MapFile, mapPath, true); lines.Add("copied to " + mapPath); }
            }
            if (world == null) { _placementProfilerResult = "fail: no map"; return; }
            var live = PeLive();
            lines.Add($"map={System.IO.Path.GetFileName(MapFile)} size={_heightSize} live={live.Count} threads={System.Environment.ProcessorCount}");
            var spot = PlacementProfilerLandSpot();
            PlacementProfilerView(spot); Select(null);
            await LvFrames(10);
            var vs = GetViewport().GetVisibleRect().Size;
            bool ab = ph.Contains("ab");
            foreach (bool on in ab ? new[] { false, true } : new[] { !_ptOff })
            {
            if (ab) { _ptOff = !on; _pwOff = !on; PlaceTplClear(); lines.Add(on ? "--- new: templates + parallel warm-up" : "--- old: no templates, no warm-up"); await LvFrames(2); }
            if (ph.Contains("single") || ph.Contains("monument"))
            {
                var list = new List<string>();
                if (ph.Contains("single")) list.AddRange(singlePaths.Split('|', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries).Select(PlacementProfilerPath));
                if (ph.Contains("monument") && !string.IsNullOrEmpty(monument)) list.Add(monument);
                foreach (var p in list)
                {
                    string nm = System.IO.Path.GetFileNameWithoutExtension(p);
                    int u0 = _undoTop;
                    if (ab) { PurgeClearCaches(); PurgeEvictAssets(); PurgeCollect(); await LvFrames(3); }   // the same prefab cold again
                    lines.Add(await PlacementProfilerOp($"{nm} arm(cold)", () => BeginPlace(p)));
                    lines.Add(await PlacementProfilerOp($"{nm} click(cold)", () => PlaceAt(vs * 0.5f)));
                    for (int k = 0; k < 3; k++) lines.Add(await PlacementProfilerOp($"{nm} click(warm)", () => PlaceAt(vs * 0.5f + new Vector2(40 * (k + 1), 0))));
                    lines.Add(await PlacementProfilerOp($"{nm} arm(warm)", () => BeginPlace(p)));
                    CancelPlace();
                    while (_undoTop > u0) Undo();
                    await LvFrames(3);
                }
            }
            if (ph.Contains("brush"))
            {
                var keep = (_brushItems.ToList(), _brushRadius, _brushPerStamp, _brushSpacing, _brushErase);
                _brushItems.Clear();
                foreach (var p in brushPaths.Split('|', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries))
                    _brushItems.Add(new BrushItem { Path = PlacementProfilerPath(p), MinScale = 0.8f, MaxScale = 1.2f, RotY = true });
                _brushRadius = 10f; _brushPerStamp = 4; _brushSpacing = 6f; _brushErase = false;
                int u0 = _undoTop, n0 = instances.Count;
                double stampMs = 0, maxStamp = 0; int stamps = 0;
                await LvFrames(2);
                PlacementProfile.Reset();
                _brushStroke.Clear(); _brushEraseOps.Clear(); _brushStrokeErase = false; _brushHasLast = false;
                float x = spot.X - 150f, z = spot.Z;
                var fr = new List<double>();
                double tw = _peSw.Elapsed.TotalMilliseconds;
                while (_brushStroke.Count < brushCount && stamps < brushCount * 4)
                {
                    double t0 = _peSw.Elapsed.TotalMilliseconds;
                    BrushStampAt(x, z); stamps++;
                    double dt = _peSw.Elapsed.TotalMilliseconds - t0; stampMs += dt; maxStamp = System.Math.Max(maxStamp, dt);
                    x += 6f; if (x > spot.X + 150f) { x = spot.X - 150f; z += 12f; }
                    double f0 = _peSw.Elapsed.TotalMilliseconds; await LvFrames(1); fr.Add(_peSw.Elapsed.TotalMilliseconds - f0);
                }
                string split = PlacementProfile.Report();
                double tc = _peSw.Elapsed.TotalMilliseconds;
                BrushStrokeCommit();
                double commit = _peSw.Elapsed.TotalMilliseconds - tc;
                int placed = instances.Count - n0;
                fr.Sort();
                lines.Add($"brush{placed}: stamps={stamps} stampTotal={stampMs:0}ms avg={stampMs / System.Math.Max(1, stamps):0.0} max={maxStamp:0.0} commit={commit:0.0}ms wall={tc - tw:0}ms frame p50={fr[fr.Count / 2]:0} max={fr[^1]:0} [{split}]");
                GD.Print("[placement] " + lines[^1]);
                while (_undoTop > u0) Undo();
                _brushItems.Clear(); _brushItems.AddRange(keep.Item1); _brushRadius = keep.Item2; _brushPerStamp = keep.Item3; _brushSpacing = keep.Item4; _brushErase = keep.Item5;
                await LvFrames(3);
            }
            if (ph.Contains("paste") || ph.Contains("dup") || ph.Contains("custom"))
            {
                var rnd = new System.Random(5);
                var some = live.Where(i => !PeBig(i)).OrderBy(_ => rnd.Next()).Take(pasteCount).ToList();
                if (ph.Contains("paste"))
                {
                    int u0 = _undoTop;
                    PeSelect(some.ToList());
                    lines.Add(await PlacementProfilerOp($"copy{some.Count}", CopySelected));
                    lines.Add(await PlacementProfilerOp($"paste{some.Count}", () => PasteClipboard(vs * 0.5f)));
                    lines.Add(await PlacementProfilerOp("undoPaste", Undo));
                    while (_undoTop > u0) Undo();
                    Select(null);
                }
                if (ph.Contains("dup"))
                {
                    int u0 = _undoTop;
                    PeSelect(some.ToList());
                    lines.Add(await PlacementProfilerOp($"duplicate{some.Count}", DuplicateSelected));
                    while (_undoTop > u0) Undo();
                    Select(null);
                }
                if (ph.Contains("custom"))
                {
                    var c = spot;
                    var near = live.Where(i => !PeBig(i)).OrderBy(i => i.Node.GlobalPosition.DistanceSquaredTo(c)).Take(customCount).ToList();
                    PeSelect(near);
                    string file = SaveCustomPrefab();
                    if (file == null) lines.Add("custom: save failed");
                    else
                    {
                        int u0 = _undoTop;
                        lines.Add(await PlacementProfilerOp($"customLoad{near.Count}", () => LoadCustomGroup(file)));
                        _customMode = true; _customYaw = 0f;
                        lines.Add(await PlacementProfilerOp($"customGhost{near.Count}", UpdateCustomGhost));
                        lines.Add(await PlacementProfilerOp($"customPlace{near.Count}", () => PlaceCustomGroup(c.X + 200f, c.Z)));
                        lines.Add(await PlacementProfilerOp($"customPlace{near.Count}(2)", () => PlaceCustomGroup(c.X - 200f, c.Z)));
                        _customMode = false; UpdateCustomGhost();
                        while (_undoTop > u0) Undo();
                        try { System.IO.File.Delete(file); } catch { }
                    }
                    Select(null);
                }
            }
            lines.Add(PtStats());
            }
            if (ab) { _ptOff = false; _pwOff = false; }
            if (ph.Contains("foliage"))
            {
                // the same monuments cold with the arrays checked against the GPU read-back
                PurgeClearCaches(); PurgeEvictAssets(); PurgeCollect(); await LvFrames(3);
                _meshCpuCheck = true; _meshCpuHit = _meshCpuMiss = _meshCpuBad = 0; _meshCpuMaxErr = 0f;
                int u0 = _undoTop;
                foreach (var p in singlePaths.Split('|', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries).Append(monument))
                {
                    var go = bundles.ResolveGameObject(p); if (go == null) continue;
                    var n = PlacePrefabXf(go, p, new Transform3D(Basis.Identity, spot)); if (n != null) PlacementProfilerDrop(n, new List<Node3D>());
                }
                _meshCpuCheck = false;
                lines.Add($"foliage arrays {(_meshCpuBad == 0 && _meshCpuHit > 0 ? "ok" : "FAIL")}: {_meshCpuHit} meshes from kept arrays ({_meshCpuMiss} read back), {_meshCpuBad} surfaces differ in layout, max difference {_meshCpuMaxErr:0.#####} (position / bounds, normal, uv)");
                await LvFrames(3);
            }
            if (ph.Contains("verify"))
            {
                var vl = live.GroupBy(i => PathOf(i)).Select(g => g.Key).Where(p => p != null).ToList();
                vl.AddRange(singlePaths.Split('|', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries).Select(PlacementProfilerPath));
                if (!string.IsNullOrEmpty(monument)) vl.Add(monument);
                lines.Add(PlacementProfilerVerify(vl.Distinct().ToList(), spot));
                await LvFrames(3);
            }
            _placementProfilerResult = string.Join("\n", lines);
        }
        catch (System.Exception e) { _placementProfilerResult = string.Join("\n", lines) + "\nEXCEPTION " + e; }
        finally { _memCapGb = cap0; }
        GD.Print("[placement] done\n" + _placementProfilerResult);
    }
}

public partial class Main
{
    // Template copy vs fresh build: node trees (class, name, transform, visibility, meshes, materials, LOD ranges, metas) and
    // build registrations (colliders, fx / sound markers, tags, volume / water nodes) must be the same. Each prefab at two
    // spots in different biomes: fresh build, then template builds (the third one a copy) at the first, fresh + template at the second.
    string PlacementProfilerVerify(List<string> paths, Vector3 at)
    {
        var fails = new List<string>();
        int checkedN = 0, copies = 0, skipped = 0;
        Vector3 at2 = at; int b1 = BiomeAt(at.X, at.Z);
        float h = _heightSize > 0 ? _heightSize : 1000f;
        for (float x = -h * 0.45f; x <= h * 0.45f && at2 == at; x += h / 30f)
            for (float z = -h * 0.45f; z <= h * 0.45f; z += h / 30f)
                if (SampleTerrain(x, z) > 5f && BiomeAt(x, z) != b1) { at2 = new Vector3(x, SampleTerrain(x, z), z); break; }
        bool off0 = _ptOff;
        foreach (var path in paths)
        {
            var go = bundles.ResolveGameObject(path);
            if (go == null || IsTriggerVolume(path)) { skipped++; continue; }
            foreach (var spot in new[] { at, at2 })
            {
                bool first = spot == at;
                var xf = new Transform3D(new Basis(Vector3.Up, 0.7f), new Vector3(spot.X, SampleTerrain(spot.X, spot.Z), spot.Z));
                var c0 = PtCounts();
                _ptOff = true;
                var a = PlacePrefabXf(go, path, xf);
                var ra = PlacementProfilerRegs(a, c0);
                _ptOff = false;
                Node3D b = null; int hits0 = _ptHits;
                var tmp = new List<Node3D>();
                int[] cb = PtCounts();
                for (int k = 0; k < (first ? 3 : 1); k++) { cb = PtCounts(); var n = PlacePrefabXf(go, path, xf); if (n != null) tmp.Add(n); b = n; }
                if (_ptHits > hits0) copies++;
                var rb = PlacementProfilerRegs(b, cb);
                checkedN++;
                string nm = System.IO.Path.GetFileNameWithoutExtension(path) + (first ? "" : "@2");
                if ((a == null) != (b == null)) fails.Add($"{nm}: null mismatch");
                else if (a != null)
                {
                    string d = PlacementProfilerTreeDiff(a, b, "");
                    if (d != null) fails.Add($"{nm}: {d}");
                    else if (ra != rb) fails.Add($"{nm}: registrations differ: {ra} vs {rb}");
                }
                PlacementProfilerDrop(a, tmp);
            }
        }
        _ptOff = off0;
        string r = $"verify {(fails.Count == 0 ? "ok" : "FAIL")}: {checkedN} builds of {paths.Count} prefabs, {copies} served from templates, {skipped} skipped, biomes {b1}/{BiomeAt(at2.X, at2.Z)}; {PtStats()}" + (fails.Count > 0 ? " | " + string.Join(" | ", fails.Take(12)) : "");
        GD.Print("[placement] " + r);
        return r;
    }

    // registrations a build added since c0, as text with node paths relative to its root
    string PlacementProfilerRegs(Node3D root, int[] c0)
    {
        if (root == null) return "";
        var sb = new System.Text.StringBuilder();
        string P(Node n) => n == null || !GodotObject.IsInstanceValid(n) ? "dead" : System.Text.RegularExpressions.Regex.Replace(root.GetPathTo(n).ToString(), @"[@_](MeshInstance3D|Node3D|Label3D)[@_]\d+", "#$1#");   // generated names differ between any two builds
        for (int i = c0[0]; i < _volSpecs.Count; i++) { var s = _volSpecs[i]; if (!GodotObject.IsInstanceValid(s.Host)) continue; sb.Append($"V{P(s.Host)}:{s.Kind}:{s.Center}:{s.Size}:{s.Radius}:{s.Height}:{s.Trigger}:{s.Layer}:{s.Mesh?.GetInstanceId()}:{_noMeshCols.Contains(s)}:{(_specTags.TryGetValue(s, out int tg) ? tg : -1)};"); }
        for (int i = c0[1]; i < _fxMarkers.Count; i++) if (GodotObject.IsInstanceValid(_fxMarkers[i].Node)) sb.Append($"F{P(_fxMarkers[i].Node)}:{_fxMarkers[i].IsRoot}:{_fxMarkers[i].Ps?.m_PathID};");
        for (int i = c0[2]; i < _fxSounds.Count; i++) if (GodotObject.IsInstanceValid(_fxSounds[i].Node)) sb.Append($"S{P(_fxSounds[i].Node)}:{_fxSounds[i].Kind};");
        for (int i = c0[3]; i < _animHosts.Count; i++) if (GodotObject.IsInstanceValid(_animHosts[i].host)) sb.Append($"A{P(_animHosts[i].host)};");
        for (int i = c0[4]; i < _ioEmb.Count; i++) if (GodotObject.IsInstanceValid(_ioEmb[i].host)) sb.Append($"I{P(_ioEmb[i].host)};");
        for (int i = c0[5]; i < _envVols.Count; i++) if (GodotObject.IsInstanceValid(_envVols[i].Host)) sb.Append($"E{P(_envVols[i].Host)}:{_envHosts.Contains(_envVols[i].Host)};");
        for (int i = c0[8]; i < _volumeNodes.Count; i++) if (GodotObject.IsInstanceValid(_volumeNodes[i])) sb.Append($"N{P(_volumeNodes[i])};");
        for (int i = c0[10]; i < _waterBodies.Count; i++) if (GodotObject.IsInstanceValid(_waterBodies[i])) sb.Append($"W{P(_waterBodies[i])};");
        for (int i = c0[11]; i < _simTagged.Count; i++) if (GodotObject.IsInstanceValid(_simTagged[i].Host)) sb.Append($"T{P(_simTagged[i].Host)}:{_simTagged[i].Kind};");
        int safe = 0; foreach (var hst in _safeZoneHosts) if (GodotObject.IsInstanceValid(hst) && root.IsAncestorOf(hst)) safe++;
        sb.Append($"Z{safe}");
        return sb.ToString();
    }

    // generated node names ("@MeshInstance3D@123", LOD siblings "_MeshInstance3D_123_LOD1") differ between any two builds
    static string PlacementProfilerGen(string n) => System.Text.RegularExpressions.Regex.Replace(n, @"[@_](MeshInstance3D|Node3D|Label3D)[@_]\d+", "#$1#");

    static string PlacementProfilerTreeDiff(Node a, Node b, string at)
    {
        if (a.GetClass() != b.GetClass()) return $"{at}: class {a.GetClass()} vs {b.GetClass()}";
        string an = a.Name, bn = b.Name;
        if (PlacementProfilerGen(an) != PlacementProfilerGen(bn)) return $"{at}: name {an} vs {bn}";
        string here = at + "/" + a.Name;
        if (a is Node3D a3 && b is Node3D b3)
        {
            if (!a3.Transform.IsEqualApprox(b3.Transform)) return $"{here}: transform";
            if (a3.Visible != b3.Visible) return $"{here}: visible";
            if (a3.VisibilityParent != b3.VisibilityParent) return $"{here}: visibility parent {a3.VisibilityParent} vs {b3.VisibilityParent}";
        }
        if (a is GeometryInstance3D ga && b is GeometryInstance3D gb)
        {
            if (ga.CastShadow != gb.CastShadow || ga.VisibilityRangeBegin != gb.VisibilityRangeBegin || ga.VisibilityRangeEnd != gb.VisibilityRangeEnd || ga.VisibilityRangeEndMargin != gb.VisibilityRangeEndMargin || ga.VisibilityRangeFadeMode != gb.VisibilityRangeFadeMode)
                return $"{here}: shadow/range {ga.CastShadow}/{ga.VisibilityRangeBegin}-{ga.VisibilityRangeEnd} vs {gb.CastShadow}/{gb.VisibilityRangeBegin}-{gb.VisibilityRangeEnd}";
            if (ga.MaterialOverride != gb.MaterialOverride || ga.MaterialOverlay != gb.MaterialOverlay) return $"{here}: material override";
            if (ga.Layers != gb.Layers || ga.GIMode != gb.GIMode || ga.LodBias != gb.LodBias) return $"{here}: layers/gi/lod bias";
        }
        if (a is MeshInstance3D ma && b is MeshInstance3D mb)
        {
            if (ma.Mesh != mb.Mesh) return $"{here}: mesh {ma.Mesh?.ResourceName} vs {mb.Mesh?.ResourceName}";
            int sc = ma.Mesh == null ? 0 : ma.GetSurfaceOverrideMaterialCount();   // a mesh dropped after its materials were set (FixMaterialOrder) keeps a stale count
            if (ma.Mesh != null && sc != mb.GetSurfaceOverrideMaterialCount()) return $"{here}: surface count {sc} vs {mb.GetSurfaceOverrideMaterialCount()} (mesh {ma.Mesh?.GetSurfaceCount()} {ma.Mesh?.ResourceName})";
            for (int i = 0; i < sc; i++) if (ma.GetSurfaceOverrideMaterial(i) != mb.GetSurfaceOverrideMaterial(i)) return $"{here}: surface {i} material {ma.GetSurfaceOverrideMaterial(i)?.ResourceName} vs {mb.GetSurfaceOverrideMaterial(i)?.ResourceName}";
        }
        if (a is Label3D la && b is Label3D lb && la.Text != lb.Text) return $"{here}: label";
        var ka = a.GetMetaList(); var kb = b.GetMetaList();
        if (ka.Count != kb.Count) return $"{here}: meta count {ka.Count} vs {kb.Count}";
        foreach (var k in ka) if (!b.HasMeta(k) || a.GetMeta(k).ToString() != b.GetMeta(k).ToString()) return $"{here}: meta {k}";
        if (a.GetScript().VariantType != b.GetScript().VariantType) return $"{here}: script";
        if (a.Owner != null || b.Owner != null) return $"{here}: owner {a.Owner?.Name} vs {b.Owner?.Name}";
        int n = a.GetChildCount();
        if (n != b.GetChildCount()) return $"{here}: children {n} vs {b.GetChildCount()}";
        for (int i = 0; i < n; i++) { var d = PlacementProfilerTreeDiff(a.GetChild(i), b.GetChild(i), here); if (d != null) return d; }
        return null;
    }

    // free verifier builds and drop what they registered
    void PlacementProfilerDrop(Node3D a, List<Node3D> more)
    {
        var dead = new HashSet<Node>();
        void Mark(Node n) { if (n == null || !GodotObject.IsInstanceValid(n)) return; dead.Add(n); foreach (var c in n.GetChildren()) Mark(c); }
        Mark(a); foreach (var n in more) Mark(n);
        foreach (var s in _volSpecs) if (s.Host != null && dead.Contains(s.Host)) { _noMeshCols.Remove(s); _specTags.Remove(s); }
        _volSpecs.RemoveAll(s => s.Host != null && dead.Contains(s.Host));
        _fxMarkers.RemoveAll(m => dead.Contains(m.Node)); _fxSounds.RemoveAll(m => dead.Contains(m.Node));
        _animHosts.RemoveAll(m => dead.Contains(m.host)); _ioEmb.RemoveAll(m => dead.Contains(m.host)); _envVols.RemoveAll(m => dead.Contains(m.Host));
        _envHosts.RemoveWhere(dead.Contains); _safeZoneHosts.RemoveWhere(dead.Contains); _volumeNodes.RemoveAll(dead.Contains);
        _waterBodies.RemoveAll(dead.Contains); _simTagged.RemoveAll(m => dead.Contains(m.Host));
        a?.Free(); foreach (var n in more) if (GodotObject.IsInstanceValid(n)) n.Free();
    }
}

// Placement timers (ms per bucket during an op): template copies, their registrations, template packing, first-build warm-up.
static class PlacementProfile
{
    public static readonly string[] Names = { "clone", "reg", "pack", "warm" };
    public static readonly long[] T = new long[Names.Length];
    public static readonly int[] N = new int[Names.Length];
    public static long Now() => System.Diagnostics.Stopwatch.GetTimestamp();
    public static void Add(int k, ref long t) { long n = System.Diagnostics.Stopwatch.GetTimestamp(); T[k] += n - t; N[k]++; t = n; }
    public static void Reset() { System.Array.Clear(T); System.Array.Clear(N); }
    public static string Report()
    {
        var sb = new System.Text.StringBuilder();
        for (int k = 0; k < Names.Length; k++)
            if (T[k] > 0) sb.Append($"{Names[k]}={T[k] * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.0} ");
        return sb.ToString().TrimEnd();
    }
}
