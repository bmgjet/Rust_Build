using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// FPS modes (Graphics tab, part of the presets): game LOD from the bundles + LOD distance, per-category maximum
// render distance, terrain occlusion culling (also hides underground interiors seen from above), small-object
// shadows. Prefs in [gfx2]. Ranges are recomputed on every settings change and for prefabs placed later (PerfTick).
public partial class Main
{
    sealed class PerfSettings
    {
        public bool LodOn = true;
        public float LodBias = 1f;
        public float[] CatMax = new float[4];   // monuments, rocks & cliffs, trees & vegetation, props & other (0 = unlimited)
        public bool Occlusion = true;
        public bool SmallShadows = true;
        public bool FarShadowCull = true;   // ShadowCull.cs
        public PerfSettings Clone() { var p = (PerfSettings)MemberwiseClone(); p.CatMax = (float[])CatMax.Clone(); return p; }
    }
    readonly PerfSettings _perf = new();
    static readonly string[] PerfCatNames = { "Monuments", "Rocks & cliffs", "Trees & vegetation", "Props & other" };
    static readonly string[] PerfCatKeys = { "maxMonument", "maxRock", "maxVeg", "maxProp" };

    // Hook at the end of GfxApplyPreset.
    void PerfApplyPreset(int p, PerfSettings s = null)
    {
        s ??= _perf;
        s.LodOn = true;
        s.LodBias = PerfPresetBias[p];
        s.CatMax[0] = new[] { 2000f, 3000f, 5000f, 0f, 0f }[p];
        s.CatMax[1] = new[] { 1000f, 1500f, 2500f, 5000f, 0f }[p];
        s.CatMax[2] = new[] { 400f, 600f, 1000f, 2000f, 0f }[p];
        s.CatMax[3] = new[] { 300f, 450f, 800f, 1500f, 0f }[p];
        s.Occlusion = true;
        s.SmallShadows = p >= 3;
    }

    void PerfLoadPrefs(ConfigFile cf)
    {
        var s = _perf;
        _perfLoadThreads = (int)(long)cf.GetValue("gfx2", "loadThreads", (long)_perfLoadThreads);
        if (!cf.HasSectionKey("gfx2", "lodBias")) { if (_gfx.Preset >= 0 && _gfx.Preset <= 4) PerfApplyPreset(_gfx.Preset); return; }   // prefs from before these settings
        s.LodOn = (bool)cf.GetValue("gfx2", "lodOn", s.LodOn);
        s.LodBias = (float)(double)cf.GetValue("gfx2", "lodBias", (double)s.LodBias);
        for (int i = 0; i < 4; i++) s.CatMax[i] = (float)(double)cf.GetValue("gfx2", PerfCatKeys[i], (double)s.CatMax[i]);
        s.Occlusion = (bool)cf.GetValue("gfx2", "occlusion", s.Occlusion);
        s.SmallShadows = (bool)cf.GetValue("gfx2", "smallShadows", s.SmallShadows);
        s.FarShadowCull = (bool)cf.GetValue("gfx2", "farShadowCull", s.FarShadowCull);
    }

    void PerfSavePrefs(ConfigFile cf)
    {
        var s = _perf;
        cf.SetValue("gfx2", "lodOn", s.LodOn);
        cf.SetValue("gfx2", "lodBias", (double)s.LodBias);
        for (int i = 0; i < 4; i++) cf.SetValue("gfx2", PerfCatKeys[i], (double)s.CatMax[i]);
        cf.SetValue("gfx2", "occlusion", s.Occlusion);
        cf.SetValue("gfx2", "smallShadows", s.SmallShadows);
        cf.SetValue("gfx2", "farShadowCull", s.FarShadowCull);
        cf.SetValue("gfx2", "loadThreads", (long)_perfLoadThreads);
    }

    static int PerfCategory(string path)
    {
        if (string.IsNullOrEmpty(path)) return 3;
        string p = path.ToLowerInvariant();
        if (p.Contains("/monument/") || p.Contains("/tunnel") || p.Contains("/underwater_lab") || p.Contains("/cave")) return 0;
        if (p.Contains("rock") || p.Contains("cliff") || p.Contains("formation") || p.Contains("/mountain") || p.Contains("iceberg") || p.Contains("ice_lake")) return 1;
        if (GfxIsVegetation(p)) return 2;
        return 3;
    }
    float _perfCatMax;   // category maximum of the instance being processed by GfxApplyDetail

    static float Min0(float a, float b) => a <= 0f ? b : b <= 0f ? a : Math.Min(a, b);

