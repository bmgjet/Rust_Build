using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Graphics presets (Very Low … Ultra) + individual settings, in a self-contained floating window (View ▸ Graphics
// Settings…, or the button in Preferences ▸ Graphics). Stored in the prefs [gfx2] section (portable data folder).
// Very Low targets integrated GPUs with 512 MB VRAM (AMD Radeon APUs, where Vulkan ran out of device memory):
// texture size caps (albedo skips top mips, normal maps / terrain layers downscaled), no normal maps, no shadows,
// 60 % render scale, thinned vegetation and a small-object draw distance. On first run the preset is picked from the
// detected VRAM (registry HardwareInformation.qwMemorySize of the adapter Godot uses); env RUSTBUILD_GFX=0..4 forces one.
// Re-uses the existing graphics prefs (_gfxMsaa/_gfxShadows/_gfxGlow/_gfxSsao/_gfxSsil, _viewDistance, _terrainBakeRes).
public partial class Main
{
    sealed class GfxSettings
    {
        public int Preset = -1;            // 0..4 = Very Low..Ultra, 5 = Custom, -1 = not chosen yet (auto-detect)
        public float RenderScale = 1f;     // Viewport.Scaling3DScale
        public int ScaleMode = 1;          // 0 bilinear, 1 FSR 1, 2 FSR 2
        public int PostAa;                 // 0 off, 1 FXAA, 2 TAA (MSAA stays _gfxMsaa)
        public int Shadows = 3;            // 0 off … 4 ultra
        public int MaxTex = 8192;          // prefab texture cap (px)
        public int TerrainTex = 4096;      // terrain layer texture cap (px)
        public bool NormalMaps = true;
        public bool Ssr;
        public float Detail;               // small-object draw distance (m per m of bounding radius), 0 = unlimited
        public float Vegetation = 1f;      // fraction of trees / bushes / decor drawn
        public string Driver = "";         // "", "vulkan", "d3d12", "opengl3" (restart)
        public bool KeepCaches;
        public bool CompressMeshes;        // 16-bit packed vertex attributes (low presets)
        public bool CpuTextures;           // decode DXT / BC textures on the CPU (drivers that draw them as noise; GpuChoice.cs)
        public bool NativeWater;           // Rust's own water look (NativeWater.cs); off = the editor water
        public bool NativeEnv;             // the game's grass, flowers and ground clutter around the camera, haze and dust (NativeEnvironment.cs)
        public float NativeEnvDist = 90f;  // native environment: how far from the camera the ground plants grow (m)
        public GfxSettings Clone() => (GfxSettings)MemberwiseClone();
    }
    readonly GfxSettings _gfx = new();
    static readonly string[] GfxPresetNames = { "Very Low", "Low", "Medium", "High", "Ultra", "Custom" };
    const int GfxHiddenLayer = 1 << 19;   // vegetation thinned out by the density setting (camera cull mask excludes it)
    static volatile int _gfxNormalCap = 1024;   // normal maps are decoded on worker threads (MaxNormalTexSize)
    string _gfxDetected = "", _gfxGpuName = "";
    long _gfxVram;
    bool _gfxIntegrated;
    int _gfxRecommended = 3;

    // ---------- presets ----------
    void GfxApplyPreset(int p) { var s = GfxCapture(); GfxPresetInto(s, p); GfxRestore(s); }   // GfxStaging.cs snapshot

    void GfxPresetInto(GfxSnap s, int p)
    {
        p = Math.Clamp(p, 0, 4);
        var g = s.G;
        g.Preset = p;
        g.RenderScale = new[] { 0.6f, 0.75f, 1f, 1f, 1f }[p];
        g.ScaleMode = p == 0 ? 0 : 1;
        s.Msaa = new[] { 0, 0, 0, 1, 2 }[p];
        g.PostAa = new[] { 0, 0, 1, 1, 0 }[p];
        g.Shadows = p;
        s.ShadowsOn = p > 0;
        g.MaxTex = new[] { 256, 512, 1024, 2048, 8192 }[p];
        g.TerrainTex = new[] { 256, 512, 1024, 2048, 4096 }[p];
        s.BakeRes = new[] { 512, 1024, 2048, 4096, 4096 }[p];
        g.NormalMaps = p > 0;
        s.Glow = p >= 2;
        s.Ssao = p >= 3;
        s.Ssil = p >= 4;
        g.Ssr = p >= 4;
        g.NativeWater = p >= 3;
        g.NativeEnv = p >= 4;
        g.NativeEnvDist = new[] { 40f, 50f, 60f, 75f, 90f }[p];
        s.ViewDist = new[] { 6000f, 15000f, 30000f, 60000f, 120000f }[p];
        g.Detail = new[] { 150f, 300f, 600f, 1500f, 0f }[p];
        g.Vegetation = new[] { 0.35f, 0.6f, 1f, 1f, 1f }[p];
        g.CompressMeshes = p <= 1;
        PerfApplyPreset(p, s.P);   // PerfModes.cs: LOD, render distances, occlusion, shadows
    }

    // First run: pick the preset from the GPU (dedicated VRAM, integrated or not).
    void GfxDetect()
    {
        string name = "?"; long vram = 0; bool integrated = false;
        try
        {
            name = RenderingServer.GetVideoAdapterName();
            integrated = RenderingServer.GetVideoAdapterType() == RenderingDevice.DeviceType.IntegratedGpu;
            if (OperatingSystem.IsWindows())
            {
                using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                foreach (var sub in cls?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    try
                    {
                        using var k = cls.OpenSubKey(sub);
                        if (k?.GetValue("DriverDesc") is not string desc || !desc.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                        object q = k.GetValue("HardwareInformation.qwMemorySize") ?? k.GetValue("HardwareInformation.MemorySize");
                        vram = q switch { long l => l, int i => (uint)i, byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0), byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0), _ => 0 };
                        if (vram > 0) break;
                    }
                    catch { }
                }
            }
        }
        catch (Exception e) { GD.Print($"[gfx] GPU detect failed: {e.Message}"); }
        double gb = vram / 1073741824.0;
        _gfxRecommended = vram <= 0 ? (integrated ? 0 : 3)
            : gb <= 1.01 ? 0 : (gb <= 2.01 || integrated) ? 1 : gb <= 4.01 ? 2 : gb <= 10.01 ? 3 : 4;
        _gfxGpuName = name; _gfxVram = vram; _gfxIntegrated = integrated;
        _gfxDetected = $"{name}, {(vram > 0 ? $"{vram / 1048576} MB" : "VRAM unknown")}{(integrated ? ", integrated" : "")}";
        GD.Print($"[gfx] GPU: {_gfxDetected} → recommended {GfxPresetNames[_gfxRecommended]}");
    }

    // ---------- prefs ----------
    void LoadPrefsGfx(ConfigFile cf)
    {
        var g = _gfx;
        g.Preset = (int)(long)cf.GetValue("gfx2", "preset", -1L);
        g.RenderScale = (float)(double)cf.GetValue("gfx2", "renderScale", (double)g.RenderScale);
        g.ScaleMode = (int)(long)cf.GetValue("gfx2", "scaleMode", (long)g.ScaleMode);
        g.PostAa = (int)(long)cf.GetValue("gfx2", "postAa", (long)g.PostAa);
        g.Shadows = (int)(long)cf.GetValue("gfx2", "shadows", (long)g.Shadows);
        g.MaxTex = (int)(long)cf.GetValue("gfx2", "maxTex", (long)g.MaxTex);
        g.TerrainTex = (int)(long)cf.GetValue("gfx2", "terrainTex", (long)g.TerrainTex);
        g.NormalMaps = (bool)cf.GetValue("gfx2", "normalMaps", g.NormalMaps);
        g.Ssr = (bool)cf.GetValue("gfx2", "ssr", g.Ssr);
        g.NativeWater = (bool)cf.GetValue("gfx2", "nativeWater", g.Preset >= 3 && g.Preset <= 4);
        g.NativeEnv = (bool)cf.GetValue("gfx2", "nativeEnv", g.Preset == 4);
        g.NativeEnvDist = Math.Clamp((float)(double)cf.GetValue("gfx2", "nativeEnvDist", (double)(g.Preset >= 0 && g.Preset <= 4 ? new[] { 40f, 50f, 60f, 75f, 90f }[g.Preset] : 90f)), 20f, 250f);
        g.Detail = (float)(double)cf.GetValue("gfx2", "detail", (double)g.Detail);
        g.Vegetation = (float)(double)cf.GetValue("gfx2", "vegetation", (double)g.Vegetation);
        g.Driver = (string)cf.GetValue("gfx2", "driver", g.Driver);
        g.KeepCaches = (bool)cf.GetValue("gfx2", "keepCaches", g.KeepCaches);
        g.CompressMeshes = (bool)cf.GetValue("gfx2", "compressMeshes", g.CompressMeshes);
        g.CpuTextures = (bool)cf.GetValue("gfx2", "cpuTextures", g.CpuTextures);
        DdsCpuDecode = g.CpuTextures;
        PerfLoadPrefs(cf);
        GfxTuneLoadPrefs(cf);   // GfxTune.cs
        VramLoadPrefs(cf);   // Vram.cs
        TitleBarLoadPrefs(cf);   // OwnTitleBar.cs
        WindowModeLoadPrefs(cf);   // WindowMode.cs
    }

    void SavePrefsGfx(ConfigFile cf)
    {
        var g = _gfx;
        cf.SetValue("gfx2", "preset", (long)g.Preset);
        cf.SetValue("gfx2", "renderScale", (double)g.RenderScale);
        cf.SetValue("gfx2", "scaleMode", (long)g.ScaleMode);
        cf.SetValue("gfx2", "postAa", (long)g.PostAa);
        cf.SetValue("gfx2", "shadows", (long)g.Shadows);
        cf.SetValue("gfx2", "maxTex", (long)g.MaxTex);
        cf.SetValue("gfx2", "terrainTex", (long)g.TerrainTex);
        cf.SetValue("gfx2", "normalMaps", g.NormalMaps);
        cf.SetValue("gfx2", "cpuTextures", g.CpuTextures);
        cf.SetValue("gfx2", "ssr", g.Ssr);
        cf.SetValue("gfx2", "nativeWater", g.NativeWater);
        cf.SetValue("gfx2", "nativeEnv", g.NativeEnv);
        cf.SetValue("gfx2", "nativeEnvDist", (double)g.NativeEnvDist);
        cf.SetValue("gfx2", "detail", (double)g.Detail);
        cf.SetValue("gfx2", "vegetation", (double)g.Vegetation);
        cf.SetValue("gfx2", "driver", g.Driver ?? "");
        cf.SetValue("gfx2", "keepCaches", g.KeepCaches);
        cf.SetValue("gfx2", "compressMeshes", g.CompressMeshes);
        PerfSavePrefs(cf);
        GfxTuneSavePrefs(cf);   // GfxTune.cs
        VramSavePrefs(cf);   // Vram.cs
        TitleBarSavePrefs(cf);   // OwnTitleBar.cs
        WindowModeSavePrefs(cf);   // WindowMode.cs
    }

    // Once, on the first ApplyGraphics after LoadPrefs: GPU detection, first-run preset, env override.
    bool _gfxBootDone;
    void GfxBoot()
    {
        _gfxBootDone = true;
        GfxDetect();
        string env = System.Environment.GetEnvironmentVariable("RUSTBUILD_GFX");
        if (int.TryParse(env, out int ep) && ep >= 0 && ep <= 4) { GfxApplyPreset(ep); GD.Print($"[gfx] preset {GfxPresetNames[ep]} (RUSTBUILD_GFX)"); }
        else if (_gfx.Preset < 0)
        {
            _gfxFirstRun = true;
            GfxApplyPreset(_gfxRecommended);
            GD.Print($"[gfx] first run: preset {GfxPresetNames[_gfxRecommended]} for {_gfxDetected}");
            SavePrefs();
        }
        // Integrated / small GPUs: Vulkan only sees the dedicated carve-out (512 MB here) and runs out of device memory
        // on 1500+ maps; Direct3D 12 also uses shared system memory. Exported exe: switch and restart unless the user
        // picked a driver (prefs may predate this, e.g. migrated from %APPDATA%, so not only on the first run).
        if (_gfxRecommended <= 1 && OperatingSystem.IsWindows() && OS.HasFeature("template") && string.IsNullOrEmpty(_gfx.Driver) && RenderingServer.GetCurrentRenderingDriverName() == "vulkan")
        {
            string r = GfxWriteDriver("d3d12");
            GD.Print($"[gfx] switching to Direct3D 12 for this GPU: {r}");
            if (r.StartsWith("Saved")) Callable.From(() => FastQuit("restart for graphics", true)).CallDeferred();   // FastQuit.cs
        }
    }

    // ---------- apply ----------
    // Tail of ApplyGraphics (hook): everything the Preferences ▸ Graphics tab does not cover.
    void ApplyGraphics2()
    {
        if (!_gfxBootDone) { GfxBoot(); ApplyGraphics(); return; }   // re-run ApplyGraphics with the chosen preset
        var g = _gfx;
        _gfxNormalCap = Math.Min(1024, GfxMaxTex);
        var vp = GetViewport();
        if (!_gfxShadows) g.Shadows = 0; else if (g.Shadows == 0) g.Shadows = 2;   // Preferences ▸ Graphics "Shadows" checkbox
        int sh = Math.Clamp(g.Shadows, 0, 4);
        if (vp != null)
        {
            vp.Scaling3DScale = Math.Clamp(g.RenderScale, 0.25f, 2f);
            vp.Scaling3DMode = g.RenderScale >= 0.999f || GfxCompat ? Viewport.Scaling3DModeEnum.Bilinear
                : g.ScaleMode == 2 ? Viewport.Scaling3DModeEnum.Fsr2 : g.ScaleMode == 1 ? Viewport.Scaling3DModeEnum.Fsr : Viewport.Scaling3DModeEnum.Bilinear;
            vp.ScreenSpaceAA = g.PostAa == 1 ? Viewport.ScreenSpaceAAEnum.Fxaa : Viewport.ScreenSpaceAAEnum.Disabled;
            vp.UseTaa = g.PostAa == 2;
            vp.PositionalShadowAtlasSize = new[] { 0, 1024, 2048, 4096, 4096 }[sh];
            vp.PositionalShadowAtlas16Bits = sh < 4;
            vp.MeshLodThreshold = g.Preset == 0 ? 4f : g.Preset == 1 ? 2f : 1f;
        }
        if (_sun != null)
        {
            _sun.ShadowEnabled = sh > 0;
            _sun.DirectionalShadowMode = sh <= 1 ? DirectionalLight3D.ShadowMode.Parallel2Splits : DirectionalLight3D.ShadowMode.Parallel4Splits;
            _sun.DirectionalShadowMaxDistance = new[] { 100f, 300f, 600f, 1000f, 2000f }[sh];
        }
        RenderingServer.DirectionalShadowAtlasSetSize(new[] { 512, 1024, 2048, 4096, 8192 }[sh], sh < 4);
        var soft = new[] { RenderingServer.ShadowQuality.Hard, RenderingServer.ShadowQuality.Hard, RenderingServer.ShadowQuality.SoftLow, RenderingServer.ShadowQuality.SoftMedium, RenderingServer.ShadowQuality.SoftHigh }[sh];
        RenderingServer.DirectionalSoftShadowFilterSetQuality(soft);
        RenderingServer.PositionalSoftShadowFilterSetQuality(soft);
        if (_env != null) _env.SsrEnabled = g.Ssr;
        NativeWaterApply();   // NativeWater.cs
        NativeEnvApply();     // NativeEnvironment.cs
        if (_cam != null)
        {
            _cam.Far = _viewDistance;
            _cam.CullMask = 0xFFFFF & ~(uint)GfxHiddenLayer;
        }
        PerfApplyGraphics();
        if (!_gfxDeferDetail) GfxApplyDetail();   // GfxStaging.cs: Apply runs it in slices behind a progress window
        VramApplyRenderCaps();   // Vram.cs: reductions while over the video memory limit
    }

    static readonly string[] GfxVegetationKeys = { "/autospawn/resource/v3_", "/autospawn/collectable/", "/autospawn/decor/", "/bushes/", "/trees/", "/foliage/", "/grass" };
    static bool GfxIsVegetation(string path) => path != null && GfxVegetationKeys.Any(k => path.Contains(k, StringComparison.OrdinalIgnoreCase));

    // Vegetation density (layer-hidden fraction) + small-object draw distance on every placed prefab.
    void GfxApplyDetail(int from = 0)
    {
        if (instances.Count == 0) return;
        if (from == 0) ScReset();   // ShadowCull.cs: the settings pass sees every mesh's own shadow state
        float det = _gfx.Detail, veg = Math.Clamp(_gfx.Vegetation, 0f, 1f);
        int hidden = 0, ranged = 0;
        for (int k = Math.Max(0, from); k < instances.Count; k++)
            if (GfxApplyDetailInst(instances[k], det, veg, ref ranged)) hidden++;
        _perfInstApplied = instances.Count;
        if (from == 0) GD.Print($"[gfx] detail: {hidden} vegetation prefabs thinned, {ranged} meshes with a draw distance (factor {det}, LOD {(_perf.LodOn ? $"×{_perf.LodBias:F2}" : "off")})");
    }

    // One instance; true when its vegetation is thinned. Thinned vegetation is only drawn within PerfMinDist (no longer
    // hidden at any distance: the user must see the bushes they place); selected prefabs are never culled (PerfDrawDistances.cs).
    bool GfxApplyDetailInst(Inst ins, float det, float veg, ref int ranged)
    {
        if (ins.Node == null || !GodotObject.IsInstanceValid(ins.Node) || !ins.Node.IsInsideTree()) return false;
        string path = ins.NewPath ?? pool?.TryGet(ins.Id);
        uint h = (uint)ins.MapIndex * 2654435761u + ins.Id;
        bool boost = _perfBoosted.Contains(ins);
        bool hide = !boost && veg < 0.999f && GfxIsVegetation(path) && (h % 1000) / 1000f >= veg;
        _perfCatMax = _perf.CatMax[PerfCategory(path)];
        _perfFloor = boost ? float.PositiveInfinity : PerfMinDist;
        GfxApplyDetailNode(ins.Node, hide, det, ref ranged);
        return hide;
    }

    void GfxApplyDetailNode(Node n, bool hide, float det, ref int ranged)
    {
        if (n is MeshInstance3D mi && mi.Mesh != null) GfxApplyDetailMesh(mi, hide, det, ref ranged);
        foreach (var c in n.GetChildren()) GfxApplyDetailNode(c, hide, det, ref ranged);
    }

    void GfxApplyDetailMesh(MeshInstance3D mi, bool hide, float det, ref int ranged)
    {
        {
            float r = (mi.Mesh.GetAabb().Size * mi.GlobalBasis.Scale.Abs()).Length() * 0.5f;
            mi.Layers = 1u;
            bool thin = hide && r < 15f;   // icebergs / cliffs in decor stay
            float catMax = thin ? PerfMinDist : _perfCatMax;
            // ShadowCull.cs: the game's shadow-only proxy meshes had no draw distance at all, so every one inside the shadow
            // distance was drawn into the shadow map each frame; they stop where their shadow would be a few pixels
            if (_perf.FarShadowCull && mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
                { var ps = mi.Mesh.GetAabb().Size * mi.GlobalBasis.Scale.Abs(); catMax = Min0(catMax, Math.Max(PerfMinDist, Math.Max(ps.X, Math.Max(ps.Y, ps.Z)) * ScReachPerMetre)); }
            if (PerfApplyRange(mi, r, det, catMax, _perfFloor)) ranged++;   // PerfModes.cs: game LOD × LOD distance, detail, category max
            PerfApplyShadow(mi, r);
        }
    }

    // Hook at the end of BuildWorldAsync.
    void GfxAfterMapBuilt() { GfxApplyDetail(LoadDetailFrom()); PerfAfterMapBuilt(); GfxLowFpsArm(); }   // LoadAsync.cs: a soft load did most prefabs already

    // ---------- texture caps (hooks in BuildTexture / DecodeLayerSet / GetNormalTexture) ----------
    int GfxMaxTex => Math.Clamp(Math.Min(_gfx.MaxTex, VramTexCap), 64, 8192);   // Vram.cs: budget cap

    // Compressed albedo: drop the top mips above the cap before upload (no decode).
    void GfxCapCompressed(int fmt, ref int w, ref int h, ref int mipCount, ref byte[] data)
    {
        if ((w <= GfxMaxTex && h <= GfxMaxTex) || mipCount <= 1) return;
        try { DdsBuilder.SkipMipsTo(GfxMaxTex, fmt, ref w, ref h, ref mipCount, ref data); } catch { }
    }

    // Uncompressed images (and anything SkipMipsTo could not shrink).
    Image GfxCapImage(Image img)
    {
        if (img == null) return null;
        int cap = GfxMaxTex;
        if (img.GetWidth() <= cap && img.GetHeight() <= cap) return img;
        bool mips = img.HasMipmaps();
        if (img.IsCompressed()) img.Decompress();
        img.ClearMipmaps();
        float s = cap / (float)Math.Max(img.GetWidth(), img.GetHeight());
        img.Resize(Math.Max(1, (int)(img.GetWidth() * s)), Math.Max(1, (int)(img.GetHeight() * s)), Image.Interpolation.Bilinear);
        if (mips) img.GenerateMipmaps();
        return img;
    }

    // Terrain layer textures (8 albedo + 8 normal, decompressed RGBA8; 2048² each was ~350 MB of VRAM).
    void GfxCapLayer(Image img)
    {
        int cap = Math.Clamp(Math.Min(_gfx.TerrainTex, VramTerrainCap), 128, 4096);   // Vram.cs
        if (img == null || img.GetWidth() <= cap) return;
        img.ClearMipmaps();
        img.Resize(cap, cap, Image.Interpolation.Bilinear);
    }

    // ---------- rendering driver (restart) ----------
    // Exported exe: override.cfg next to the exe (Godot reads it at startup). Editor runs: printed only.
    string GfxWriteDriver(string driver)
    {
        _gfx.Driver = driver ?? "";
        SavePrefs();
        DrvUserChose(driver);   // DriverGuard.cs: the choice is tried again (failure list cleared)
        if (!OS.HasFeature("template"))
            return string.IsNullOrEmpty(driver) ? "default driver" : $"Run from the Godot editor: start it with --rendering-driver {driver}.";
        string err = DrvWriteOverride(driver);   // DriverGuard.cs: per-OS keys (Linux too)
        return err == null ? $"Saved to {DrvOverridePath} — restart RustBuild." : $"Could not write override.cfg ({err}); start with --rendering-driver {driver}.";
    }

    // ---------- window ----------
    PanelContainer _gfxPanel;
    Label _gfxInfo;
    bool _gfxUiSync;
    readonly List<Action> _gfxRefresh = new();

    // The graphics settings are the Graphics tab of the Preferences window (Settings.cs); View ▸ Graphics Settings… opens it.
    public void ToggleGraphicsWindow() => OpenSettings("Graphics");

    // A control changed the staged settings (GfxStaging.cs): nothing is applied until Apply / OK.
    void GfxChanged(bool custom = true, bool texture = false)
    {
        if (_gfxUiSync) return;
        if (custom) Gs.G.Preset = 5;
        GfxSyncUi();
    }

    void GfxTexturesChanged()
    {
        bool keep = _gfx.KeepCaches; _gfx.KeepCaches = false;
        PurgeMapAssetCaches();   // the next load rebuilds textures at the new size
        _gfx.KeepCaches = keep;
    }

    void BuildGraphicsWindow()
    {
        if (_gfxPanel != null) return;
        if (_prefsTabs == null) BuildPreferencesPanel();
        if (_gfxPanel != null) return;
        _gfxPanel = new PanelContainer { Name = "Graphics" };
        _gfxPanel.AddThemeStyleboxOverride("panel", new StyleBoxEmpty());
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(SettingsPageW + PrefsPadR, SettingsPageH - GfxBarH), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        var vb = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        vb.AddThemeConstantOverride("separation", 4);
        scroll.AddChild(WindowNamesPagePad(vb));   // WindowNames.cs: room for the scroll bar
        var pageVb = new VBoxContainer();
        pageVb.AddChild(scroll);
        GfxBuildApplyBar(pageVb);   // GfxStaging.cs: unsaved-changes state + Revert / Apply / OK / Cancel
        _gfxPanel.AddChild(pageVb);

        void Head(string t) { var l = new Label { Text = t }; l.AddThemeColorOverride("font_color", new Color(0.56f, 0.82f, 1f)); vb.AddChild(l); }
        Label Note()
        {
            var l = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0), Modulate = new Color(1, 1, 1, 0.75f) };
            l.AddThemeFontSizeOverride("font_size", 12);
            vb.AddChild(l);
            return l;
        }
        void Row(string label, Control c, string tip = null)
        {
            var hb = new HBoxContainer();
            var l = new Label { Text = label, CustomMinimumSize = new Vector2(170, 0), TooltipText = tip ?? "", MouseFilter = Control.MouseFilterEnum.Pass };
            c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            if (tip != null) c.TooltipText = tip;
            hb.AddChild(l); hb.AddChild(c); vb.AddChild(hb);
        }
        OptionButton Opt(string[] items, Func<int> get, Action<int> set, bool texture = false)
        {
            var o = new OptionButton();
            foreach (var it in items) o.AddItem(it);
            o.ItemSelected += (long ix) => { if (_gfxUiSync) return; set((int)ix); GfxChanged(true, texture); };
            _gfxRefresh.Add(() => o.Select(Math.Clamp(get(), 0, items.Length - 1)));
            return o;
        }
        OptionButton OptV(string[] items, int[] vals, Func<int> get, Action<int> set, bool texture = false)
            => Opt(items, () => { int v = get(), best = 0; for (int i = 0; i < vals.Length; i++) if (Math.Abs(vals[i] - v) < Math.Abs(vals[best] - v)) best = i; return best; }, ix => set(vals[ix]), texture);
        CheckBox Chk(Func<bool> get, Action<bool> set, bool texture = false)
        {
            var c = new CheckBox();
            c.Toggled += (bool on) => { if (_gfxUiSync) return; set(on); GfxChanged(true, texture); };
            _gfxRefresh.Add(() => c.ButtonPressed = get());
            return c;
        }
        void SldRow(string label, double min, double max, double step, Func<double> get, Action<double> set, Func<double, string> fmt, string tip = null)
        {
            var hb = new HBoxContainer();
            var val = new Label { CustomMinimumSize = new Vector2(64, 0) };
            var s = new HSlider { MinValue = min, MaxValue = max, Step = step, CustomMinimumSize = new Vector2(140, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            s.ValueChanged += (double v) => { val.Text = fmt(v); if (_gfxUiSync) return; set(v); GfxChanged(); };
            _gfxRefresh.Add(() => { s.Value = get(); val.Text = fmt(get()); });
            hb.AddChild(s); hb.AddChild(val);
            Row(label, hb, tip);
        }

        var preset = new OptionButton();
        foreach (var n in GfxPresetNames) preset.AddItem(n);
        preset.SetItemDisabled(5, true);
        preset.ItemSelected += (long ix) => { if (_gfxUiSync || ix >= 5) return; GfxPresetInto(Gs, (int)ix); GfxChanged(false, true); };
        _gfxRefresh.Add(() => preset.Select(Gs.G.Preset < 0 ? 5 : Math.Min(Gs.G.Preset, 5)));
        Row("Preset", preset, "Very Low = integrated GPUs with 512 MB video memory; Ultra = workstation cards. Applied with the Apply button.");
        _gfxInfo = Note();
        var recRow = new HBoxContainer();
        var rec = new Button { Text = "Use recommended preset", FocusMode = Control.FocusModeEnum.None };
        rec.Pressed += () => { GfxPresetInto(Gs, _gfxRecommended); GfxChanged(false, true); };
        recRow.AddChild(rec);
        vb.AddChild(recRow);
        GfxTuneButtons(recRow, Note());   // GfxTune.cs: Detect & tune…

        Head("Resolution & anti-aliasing");
        SldRow("Render scale", 0.4, 1.0, 0.05, () => Gs.G.RenderScale, v => Gs.G.RenderScale = (float)v, v => $"{v * 100:F0} %", "3-D resolution relative to the window; the UI stays sharp.");
        Row("Upscaler", Opt(new[] { "Bilinear", "AMD FSR 1", "AMD FSR 2" }, () => Gs.G.ScaleMode, v => Gs.G.ScaleMode = v), "Used when the render scale is below 100 %.");
        Row("MSAA", Opt(new[] { "Off", "2×", "4×", "8×" }, () => Gs.Msaa, v => Gs.Msaa = v));
        Row("Post AA", Opt(new[] { "Off", "FXAA", "TAA" }, () => Gs.G.PostAa, v => Gs.G.PostAa = v));

        Head("Textures (used from the next map load)");
        Row("Texture size", OptV(new[] { "256", "512", "1024", "2048", "Full" }, new[] { 256, 512, 1024, 2048, 8192 }, () => Gs.G.MaxTex, v => Gs.G.MaxTex = v, true), "Largest prefab texture; lower uses much less video memory.");
        Row("Terrain textures", OptV(new[] { "256", "512", "1024", "2048", "4096" }, new[] { 256, 512, 1024, 2048, 4096 }, () => Gs.G.TerrainTex, v => Gs.G.TerrainTex = v, true));
        Row("Normal maps", Chk(() => Gs.G.NormalMaps, v => Gs.G.NormalMaps = v, true));
        Row("Compress meshes", Chk(() => Gs.G.CompressMeshes, v => Gs.G.CompressMeshes = v, true), "16-bit vertex data: about 40 % less video memory for models, tiny precision loss.");
        Row("Decode textures on the CPU", Chk(() => Gs.G.CpuTextures, v => Gs.G.CpuTextures = v, true), "Turn on if buildings, trees and rocks show coloured noise instead of their textures: the game's compressed textures are unpacked before they reach the graphics card. Uses about 4 times the video memory for textures and loads slower.");
        var reload = new Button { Text = "Reload the map now (unsaved changes are lost)", FocusMode = Control.FocusModeEnum.None };
        reload.Pressed += () => { if (!string.IsNullOrEmpty(MapFile) && System.IO.File.Exists(MapFile)) AskUnsaved("Reload the map", () => _ = ReloadMapAsync(MapFile)); };
        vb.AddChild(reload);

        Head("Lighting & effects");
        Row("Shadows", Opt(new[] { "Off", "Low", "Medium", "High", "Ultra" }, () => Gs.ShadowsOn ? Gs.G.Shadows : 0, v => { Gs.G.Shadows = v; Gs.ShadowsOn = v > 0; }));
        Row("Ambient occlusion", Chk(() => Gs.Ssao, v => Gs.Ssao = v));
        Row("Screen-space GI", Chk(() => Gs.Ssil, v => Gs.Ssil = v));
        Row("Reflections (SSR)", Chk(() => Gs.G.Ssr, v => Gs.G.Ssr = v));
        Row("Native water", Chk(() => Gs.G.NativeWater, v => Gs.G.NativeWater = v), "Draw the ocean, rivers and lakes like the game: Rust's own water textures, colours, foam and caustics, with rolling swell and waves breaking on the shore. Off uses the simpler editor water, which is faster on low-end graphics cards.");
        Row("Native environment", Chk(() => Gs.G.NativeEnv, v => Gs.G.NativeEnv = v), "Grow the game's own grass, flowers, ferns, moss and small ground rocks around the camera, placed by the same rules as the game (terrain splat, biome and topology) and tinted per biome. Also the game's atmosphere: the haze and ground fog of the biome you are in (colour and thickness by time of day, from the game's climate settings) and dust drifting in the air. Looks like walking the map in game; costs the most of any graphics option. Density follows Vegetation.");
        SldRow("Native environment distance", 20, 250, 10, () => Gs.G.NativeEnvDist, v => Gs.G.NativeEnvDist = (float)v, v => $"{v:F0} m", "How far from the camera native environment grows grass and ground plants. Farther costs more: the number of plants grows with the square of the distance.");
        Row("Glow (bloom)", Chk(() => Gs.Glow, v => Gs.Glow = v));

        Head("Distance & detail");
        SldRow("View distance", 2000, 200000, 1000, () => Gs.ViewDist, v => Gs.ViewDist = (float)v, v => $"{v / 1000:F0} km");
        SldRow("Object detail (LOD)", 0, 3000, 50, () => Gs.G.Detail, v => Gs.G.Detail = (float)v, v => v <= 0 ? "full" : $"{v:F0}", "Small objects stop drawing beyond (size × this) metres; 0 = always drawn.");
        SldRow("Vegetation density", 0.1, 1.0, 0.05, () => Gs.G.Vegetation, v => Gs.G.Vegetation = (float)v, v => $"{v * 100:F0} %", "Share of trees, bushes and decor that is drawn (all stay in the map).");
        PerfGraphicsRows(Head, Row, Chk, SldRow);   // PerfModes.cs

        Head("System");
        var drv = new OptionButton();
        string[] drvIds = { "", "vulkan", "d3d12", "opengl3" };
        foreach (var n in new[] { "Default (Vulkan)", "Vulkan", "Direct3D 12", "OpenGL (compatibility)" }) drv.AddItem(n);
        Row("Rendering driver", drv, "Takes effect after a restart (written when you press Apply). Try Direct3D 12 or OpenGL when Vulkan fails or runs out of memory.");
        _gfxDrvNote = Note();
        if (!OperatingSystem.IsWindows()) drv.SetItemDisabled(2, true);   // Direct3D 12: Windows only
        DrvGuardRows(Row, Note);   // DriverGuard.cs: driver in use / automatic fallback + title bar option
        CrashMarkPrefsRows(Row, () => Gs.G.Driver);   // CrashDetection.cs: restart now with the chosen engine
        GpuPrefsRows(Row, Note);   // GpuChoice.cs: integrated / dedicated graphics card
        drv.ItemSelected += (long ix) => { if (_gfxUiSync) return; Gs.G.Driver = drvIds[ix]; GfxChanged(false); };
        _gfxRefresh.Add(() => drv.Select(Math.Max(0, Array.IndexOf(drvIds, Gs.G.Driver ?? ""))));
        Row("Keep asset caches", Chk(() => Gs.G.KeepCaches, v => Gs.G.KeepCaches = v), "Keep meshes/textures of earlier maps in memory (faster re-open of the same map; memory grows).");
        PerfGraphicsSystemRows(Row);

        // Picture / terrain options (were the old Preferences ▸ Graphics tab); not part of the presets.
        Head("Picture");
        void Pic(string label, double min, double max, double step, Func<double> get, Action<double> set, Func<double, string> fmt, string tip = null)
        {
            var hb = new HBoxContainer();
            var val = new Label { CustomMinimumSize = new Vector2(64, 0) };
            var s = new HSlider { MinValue = min, MaxValue = max, Step = step, CustomMinimumSize = new Vector2(140, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            s.ValueChanged += (double v) => { val.Text = fmt(v); if (_gfxUiSync) return; set(v); GfxChanged(false); };
            _gfxRefresh.Add(() => { s.Value = get(); val.Text = fmt(get()); });
            hb.AddChild(s); hb.AddChild(val);
            Row(label, hb, tip);
        }
        Pic("Brightness", 0.5, 1.5, 0.01, () => Gs.Bright, v => Gs.Bright = (float)v, v => $"{v:F2}");
        Pic("Contrast", 0.5, 1.5, 0.01, () => Gs.Contrast, v => Gs.Contrast = (float)v, v => $"{v:F2}");
        Pic("Saturation", 0, 2, 0.01, () => Gs.Sat, v => Gs.Sat = (float)v, v => $"{v:F2}");
        Pic("FPS limit", 0, 240, 5, () => Gs.FpsLimit, v => GfxFpsLive((int)v), v => v <= 0 ? "unlimited" : $"{v:F0}", "Frame-rate cap; 0 = unlimited. Used at once (no Apply needed).");   // WindowShrinkReset.cs
        var bgs = new CheckBox { ButtonPressed = _bgSaver, FocusMode = Control.FocusModeEnum.None };
        bgs.Toggled += v => { _bgSaver = v; SavePrefs(); };
        Row("Slow down in the background", bgs, "While the Rust Build window is not the one in use (you switched to the game or another program), it draws at most 30 frames a second, 10 when minimized, so it does not keep the graphics card busy. Loading, exports, recordings, co-op and play mode are never slowed. Used at once (no Apply needed).");   // BackgroundSaver.cs
        Head("Terrain");
        var bake = new OptionButton();
        int[] bakeRes = { 512, 1024, 2048, 4096 };
        foreach (var r in new[] { "Low (512)", "Medium (1024)", "High (2048)", "Ultra (4096)" }) bake.AddItem(r);
        bake.ItemSelected += (long ix) => { if (_gfxUiSync) return; Gs.BakeRes = bakeRes[ix]; GfxChanged(false); };
        _gfxRefresh.Add(() => bake.Select(Math.Max(0, Array.IndexOf(bakeRes, Gs.BakeRes) < 0 ? 2 : Array.IndexOf(bakeRes, Gs.BakeRes))));
        Row("Terrain detail (bake)", bake, "Terrain texture bake resolution; only used when per-pixel splat compositing is off. Higher = sharper, slower load.");
        var splat = new CheckBox();
        splat.Toggled += (bool on) => { if (_gfxUiSync) return; Gs.Splat = on; GfxChanged(false); };
        _gfxRefresh.Add(() => splat.ButtonPressed = Gs.Splat);
        Row("Per-pixel splat shader", splat, "Composite the terrain textures per pixel (recommended).");

        _prefsTabs.AddChild(_gfxPanel);
        _prefsTabs.MoveChild(_gfxPanel, Math.Min(2, _prefsTabs.GetChildCount() - 1));
    }

    void GfxSyncUi()
    {
        if (_gfxPanel == null) return;
        if (!GfxDirty) _gs = GfxCapture();   // nothing staged: show the live values (menus / benchmark may have changed them)
        _gfxUiSync = true;
        try { foreach (var r in _gfxRefresh) r(); }
        finally { _gfxUiSync = false; }
        if (_gfxInfo != null)
        {
            var rs = RenderingServer.Singleton;
            _gfxInfo.Text = $"GPU: {_gfxDetected} — recommended: {GfxPresetNames[_gfxRecommended]}\n" +
                $"Video memory in use: {rs.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed) / 1048576} MB (textures {rs.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed) / 1048576} MB)" +
                (_gfxTuneSummary.Length > 0 ? "\nLast tune: " + _gfxTuneSummary : "");
        }
        GfxApplyBarSync();   // GfxStaging.cs
    }

}