    // Visibility range of one prefab mesh: game LOD state range × LOD distance, size-based detail distance, category max.
    // Placed map prefabs are never culled closer than `floor` (an editor shows what the user places; PerfMinDist): only
    // the distance caps and the game's final cull distance are raised, LOD switches stay. floor = ∞ (selected) = no cull.
    // Returns true when the mesh got a draw distance.
    const float PerfMinDist = 150f;
    bool PerfApplyRange(MeshInstance3D mi, float radius, float det, float catMax, float floor)
    {
        if (_gameDist || _shotGameDist > 0) return GameDistRange(mi);   // GameDist28.cs: View ▸ Game View Distances
        bool lods = mi.HasMeta("lods"), hasLod = mi.HasMeta("lodr");
        if (lods && !_perf.LodOn) { mi.Visible = false; return false; }
        if (!hasLod && !mi.HasMeta("gfxvr") && mi.VisibilityRangeEnd > 0f) return false;   // someone else's range
        float begin = 0f, end = 0f;
        if (hasLod && _perf.LodOn)
        {
            var v = (Vector2)mi.GetMeta("lodr");
            float b = Math.Clamp(_perf.LodBias, 0.1f, 20f);
            begin = v.X * b; end = v.Y > 0f ? v.Y * b : 0f;
            if (begin > 0f && mi.HasMeta("lodmin")) begin = Math.Max(begin, (float)mi.GetMeta("lodmin"));   // MonumentHlod.cs: HLOD never inside its own footprint
        }
        if (end > 0f && floor > 0f && mi.HasMeta("lodc")) end = float.IsPositiveInfinity(floor) ? 0f : Math.Max(end, floor);
        float cap = 0f;
        if (det > 0f && radius > 0f && radius < 60f) cap = Math.Max(60f, radius * det);
        if (catMax > 0f) cap = Min0(cap, catMax);
        if (cap > 0f && floor > 0f) cap = float.IsPositiveInfinity(floor) ? 0f : Math.Max(cap, floor);
        end = Min0(end, cap);
        if (lods) mi.Visible = end <= 0f || begin < end;
        mi.VisibilityRangeBegin = begin;
        mi.VisibilityRangeEnd = end;
        if (begin > 0f || end > 0f) mi.SetMeta("gfxvr", true); else if (mi.HasMeta("gfxvr")) mi.RemoveMeta("gfxvr");
        return end > 0f;
    }

    // Small props / plants stop casting shadows (low presets); original state kept in meta "shd".
    void PerfApplyShadow(MeshInstance3D mi, float radius)
    {
        bool off = !_perf.SmallShadows && radius < 4f;
        if (off && mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.On) { mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off; mi.SetMeta("shd", true); }
        else if (!off && mi.HasMeta("shd")) { mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.On; mi.RemoveMeta("shd"); }
    }

    // Server Spawns layer (ServerSpawns.cs): its tree LOD rings follow the LOD distance relative to the preset's own value,
    // its draw distance stops at the "Trees & vegetation" maximum.
    static readonly float[] PerfPresetBias = { 0.75f, 1f, 1.5f, 2f, 4f };
    float PerfSpLodScale => _perf.LodOn ? Math.Clamp(_perf.LodBias / PerfPresetBias[_gfx.Preset is >= 0 and <= 4 ? _gfx.Preset : 2], 0.25f, 4f) : 1f;
    float PerfSpDrawCap(float d) => _perf.CatMax[2] > 0f ? Math.Min(d, Math.Max(100f, _perf.CatMax[2])) : d;

    // Tail of ApplyGraphics2 (before GfxApplyDetail).
    void PerfApplyGraphics()
    {
        _spDirty = true;   // Server Spawns restream with the new distances
        bool valid = _perfOccluder != null && GodotObject.IsInstanceValid(_perfOccluder);
        if (_perf.Occlusion != valid && (valid || (_terrH != null && instances.Count > 0))) PerfBuildOccluder();   // switched on / off in the settings
        PerfUpdateOcclusion();
    }

    // Hook in GfxAfterMapBuilt.
    void PerfAfterMapBuilt()
    {
        _perfInstApplied = instances.Count;
        _perfOccHash = 0;
        PerfBuildOccluder();
        PerfWarmDone();
        GD.Print($"[lod] {_lodNodes} LOD meshes, {_lodHlods} HLOD meshes, {_lodUnresolved} unresolved LOD meshes {_lodUnresolvedEx}");
    }

    // ---------- occlusion culling ----------
    // One ArrayOccluder3D over the terrain: per-cell minimum height minus 1.5 m (never above the surface), cells with
    // alpha holes (cave / tunnel entrances) left open. Off while the camera is under the terrain or the terrain is hidden.
    OccluderInstance3D _perfOccluder;
    int _perfOccHash, _perfOccTris, _perfOccRev = -1;
    double _perfOccCheck;

    int PerfTerrainHash()
    {
        if (_terrH == null) return 0;
        int h = _terrH.Length;
        var span = System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(_terrH.AsSpan());
        for (int i = 0; i < span.Length; i++) h = h * 31 + span[i];
        return h == 0 ? 1 : h;
    }

    void PerfBuildOccluder()
    {
        if (_perfOccluder != null && GodotObject.IsInstanceValid(_perfOccluder)) _perfOccluder.QueueFree();
        _perfOccluder = null; _perfOccTris = 0;
        if (!_perf.Occlusion || _terrH == null || _heightSize <= 0 || world == null || !GodotObject.IsInstanceValid(world)) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        float size = _heightSize, half = size * 0.5f;
        float cell = Math.Max(16f, size / 128f);
        int n = Math.Max(2, (int)Math.Ceiling(size / cell));
        cell = size / n;
        var hv = new float[(n + 1) * (n + 1)];
        for (int i = 0; i <= n; i++)
            for (int j = 0; j <= n; j++)
            {
                float x = -half + j * cell, z = -half + i * cell, mn = float.MaxValue;
                for (int a = -2; a <= 2; a++)
                    for (int b = -2; b <= 2; b++)
                        mn = Math.Min(mn, SampleTerrain(Math.Clamp(x + b * cell * 0.5f, -half, half), Math.Clamp(z + a * cell * 0.5f, -half, half)));
                hv[i * (n + 1) + j] = mn - 1.5f;
            }
        bool Hole(int ci, int cj)
        {
            if (_alphaMap?.data is not byte[] ad || _alphaRes < 2) return false;
            float amps = size / _alphaRes;
            int c0 = Math.Clamp((int)(cj * cell / amps) - 1, 0, _alphaRes - 1), c1 = Math.Clamp((int)((cj + 1) * cell / amps) + 1, 0, _alphaRes - 1);
            int r0 = Math.Clamp((int)(ci * cell / amps) - 1, 0, _alphaRes - 1), r1 = Math.Clamp((int)((ci + 1) * cell / amps) + 1, 0, _alphaRes - 1);
            for (int r = r0; r <= r1; r++) for (int c = c0; c <= c1; c++) if (ad[r * _alphaRes + c] < 128) return true;
            return false;
        }
        var verts = new Vector3[(n + 1) * (n + 1)];
        for (int i = 0; i <= n; i++) for (int j = 0; j <= n; j++) verts[i * (n + 1) + j] = new Vector3(-half + j * cell, hv[i * (n + 1) + j], -half + i * cell);
        var idx = new List<int>(n * n * 6);
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                if (Hole(i, j)) continue;
                int a = i * (n + 1) + j, b = a + 1, c = a + n + 1, d = c + 1;
                idx.Add(a); idx.Add(b); idx.Add(d); idx.Add(a); idx.Add(d); idx.Add(c);
            }
        var occ = new ArrayOccluder3D();
        occ.SetArrays(verts, idx.ToArray());
        _perfOccluder = new OccluderInstance3D { Name = "TerrainOccluder", Occluder = occ };
        world.AddChild(_perfOccluder);
        _perfOccTris = idx.Count / 3;
        _perfOccHash = PerfTerrainHash(); _perfOccRev = _terrHRev;
        GD.Print($"[occ] terrain occluder {n}x{n} cells of {cell:F0} m, {_perfOccTris} tris ({sw.ElapsedMilliseconds} ms)");
    }

    void PerfUpdateOcclusion()
    {
        var vp = GetViewport();
        if (vp == null) return;
        bool on = _perf.Occlusion && _perfOccluder != null && GodotObject.IsInstanceValid(_perfOccluder);
        if (on && _cam != null && _terrH != null)
        {
            var p = _cam.GlobalPosition;
            if (p.Y < SampleTerrain(p.X, p.Z) + 0.5f || (_terrainRoot != null && GodotObject.IsInstanceValid(_terrainRoot) && !_terrainRoot.Visible)) on = false;
        }
        if (vp.UseOcclusionCulling != on) vp.UseOcclusionCulling = on;
    }

    // ---------- per-frame ----------
    int _perfInstApplied, _ikTerrGenSeen = -1;
    void PerfTick(double delta)
    {
        PerfUpdateOcclusion(); PtkSub("perf.Occlusion");
        PerfSyncBoost(); PtkSub("perf.SyncBoost");   // PerfDrawDistances.cs: selected prefabs are never culled
        BenchTick(delta);
        GfxLowFpsTick(delta); PtkSub("perf.Bench+LowFps");   // GfxTune.cs: offer lower settings when the frame rate stays low after a map load
        TerrLodTick(); PtkSub("perf.TerrLod rest");   // PerfTerrainLod.cs
        ScTick(); PtkSub("perf.ShadowCull");
        NativeWaterTick(); PtkSub("perf.NativeWater");   // NativeWater.cs: ocean grid follows the camera
        NativeEnvTick(); PtkSub("perf.NativeEnv");       // NativeEnvironment.cs: grass cells around the camera
        BgSaverTick();   // BackgroundSaver.cs: fewer frames while the window is not in use   // ShadowCull.cs: far-away small objects stop casting sun shadows
        _perfOccCheck += delta;
        if (_perfOccCheck < 1.5) return;
        _perfOccCheck = 0;
        // prefabs placed since the last pass (library, paste, undo…) get the current ranges
        if (instances.Count != _perfInstApplied) GfxApplyDetail(Math.Min(_perfInstApplied, instances.Count));
        // terrain edits: rebuild the occluder so it never sits above the new ground (a torn-down map's occluder is gone)
        // The hash of the whole height grid (about 1 M values) is taken only after a chunk mesh was rebuilt since the last look
        // (_ikTerrGen, PerfTerrainLod.cs): heights never change without one. Paint strokes rebuild chunks too, hence still the hash.
        if (_perf.Occlusion && _perfOccluder != null && GodotObject.IsInstanceValid(_perfOccluder) && _ikTerrGen != _ikTerrGenSeen)
        {
            _ikTerrGenSeen = _ikTerrGen;
            if (_terrHRev == _perfOccRev) return;   // painted only
            if (PerfTerrainHash() != _perfOccHash) PerfBuildOccluder();
        }
    }

    // ---------- Graphics tab rows (called from BuildGraphicsWindow) ----------
    delegate void GfxSldRow(string label, double min, double max, double step, Func<double> get, Action<double> set, Func<double, string> fmt, string tip);

    void PerfGraphicsRows(Action<string> head, Action<string, Control, string> row, Func<Func<bool>, Action<bool>, bool, CheckBox> chk, GfxSldRow sld)
    {
        head("Level of detail & culling");
        row("Game LOD", chk(() => Gs.P.LodOn, v => Gs.P.LodOn = v, false), "Use the game's low-detail models and cull distances (MeshLOD / RendererLOD / monument HLOD). Turning it on needs a map reload for the low-detail models.");
        sld("LOD distance", 0.25, 6, 0.05, () => Gs.P.LodBias, v => Gs.P.LodBias = (float)v, v => $"× {v:F2}", "Multiplies the game's LOD switch and cull distances; lower = faster, more popping.");
        for (int i = 0; i < 4; i++)
        {
            int c = i;
            sld("Max distance: " + PerfCatNames[c], 0, 8000, 50, () => Gs.P.CatMax[c], v => Gs.P.CatMax[c] = (float)v, v => v <= 0 ? "unlimited" : $"{v:F0} m", "Prefabs of this kind are not drawn beyond this distance (0 = unlimited).");
        }
        row("Occlusion culling", chk(() => Gs.P.Occlusion, v => Gs.P.Occlusion = v, false), "Skip prefabs hidden behind hills and underground interiors when seen from above (terrain occluder; off while the camera is underground).");
        row("Small object shadows", chk(() => Gs.P.SmallShadows, v => Gs.P.SmallShadows = v, false), "Small props and plants cast shadows (off is faster when shadows are on).");
        row("Far shadows: large objects only", chk(() => Gs.P.FarShadowCull, v => Gs.P.FarShadowCull = v, false), "An object casts a sun shadow only while it is near enough for the shadow to show (about 250 m per metre of its size). Far-away props are left out of the shadow pass, which can halve its work. Off: everything inside the shadow distance casts.");
        var shot = new Button { Text = "Take high-quality screenshot…", FocusMode = Control.FocusModeEnum.None };
        shot.Pressed += HqScreenshotMenu;
        row("Screenshot", shot, "Renders one frame at the highest settings (full view distance, shadows, MSAA, full-detail models, supersampling), then asks where to save the PNG. Your settings are restored.");
        BenchGraphicsRows(head, row);   // Bench.cs
    }

    void PerfGraphicsSystemRows(Action<string, Control, string> row)
    {
        var o = new OptionButton();
        int[] vals = { 0, 1, 2, 4, 6, 8, 12, 16 };
        foreach (var v in vals) o.AddItem(v == 0 ? $"Auto ({PerfAutoThreadsLabel()})" : v.ToString());
        o.ItemSelected += ix => { if (_gfxUiSync) return; Gs.LoadThreads = vals[ix]; GfxChanged(false); };
        _gfxRefresh.Add(() => o.Select(Math.Max(0, Array.IndexOf(vals, Gs.LoadThreads))));
        row("Loading threads", o, "Worker threads used to read prefabs, textures and meshes while a map loads. Auto = CPU cores − 1 (max 12).");
    }

    string PerfAutoThreadsLabel() { int keep = _perfLoadThreads; _perfLoadThreads = 0; int n = PerfThreads(); _perfLoadThreads = keep; return n.ToString(); }
}
