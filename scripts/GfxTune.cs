using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Hardware detection + graphics auto-tune. On the first start (and Preferences ▸ Graphics ▸
// Detect & tune…): GPU (name, vendor, integrated, VRAM), CPU cores + a short CPU loop, RAM, window resolution, then a few
// seconds of a built-in test scene laid out like a big prefab-heavy map (terrain, ~33k prefab-like objects / ~55k surfaces
// with draw distances, 48 materials, alpha-tested tree crowns, 60k instanced grass, sun shadows, sky / fog / effects) rendered
// full-window at each preset from Very Low upwards with vsync off. The highest preset whose predicted heavy-map frame rate
// reaches GfxTuneTargetFps (60) is what the test suggests; the pick is ONE STEP BELOW it (below Very
// Low: reduced render scale / vegetation / distances), then capped by VRAM, RAM, cores and CPU speed, with texture sizes
// from VRAM / RAM, render scale from the window size, loading threads and Max RAM from cores / RAM. The first start applies
// the result directly (with a notice); the button stages it on the page until Apply.
// After a map load the frame rate is watched for a few minutes: if the median stays below GfxTuneLowFps (GfxTuneLowFpsHeavy on
// maps with GfxHeavyMapPrefabs+ prefabs) for 15 s a notice offers to lower the settings (nothing changes silently). Debug: env RUSTBUILD_TUNE_SIM / DebugGfxTune(sim) fake a
// machine ("vram=256,ram=4,cores=2,slow=8,cpu=0.3,integrated=1,gpu=Old GPU"); RUSTBUILD_NO_TUNE=1 skips the first-start run.
public partial class Main
{
    const int GfxTuneVersion = 2;
    const double GfxTuneTargetFps = 60, GfxTuneLowFps = 30, GfxTuneLowFpsHeavy = 45;
    const int GfxHeavyMapPrefabs = 15000;   // a map with this many placed prefabs is "heavy" for the frame-rate watch
    // Heavy-map frame time ≈ editor CPU cost (scaled by CPU speed) + K × test-scene frame time at the same preset. v1 mapped a
    // light scene onto a 1500 map (base 12.5 ms incl. the iGPU's terrain/water, K 0.75) and picked High on machines that then
    // lagged on 4000 m maps; the v2 scene is laid out like a prefab-heavy map (terrain/sky GPU cost included), so K = 1 and the
    // base is the editor's CPU side only. Target 60 FPS, then one step lower.
    const double GfxTuneK = 1.0, GfxTuneBaseMs = 6.0;
    const double GfxTuneCpuRef = 214;     // single-thread loop score of that CPU (M iterations / s)
    double _tuneBaseMs = GfxTuneBaseMs;
    static readonly string[] GfxTuneLevelNames = { "Minimum", "Very Low (reduced)", "Very Low", "Low", "Medium", "High", "Ultra" };
    static string GfxTuneLevelName(int l) => GfxTuneLevelNames[Math.Clamp(l + 2, 0, 6)];
    static bool GfxCompat => RenderingServer.GetCurrentRenderingMethod() == "gl_compatibility";   // FSR / SSAO / SSR are Forward+ only

    int _gfxTuneVer, _gfxTunedBase = -1;
    string _gfxTuneSummary = "";
    bool _gfxLowFpsAsk = true, _gfxFirstRun;
    double _gfxTuneRam;                 // Max RAM the last Detect & tune suggested (applied with Apply), 0 = none
    bool _tuneRunning, _tuneCancel;
    Label _gfxTuneNote;
    string _tuneLast = "";

    void GfxTuneLoadPrefs(ConfigFile cf)
    {
        _gfxTuneVer = (int)(long)cf.GetValue("gfx2", "tuned", 0L);
        _gfxTunedBase = (int)(long)cf.GetValue("gfx2", "tunedBase", -1L);
        _gfxTuneSummary = (string)cf.GetValue("gfx2", "tuneSummary", "");
        _gfxLowFpsAsk = (bool)cf.GetValue("gfx2", "lowFpsAsk", true);
    }

    void GfxTuneSavePrefs(ConfigFile cf)
    {
        cf.SetValue("gfx2", "tuned", (long)_gfxTuneVer);
        cf.SetValue("gfx2", "tunedBase", (long)_gfxTunedBase);
        cf.SetValue("gfx2", "tuneSummary", _gfxTuneSummary ?? "");
        cf.SetValue("gfx2", "lowFpsAsk", _gfxLowFpsAsk);
    }

    // ---------- hardware ----------
    sealed class TuneHw
    {
        public string Gpu = "?", Vendor = "", Cpu = "";
        public bool Integrated, Sim;
        public long Vram;
        public int Cores;
        public double RamGb, CpuScore, CpuMulti, Slow = 1, CpuMul = 1;
        public Vector2I Window, Screen;
        public string Text => $"{Gpu}{(Vram > 0 ? $", {Vram / 1048576} MB" : "")}{(Integrated ? ", integrated" : "")}; {Cores} CPU threads; {RamGb:0} GB RAM; {Window.X}×{Window.Y}{(Sim ? " (simulated)" : "")}";
    }

    TuneHw TuneDetectHw(string sim)
    {
        var h = new TuneHw { Gpu = string.IsNullOrEmpty(_gfxGpuName) ? "?" : _gfxGpuName, Vram = _gfxVram, Integrated = _gfxIntegrated };
        try { h.Vendor = RenderingServer.GetVideoAdapterVendor(); } catch { }
        try { h.Cpu = OS.GetProcessorName(); } catch { }
        h.Cores = Math.Max(1, OS.GetProcessorCount());
        h.RamGb = MemTotalGb();
        try { h.Window = DisplayServer.WindowGetSize(); h.Screen = DisplayServer.ScreenGetSize(DisplayServer.WindowGetCurrentScreen()); } catch { h.Window = new Vector2I(1920, 1080); }
        if (h.Window.X < 64 || h.Window.Y < 64) h.Window = h.Screen.X > 0 ? h.Screen : new Vector2I(1920, 1080);
        foreach (var part in (sim ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part[..eq].Trim().ToLowerInvariant(), v = part[(eq + 1)..].Trim();
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d);
            h.Sim = true;
            switch (k)
            {
                case "vram": h.Vram = (long)(d * 1048576); break;
                case "ram": h.RamGb = d; break;
                case "cores": h.Cores = Math.Max(1, (int)d); break;
                case "slow": h.Slow = Math.Max(0.05, d); break;
                case "cpu": h.CpuMul = Math.Max(0.01, d); break;
                case "integrated": h.Integrated = d != 0; break;
                case "gpu": h.Gpu = v; break;
                case "window": { var wh = v.Split('x'); if (wh.Length == 2 && int.TryParse(wh[0], out int w) && int.TryParse(wh[1], out int hh)) h.Window = new Vector2I(w, hh); break; }
            }
        }
        return h;
    }

    static double TuneCpuLoop(double ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ulong x = 88172645463325252UL; double f = 1; long n = 0;
        while (sw.Elapsed.TotalMilliseconds < ms)
        {
            for (int i = 0; i < 4096; i++) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; f = f * 1.0000001 + (x & 1023) * 1e-9; }
            n += 4096;
        }
        return n / sw.Elapsed.TotalMilliseconds / 1000.0 + (f > 1e300 ? 1 : 0);
    }

    // ---------- test scene ----------
    sealed class TuneScene
    {
        public SubViewport Vp; public Camera3D Cam; public DirectionalLight3D Sun; public Godot.Environment Env;
        public StandardMaterial3D TerrainMat; public MultiMesh Grass; public int GrassMax;
        public readonly List<(MeshInstance3D mi, float r, int cat, float h)> Items = new();
        public CanvasLayer Layer; public Label Title, Text; public ProgressBar Bar;
        public float CamT;
    }

    static float TuneHeight(float x, float z) => 38f * Mathf.Sin(x * 0.0021f) * Mathf.Cos(z * 0.0017f) + 14f * Mathf.Sin(x * 0.0093f + 1.3f) * Mathf.Sin(z * 0.0081f) + 3f * Mathf.Sin(x * 0.047f) * Mathf.Cos(z * 0.041f);

    static ImageTexture TuneNoiseTex(int size, bool normal, uint seed)
    {
        var data = new byte[size * size * 4];
        uint x = seed;
        for (int i = 0; i < size * size; i++)
        {
            x ^= x << 13; x ^= x >> 17; x ^= x << 5;
            int v = (int)(x >> 24);
            int o = i * 4;
            if (normal) { data[o] = (byte)(116 + (v & 23)); data[o + 1] = (byte)(116 + ((v >> 3) & 23)); data[o + 2] = 250; data[o + 3] = 255; }
            else { data[o] = (byte)(70 + v / 5); data[o + 1] = (byte)(85 + v / 4); data[o + 2] = (byte)(50 + v / 7); data[o + 3] = (byte)(v > 100 ? 255 : 0); }
        }
        var img = Image.CreateFromData(size, size, false, Image.Format.Rgba8, data);
        img.GenerateMipmaps();
        return ImageTexture.CreateFromImage(img);
    }

    TuneScene TuneBuildScene(Vector2I size)
    {
        var t = new TuneScene();
        t.Layer = new CanvasLayer { Name = "GfxTune", Layer = 11 };
        AddChild(t.Layer);
        t.Vp = new SubViewport { Size = size, OwnWorld3D = true, RenderTargetUpdateMode = SubViewport.UpdateMode.Always, TransparentBg = false };
        t.Layer.AddChild(t.Vp);
        var view = new TextureRect { Texture = t.Vp.GetTexture(), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.Scale, MouseFilter = Control.MouseFilterEnum.Stop };
        view.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        t.Layer.AddChild(view);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(520, 0) };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.07f, 0.085f, 0.11f, 0.93f), BorderColor = new Color(0.4f, 0.55f, 0.75f), BorderWidthTop = 1, BorderWidthBottom = 1, BorderWidthLeft = 1, BorderWidthRight = 1, ContentMarginLeft = 16, ContentMarginRight = 16, ContentMarginTop = 10, ContentMarginBottom = 10, CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6 });
        panel.SetAnchorsPreset(Control.LayoutPreset.CenterBottom);
        panel.GrowHorizontal = Control.GrowDirection.Both; panel.GrowVertical = Control.GrowDirection.Begin;
        panel.OffsetBottom = -40;
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 6);
        t.Title = new Label { Text = "Tuning the graphics for this computer", HorizontalAlignment = HorizontalAlignment.Center };
        t.Title.AddThemeFontSizeOverride("font_size", 18);
        t.Text = new Label { Text = "Checking the hardware…", HorizontalAlignment = HorizontalAlignment.Center, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(490, 0) };
        t.Bar = new ProgressBar { MinValue = 0, MaxValue = 100, ShowPercentage = false, CustomMinimumSize = new Vector2(490, 14) };
        var skip = new Button { Text = "Skip", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter, TooltipText = "Stop the test and keep the current settings." };
        skip.Pressed += () => { _tuneCancel = true; t.Text.Text = "Stopping…"; };
        vb.AddChild(t.Title); vb.AddChild(t.Text); vb.AddChild(t.Bar); vb.AddChild(skip);
        panel.AddChild(vb);
        t.Layer.AddChild(panel);

        var root = new Node3D { Name = "TuneWorld" };
        t.Vp.AddChild(root);
        t.Env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial(), RadianceSize = Sky.RadianceSizeEnum.Size128, ProcessMode = Sky.ProcessModeEnum.Incremental },
            TonemapMode = Godot.Environment.ToneMapper.Aces, AmbientLightSource = Godot.Environment.AmbientSource.Sky, FogEnabled = true, FogDensity = 0.0004f,
        };
        root.AddChild(new WorldEnvironment { Environment = t.Env });
        t.Sun = new DirectionalLight3D { RotationDegrees = new Vector3(-48, -35, 0), LightEnergy = 1.1f };
        root.AddChild(t.Sun);
        t.Cam = new Camera3D { Fov = 70, Near = 0.3f, Current = true };
        root.AddChild(t.Cam);

        // terrain: 4 km, 200×200 cells
        const int N = 200; const float S = 4000f;
        var verts = new Vector3[(N + 1) * (N + 1)]; var nrm = new Vector3[verts.Length]; var uv = new Vector2[verts.Length];
        for (int i = 0; i <= N; i++)
            for (int j = 0; j <= N; j++)
            {
                float x = -S / 2 + j * S / N, z = -S / 2 + i * S / N;
                int k = i * (N + 1) + j;
                verts[k] = new Vector3(x, TuneHeight(x, z), z);
                nrm[k] = new Vector3(TuneHeight(x - 2, z) - TuneHeight(x + 2, z), 4f, TuneHeight(x, z - 2) - TuneHeight(x, z + 2)).Normalized();
                uv[k] = new Vector2(j / (float)N, i / (float)N);
            }
        var idx = new int[N * N * 6]; int q = 0;
        for (int i = 0; i < N; i++)
            for (int j = 0; j < N; j++)
            {
                int a = i * (N + 1) + j, b = a + 1, c = a + N + 1, d = c + 1;
                idx[q++] = a; idx[q++] = b; idx[q++] = d; idx[q++] = a; idx[q++] = d; idx[q++] = c;
            }
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts; arr[(int)Mesh.ArrayType.Normal] = nrm; arr[(int)Mesh.ArrayType.TexUV] = uv; arr[(int)Mesh.ArrayType.Index] = idx;
        var tm = new ArrayMesh(); tm.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        var albedo = TuneNoiseTex(512, false, 0x9E3779B9u); var normal = TuneNoiseTex(512, true, 0x85EBCA6Bu);
        t.TerrainMat = new StandardMaterial3D { AlbedoTexture = albedo, NormalTexture = normal, NormalEnabled = true, Uv1Scale = new Vector3(500, 500, 1), Roughness = 0.95f, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        root.AddChild(new MeshInstance3D { Mesh = tm, MaterialOverride = t.TerrainMat });

        // Prefab-like meshes laid out like a big, prefab-heavy map (v2: the v1 scene — 30 small clusters, 8 materials, one texture —
        // was far lighter than a 4000 m map with 40k+ prefabs and picked High on machines that then lagged): dense monument
        // clusters along the camera path, every object its own node (one draw per surface, like placed prefabs), 48 materials over
        // 6 texture sets, multi-surface buildings, trees with alpha-tested crowns, rocks, props and a grass field.
        var rng = new Random(1234);
        var texA = Enumerable.Range(0, 6).Select(i => TuneNoiseTex(512, false, 0x9E3779B9u + (uint)i * 7919u)).ToArray();
        var texN = Enumerable.Range(0, 6).Select(i => TuneNoiseTex(512, true, 0x85EBCA6Bu + (uint)i * 104729u)).ToArray();
        var mats = Enumerable.Range(0, 48).Select(i => new StandardMaterial3D
        {
            AlbedoColor = Color.FromHsv(i / 48f, 0.35f, 0.75f), AlbedoTexture = texA[i % 6], NormalTexture = texN[(i / 6) % 6], NormalEnabled = true,
            Metallic = i % 4 == 0 ? 0.7f : 0f, Roughness = 0.45f + (i % 5) * 0.1f, Uv1Scale = new Vector3(1 + i % 3, 1 + i % 3, 1),
        }).ToArray();
        var leafMat = new StandardMaterial3D { AlbedoTexture = texA[1], AlbedoColor = new Color(0.35f, 0.55f, 0.25f), Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor, AlphaScissorThreshold = 0.5f, CullMode = BaseMaterial3D.CullModeEnum.Disabled, Roughness = 0.9f };
        static Transform3D At(float x, float y, float z, float yaw = 0f) => new(Basis.FromEuler(new Vector3(0, yaw, 0)), new Vector3(x, y, z));
        static ArrayMesh Combine(params (PrimitiveMesh m, Transform3D xf)[] parts)
        {
            var am = new ArrayMesh();
            foreach (var (m, xf) in parts)
            {
                var a = m.GetMeshArrays();
                var v = (Vector3[])a[(int)Mesh.ArrayType.Vertex];
                var nn = (Vector3[])a[(int)Mesh.ArrayType.Normal];
                for (int i = 0; i < v.Length; i++) { v[i] = xf * v[i]; nn[i] = xf.Basis * nn[i]; }
                a[(int)Mesh.ArrayType.Vertex] = v; a[(int)Mesh.ArrayType.Normal] = nn;
                am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, a);
            }
            return am;
        }
        var bld = Combine((new BoxMesh { Size = new Vector3(24, 12, 24), SubdivideWidth = 4, SubdivideDepth = 4, SubdivideHeight = 2 }, At(0, 0, 0)),
                          (new BoxMesh { Size = new Vector3(26, 1, 26) }, At(0, 6.5f, 0)),
                          (new CylinderMesh { TopRadius = 1.5f, BottomRadius = 1.5f, Height = 8, RadialSegments = 16 }, At(6, 10, 6)));
        var tower = Combine((new CylinderMesh { TopRadius = 6f, BottomRadius = 7f, Height = 30, RadialSegments = 24, Rings = 6 }, At(0, 9, 0)),
                            (new CylinderMesh { TopRadius = 7.5f, BottomRadius = 7.5f, Height = 1.5f, RadialSegments = 24 }, At(0, 24.5f, 0)));
        var tree = Combine((new CylinderMesh { TopRadius = 0.15f, BottomRadius = 0.45f, Height = 6f, RadialSegments = 8, Rings = 2 }, At(0, 0, 0)),
                           (new QuadMesh { Size = new Vector2(6, 7) }, At(0, 4.5f, 0)), (new QuadMesh { Size = new Vector2(6, 7) }, At(0, 4.5f, 0, Mathf.Pi * 0.5f)));
        var rock = new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 24, Rings = 12 };
        var props = new Mesh[]
        {
            new BoxMesh { Size = new Vector3(1.5f, 1.5f, 1.5f) }, new CylinderMesh { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 1.2f, RadialSegments = 16 },
            new BoxMesh { Size = new Vector3(3f, 0.3f, 1.2f) }, new CylinderMesh { TopRadius = 0.2f, BottomRadius = 0.2f, Height = 4f, RadialSegments = 8 },
            new SphereMesh { Radius = 0.6f, Height = 1.2f, RadialSegments = 12, Rings = 6 }, new BoxMesh { Size = new Vector3(2.5f, 2.2f, 5f) },
        };
        void Add(Mesh m, float x, float z, float scale, float yOff, int cat, float r, Material m0, Material m1 = null, Material m2 = null)
        {
            var mi = new MeshInstance3D { Mesh = m };
            var ms = new[] { m0, m1 ?? m0, m2 ?? m0 };
            for (int s = 0; s < m.GetSurfaceCount() && s < 3; s++) mi.SetSurfaceOverrideMaterial(s, ms[s]);
            mi.Transform = new Transform3D(Basis.FromEuler(new Vector3(0, (float)rng.NextDouble() * 6.28f, 0)).Scaled(Vector3.One * scale), new Vector3(x, TuneHeight(x, z) + yOff * scale, z));
            root.AddChild(mi);
            t.Items.Add((mi, r * scale, cat, (float)rng.NextDouble()));
        }
        float Rnd(float a, float b) => a + (float)rng.NextDouble() * (b - a);
        Material M() => mats[rng.Next(mats.Length)];
        for (int c = 0; c < 70; c++)
        {
            // 40 monument-like clusters within ~350 m of the camera path (x −600…−450, z ≈ −200), the rest over the map
            bool near = c < 40;
            float cx = near ? Rnd(-850, -150) : Rnd(-1800, 1800), cz = near ? Rnd(-500, 100) : Rnd(-1800, 1800);
            for (int k = 0; k < 8; k++) Add(bld, cx + Rnd(-55, 55), cz + Rnd(-55, 55), Rnd(0.7f, 1.3f), 5f, 0, 18f, M(), M(), M());
            if (c % 3 == 0) Add(tower, cx + Rnd(-40, 40), cz + Rnd(-40, 40), 1f, 0f, 0, 20f, M(), M());
            for (int k = 0; k < 300; k++) Add(props[k % props.Length], cx + Rnd(-80, 80), cz + Rnd(-80, 80), Rnd(0.7f, 1.6f), 0.5f, 3, 1.4f, M());
        }
        for (int k = 0; k < 1500; k++) Add(rock, Rnd(-1900, 1900), Rnd(-1900, 1900), Rnd(2f, 14f), 0.2f, 1, 1f, M());
        for (int k = 0; k < 9000; k++)
        {
            float x = k % 3 == 0 ? Rnd(-900, 500) : Rnd(-1900, 1900), z = k % 3 == 0 ? Rnd(-650, 250) : Rnd(-1900, 1900);
            Add(tree, x, z, Rnd(0.8f, 1.5f), 0f, 2, 5.2f, mats[k % 6], leafMat, leafMat);
        }

        // instanced grass along the camera path
        var grassMat = new StandardMaterial3D { AlbedoTexture = texA[0], AlbedoColor = new Color(0.5f, 0.75f, 0.35f), Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor, AlphaScissorThreshold = 0.5f, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        t.GrassMax = 60000;
        t.Grass = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = new QuadMesh { Size = new Vector2(0.9f, 0.9f), Material = grassMat }, InstanceCount = t.GrassMax };
        for (int k = 0; k < t.GrassMax; k++)
        {
            float x = Rnd(-660, -300), z = Rnd(-270, -130);
            t.Grass.SetInstanceTransform(k, new Transform3D(Basis.FromEuler(new Vector3(0, Rnd(0, 6.28f), 0)), new Vector3(x, TuneHeight(x, z) + 0.45f, z)));
        }
        root.AddChild(new MultiMeshInstance3D { Multimesh = t.Grass });
        return t;
    }

    void TuneCamReset(TuneScene t) { t.CamT = 0; TuneCamMove(t, 0); }
    void TuneCamMove(TuneScene t, float dt)
    {
        t.CamT += dt;
        float x = -600f + t.CamT * 28f, z = -200f + Mathf.Sin(t.CamT * 0.4f) * 20f;
        var p = new Vector3(x, TuneHeight(x, z) + 30f, z);
        var dir = new Vector3(Mathf.Cos(t.CamT * 0.15f), -0.12f, Mathf.Sin(t.CamT * 0.15f) * 0.6f).Normalized();
        t.Cam.LookAtFromPosition(p, p + dir * 100f, Vector3.Up);
    }

    // A candidate's settings on the test scene (same meaning as ApplyGraphics2 / PerfApplyRange on a map).
    void TuneConfigure(TuneScene t, GfxSnap s)
    {
        var g = s.G; var vp = t.Vp;
        vp.Scaling3DScale = Math.Clamp(g.RenderScale, 0.25f, 2f);
        vp.Scaling3DMode = g.RenderScale >= 0.999f || GfxCompat ? Viewport.Scaling3DModeEnum.Bilinear : g.ScaleMode == 2 ? Viewport.Scaling3DModeEnum.Fsr2 : g.ScaleMode == 1 ? Viewport.Scaling3DModeEnum.Fsr : Viewport.Scaling3DModeEnum.Bilinear;
        vp.Msaa3D = (Viewport.Msaa)Math.Clamp(s.Msaa, 0, 3);
        vp.ScreenSpaceAA = g.PostAa == 1 ? Viewport.ScreenSpaceAAEnum.Fxaa : Viewport.ScreenSpaceAAEnum.Disabled;
        vp.UseTaa = g.PostAa == 2;
        vp.MeshLodThreshold = g.Preset == 0 ? 4f : g.Preset == 1 ? 2f : 1f;
        t.Env.SsaoEnabled = s.Ssao; t.Env.SsilEnabled = s.Ssil; t.Env.SsrEnabled = g.Ssr; t.Env.GlowEnabled = s.Glow;
        int sh = s.ShadowsOn ? Math.Clamp(g.Shadows, 1, 4) : 0;
        t.Sun.ShadowEnabled = sh > 0;
        t.Sun.DirectionalShadowMode = sh <= 1 ? DirectionalLight3D.ShadowMode.Parallel2Splits : DirectionalLight3D.ShadowMode.Parallel4Splits;
        t.Sun.DirectionalShadowMaxDistance = new[] { 100f, 300f, 600f, 1000f, 2000f }[sh];
        RenderingServer.DirectionalShadowAtlasSetSize(new[] { 512, 1024, 2048, 4096, 8192 }[sh], sh < 4);   // global: ApplyGraphics restores it
        var soft = new[] { RenderingServer.ShadowQuality.Hard, RenderingServer.ShadowQuality.Hard, RenderingServer.ShadowQuality.SoftLow, RenderingServer.ShadowQuality.SoftMedium, RenderingServer.ShadowQuality.SoftHigh }[sh];
        RenderingServer.DirectionalSoftShadowFilterSetQuality(soft);
        t.Cam.Far = Math.Max(500f, s.ViewDist);
        t.TerrainMat.NormalEnabled = g.NormalMaps;
        float veg = Math.Clamp(g.Vegetation, 0f, 1f), det = g.Detail, bias = s.P.LodOn ? Math.Clamp(s.P.LodBias, 0.1f, 20f) : 4f;
        float[] game = { 0f, 1200f, 450f, 220f };   // typical game LOD cull distances per category (× LOD distance)
        foreach (var (mi, r, cat, h) in t.Items)
        {
            bool thin = cat == 2 && h >= veg;
            float cap = det > 0f && r < 60f ? Math.Max(60f, r * det) : 0f;
            cap = Min0(cap, s.P.CatMax[cat]);
            if (game[cat] > 0f) cap = Min0(cap, game[cat] * bias);
            if (thin) cap = PerfMinDist;
            if (cap > 0f) cap = Math.Max(cap, PerfMinDist);
            mi.VisibilityRangeEnd = cap;
            mi.CastShadow = !s.P.SmallShadows && r < 4f ? GeometryInstance3D.ShadowCastingSetting.Off : GeometryInstance3D.ShadowCastingSetting.On;
        }
        t.Grass.VisibleInstanceCount = (int)(t.GrassMax * veg);
    }

    static double TuneMedian(List<double> v) { if (v.Count == 0) return 0; var a = v.OrderBy(x => x).ToList(); return a[a.Count / 2]; }

    // Median frame time of the whole app (vsync off, main 3-D view disabled) while the camera flies; GPU / CPU render time of
    // the test viewport alongside.
    async Task<(double ms, double gpu, double cpu)> TuneMeasure(TuneScene t, int warm, double secs, double slow)
    {
        TuneCamReset(t);
        var rid = t.Vp.GetViewportRid();
        RenderingServer.ViewportSetMeasureRenderTime(rid, true);
        for (int i = 0; i < warm && !_tuneCancel; i++) { await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); TuneCamMove(t, 1f / 60f); }
        var dts = new List<double>(); var gp = new List<double>(); var cp = new List<double>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double last = -1;
        while (!_tuneCancel && (sw.Elapsed.TotalSeconds < secs || dts.Count < 6) && sw.Elapsed.TotalSeconds < 4.0)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            double now = sw.Elapsed.TotalMilliseconds;
            if (last >= 0) { dts.Add(now - last); gp.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(rid)); cp.Add(RenderingServer.ViewportGetMeasuredRenderTimeCpu(rid)); }
            TuneCamMove(t, (float)Math.Min(0.1, last >= 0 ? (now - last) / 1000.0 : 0.016));
            last = now;
        }
        _tuneDraws = RenderingServer.ViewportGetRenderInfo(rid, RenderingServer.ViewportRenderInfoType.Visible, RenderingServer.ViewportRenderInfo.DrawCallsInFrame)
                   + RenderingServer.ViewportGetRenderInfo(rid, RenderingServer.ViewportRenderInfoType.Shadow, RenderingServer.ViewportRenderInfo.DrawCallsInFrame);
        return (TuneMedian(dts) * slow, TuneMedian(gp) * slow, TuneMedian(cp) * slow);
    }

    sealed class TuneResult
    {
        public TuneHw Hw;
        public readonly double[] Ms = new double[5], Gpu = new double[5], Cpu = new double[5];
        public int Tested, Suggested = -1, Level, Threads;
        public double RamGb, PredFps;
        public GfxSnap Snap;
        public string Summary = "", Why = "";
    }

    long _tuneDraws;
    double TunePredFps(double ms) => ms <= 0 ? 0 : 1000.0 / (_tuneBaseMs + ms * GfxTuneK);

    // Runs detection + the test scene; null when skipped / failed. The live settings are unchanged afterwards.
    async Task<TuneResult> GfxRunTune(string sim)
    {
        if (_tuneRunning) return null;
        _tuneRunning = true; _tuneCancel = false;
        var r = new TuneResult();
        TuneScene t = null;
        var vs = DisplayServer.WindowGetVsyncMode(); int maxFps = Engine.MaxFps;
        var mainVp = GetViewport(); bool d3 = mainVp.Disable3D;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            r.Hw = TuneDetectHw(sim ?? System.Environment.GetEnvironmentVariable("RUSTBUILD_TUNE_SIM"));
            GD.Print($"[tune] hardware: {r.Hw.Text}; CPU {r.Hw.Cpu}; vendor {r.Hw.Vendor}");
            t = TuneBuildScene(new Vector2I(Math.Max(320, (int)DisplayServer.WindowGetSize().X), Math.Max(240, (int)DisplayServer.WindowGetSize().Y)));
            t.Text.Text = $"{r.Hw.Text}\nChecking the processor…";
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            int cores = r.Hw.Cores;
            var (st, mt) = await Task.Run(() =>
            {
                double s1 = TuneCpuLoop(150);
                var a = new double[Math.Clamp(System.Environment.ProcessorCount, 1, 32)];
                Parallel.For(0, a.Length, i => a[i] = TuneCpuLoop(150));
                return (s1, a.Sum());
            });
            r.Hw.CpuScore = st * r.Hw.CpuMul; r.Hw.CpuMulti = mt * r.Hw.CpuMul * Math.Min(1.0, cores / (double)Math.Max(1, System.Environment.ProcessorCount));
            _tuneBaseMs = GfxTuneBaseMs * Math.Clamp(GfxTuneCpuRef / Math.Max(1, r.Hw.CpuScore), 0.6, 4) * r.Hw.Slow;
            GD.Print($"[tune] CPU loop: {r.Hw.CpuScore:F0} single, {r.Hw.CpuMulti:F0} all threads → editor base {_tuneBaseMs:F1} ms");
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled); Engine.MaxFps = 0;
            mainVp.Disable3D = true;
            for (int p = 0; p <= 4 && !_tuneCancel; p++)
            {
                var s = GfxCapture(); GfxPresetInto(s, p);
                TuneConfigure(t, s);
                t.Text.Text = $"{r.Hw.Text}\nTesting {GfxPresetNames[p]}…";
                t.Bar.Value = 10 + p * 18;
                var (ms, gpu, cpu) = await TuneMeasure(t, p == 0 ? 15 : 6, 0.8, r.Hw.Slow);
                r.Ms[p] = ms; r.Gpu[p] = gpu; r.Cpu[p] = cpu; r.Tested = p + 1;
                GD.Print($"[tune] {GfxPresetNames[p]}: {ms:F2} ms/frame (gpu {gpu:F2}, cpu {cpu:F2}, {_tuneDraws} draws) → ~{TunePredFps(ms):F0} FPS on a heavy map");
                if (TunePredFps(ms) < GfxTuneTargetFps) break;   // higher presets only get slower
            }
            if (_tuneCancel) { GD.Print("[tune] skipped"); return null; }
            t.Bar.Value = 100;
            TuneChoose(r);
            GD.Print($"[tune] {r.Summary} ({sw.ElapsedMilliseconds} ms)");
            return r;
        }
        catch (Exception e) { GD.PrintErr("[tune] failed: " + e); return null; }
        finally
        {
            DisplayServer.WindowSetVsyncMode(vs); Engine.MaxFps = maxFps;
            mainVp.Disable3D = d3;
            if (t != null && GodotObject.IsInstanceValid(t.Layer)) t.Layer.QueueFree();
            _gfxDeferDetail = true;
            try { ApplyGraphics(); } finally { _gfxDeferDetail = false; }   // global shadow atlas / filter back to the live settings
            _tuneRunning = false;
        }
    }

    // Picks the settings from the measurements: one step below the highest preset that reaches the target, then hardware caps.
    void TuneChoose(TuneResult r)
    {
        var hw = r.Hw;
        int sug = -1;
        for (int p = 0; p < r.Tested; p++) if (TunePredFps(r.Ms[p]) >= GfxTuneTargetFps) sug = p;
        r.Suggested = sug;
        int L = sug - 1;   // biased low: easier to turn settings up later than down in lag
        if (sug < 0 && r.Tested > 0 && TunePredFps(r.Ms[0]) < GfxTuneLowFps) L = -2;
        var why = new List<string>(); var adj = new List<string>();
        void Cap(int max, string reason) { if (L > max) { L = max; why.Add(reason); } }
        double vgb = hw.Vram / 1073741824.0;
        if (hw.Vram > 0) { if (vgb <= 0.6) Cap(0, "video memory"); else if (vgb <= 1.1) Cap(1, "video memory"); else if (vgb <= 4.1) Cap(2, "video memory"); else if (vgb <= 8.1) Cap(3, "video memory"); }
        if (hw.Integrated) Cap(1, "integrated graphics");
        if (hw.RamGb <= 4.5) Cap(0, "RAM"); else if (hw.RamGb <= 8.5) Cap(2, "RAM");
        if (hw.Cores <= 2) Cap(0, "CPU cores"); else if (hw.Cores <= 4) Cap(2, "CPU cores");
        double cpuRel = hw.CpuScore / GfxTuneCpuRef;
        if (cpuRel < 0.35) Cap(0, "CPU speed"); else if (cpuRel < 0.6) Cap(2, "CPU speed");
        r.Level = L;

        int p0 = Math.Max(0, L);
        var s = GfxCapture();
        GfxPresetInto(s, p0);
        var g = s.G;
        if (L <= -1)
        {
            bool min = L <= -2;
            g.RenderScale = min ? 0.4f : 0.5f; g.ScaleMode = 1;
            g.Vegetation = min ? 0.15f : 0.25f; g.Detail = min ? 90f : 120f;
            s.ViewDist = min ? 3000f : 4000f;
            for (int c = 0; c < 4; c++) s.P.CatMax[c] = Math.Max(150f, s.P.CatMax[c] * (min ? 0.6f : 0.75f));
            s.P.LodBias = min ? 0.5f : 0.6f;
        }
        // textures from video memory / RAM
        int texCap = 8192;
        if (hw.Vram > 0) texCap = vgb <= 0.6 ? 256 : vgb <= 1.1 ? 512 : vgb <= 2.1 ? 1024 : vgb <= 4.1 ? 2048 : 8192;
        if (hw.Integrated) texCap = Math.Min(texCap, 1024);
        if (hw.RamGb <= 8.5) texCap = Math.Min(texCap, 512); else if (hw.RamGb <= 12.5) texCap = Math.Min(texCap, 1024);
        g.MaxTex = Math.Min(g.MaxTex, texCap); g.TerrainTex = Math.Min(g.TerrainTex, Math.Min(4096, texCap));
        if (texCap <= 512) { g.CompressMeshes = true; g.KeepCaches = false; }
        // render scale from the window size (pixel budget per level)
        double px = Math.Max(1, (double)hw.Window.X * hw.Window.Y);
        double budget = new[] { 0.8e6, 1.3e6, 2.1e6, 3.7e6, 8.3e6 }[p0];
        float rs = (float)Math.Floor(Math.Min(g.RenderScale, Math.Max(0.4, Math.Sqrt(budget / px))) * 20) / 20f;
        if (rs < g.RenderScale - 0.001f) { g.RenderScale = rs; if (g.ScaleMode == 0 && p0 > 0) g.ScaleMode = 1; adj.Add("render scale for the window size"); }
        // CPU- or GPU-bound at the picked level
        int tl = Math.Min(p0, r.Tested - 1);
        if (tl >= 0 && r.Cpu[tl] > 0 && r.Gpu[tl] > 0)
        {
            if (r.Cpu[tl] > r.Gpu[tl] * 1.25)
            {
                g.Vegetation = Math.Max(0.15f, g.Vegetation * 0.85f);
                for (int c = 2; c < 4; c++) if (s.P.CatMax[c] > 0f) s.P.CatMax[c] = Math.Max(150f, s.P.CatMax[c] * 0.85f);
                adj.Add("fewer objects: CPU-bound");
            }
            else if (r.Gpu[tl] > r.Cpu[tl] * 1.25 && g.RenderScale > 0.45f) { g.RenderScale = Math.Max(0.4f, g.RenderScale - 0.05f); adj.Add("lower render scale: GPU-bound"); }
        }
        // loading threads (each worker holds decoded assets in memory) and Max RAM, both below the defaults
        int[] threadVals = { 1, 2, 4, 6, 8, 12, 16 };
        int want = Math.Max(1, Math.Min(Math.Min(hw.Cores - 1, 12), (int)(hw.RamGb / 2.5)));
        int th = threadVals.Where(v => v <= want).DefaultIfEmpty(1).Max();
        s.LoadThreads = th == Math.Clamp(hw.Cores - 1, 1, 12) && !hw.Sim ? 0 : th;
        r.Threads = th;
        double ram = hw.RamGb <= 8.5 ? hw.RamGb * 0.5 : hw.RamGb <= 16.5 ? hw.RamGb - 5 : hw.RamGb - 6;
        r.RamGb = Math.Max(2, Math.Floor(ram * 2) / 2);
        // preset label: the plain preset when nothing differs from it, else Custom
        var pure = GfxCapture(); GfxPresetInto(pure, p0); pure.LoadThreads = s.LoadThreads;
        g.Preset = pure.Key() == s.Key() ? p0 : 5;
        r.Snap = s;
        r.Why = (why.Count > 0 ? " (limited by " + string.Join(", ", why.Distinct()) + ")" : "") + (adj.Count > 0 ? "; " + string.Join(", ", adj) : "");
        r.PredFps = r.Tested > tl && tl >= 0 ? TunePredFps(r.Ms[tl]) * (L < 0 ? 1.3 : 1.0) : 0;
        var tests = string.Join(", ", Enumerable.Range(0, r.Tested).Select(p => $"{GfxPresetNames[p]} {TunePredFps(r.Ms[p]):F0}"));
        r.Summary = $"{GfxTuneLevelName(L)}{r.Why} for {hw.Text}. Test (FPS): {tests}; suggests {(sug >= 0 ? GfxPresetNames[sug] : "below Very Low")}, picked one step lower. Render scale {g.RenderScale * 100:F0} %, textures {g.MaxTex}, {th} loading threads, Max RAM {r.RamGb:0.#} GB.";
    }

    // ---------- first start ----------
    // Boot hook (Main.Boot, before the start screen): runs once per machine / tune version unless the user already has
    // custom settings, RUSTBUILD_GFX forces a preset or RUSTBUILD_NO_TUNE=1.
    async Task GfxTuneBoot()
    {
        if (_gfxTuneVer >= GfxTuneVersion) return;
        if (int.TryParse(System.Environment.GetEnvironmentVariable("RUSTBUILD_GFX"), out _) || System.Environment.GetEnvironmentVariable("RUSTBUILD_NO_TUNE") == "1") return;
        if (!GfxTuneBootWanted()) { _gfxTuneVer = GfxTuneVersion; SavePrefs(); return; }   // the user's own settings stay
        var r = await GfxRunTune(null);
        _gfxTuneVer = GfxTuneVersion;
        if (r == null) { SavePrefs(); return; }
        GfxTakeResult(r);
        GfxApplyNow(r.Snap);
        Notify($"Graphics set to {GfxTuneLevelName(r.Level)} for this computer (about {r.PredFps:F0} FPS expected). It is easier to turn settings up than down: Preferences ▸ Graphics.", LogNotice);
    }

    // First start, or settings still from the v1 test (its preset, or the Custom result it applied); a preset the user picked
    // and v0 custom settings stay.
    bool GfxTuneBootWanted()
    {
        if (_gfxFirstRun) return true;
        if (_gfxTuneVer == 1 && _gfxTunedBase >= 0) return _gfx.Preset == _gfxTunedBase || _gfx.Preset == 5;
        return _gfx.Preset != 5;
    }

    void GfxTakeResult(TuneResult r)
    {
        _gfxTuneRam = r.RamGb;
        if (r.Hw.Sim) return;   // a simulated machine (verifier) only stages its result
        _gfxTuneSummary = r.Summary;
        _gfxTunedBase = Math.Max(0, r.Level);
        _gfxRecommended = Math.Max(0, r.Level);
    }

    // ---------- Graphics page ----------
    void GfxTuneButtons(HBoxContainer row, Label note)
    {
        _gfxTuneNote = note;
        var b = new Button { Text = "Detect & tune…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Detects the GPU, CPU, RAM and screen, runs a few seconds of a test scene and picks settings one step below what it suggests. Press Apply to use them." };
        b.Pressed += () => _ = GfxTuneMenu(null);
        row.AddChild(b);
        if (note.GetParent() is VBoxContainer vb)
        {
            var hb = new HBoxContainer();
            hb.AddChild(new Label { Text = "Offer lower settings", CustomMinimumSize = new Vector2(170, 0), TooltipText = "After a map load, offer to lower the graphics settings when the frame rate stays below 30 FPS (45 FPS on maps with many prefabs).", MouseFilter = Control.MouseFilterEnum.Pass });
            var c = new CheckBox { Text = "when the frame rate stays low", FocusMode = Control.FocusModeEnum.None };
            c.Toggled += on => { if (_gfxUiSync) return; Gs.LowFpsAsk = on; GfxChanged(false); };
            _gfxRefresh.Add(() => c.ButtonPressed = Gs.LowFpsAsk);
            hb.AddChild(c);
            vb.AddChild(hb);
        }
    }

    // Button: the result is staged on the page (Apply uses it).
    async Task<string> GfxTuneMenu(string sim)
    {
        if (_tuneRunning || BusyActive || MapLoading) return "busy";
        var r = await GfxRunTune(sim);
        if (r == null) { if (_gfxTuneNote != null) _gfxTuneNote.Text = "Detect & tune was skipped; nothing changed."; return _tuneLast = "skipped"; }
        _gs = null;
        var stage = Gs;
        var keepUi = (stage.Bright, stage.Contrast, stage.Sat, stage.FpsLimit, stage.Splat, stage.LowFpsAsk, stage.G.Driver);
        GfxTakeResult(r);
        _gs = r.Snap.Clone();
        (_gs.Bright, _gs.Contrast, _gs.Sat, _gs.FpsLimit, _gs.Splat, _gs.LowFpsAsk, _gs.G.Driver) = keepUi;
        SavePrefs();
        if (_gfxTuneNote != null) _gfxTuneNote.Text = $"Detect & tune: {GfxTuneLevelName(r.Level)}{r.Why}, about {r.PredFps:F0} FPS expected. Press Apply to use these settings (Max RAM {r.RamGb:0.#} GB, {r.Threads} loading threads included).";
        GfxSyncUi();
        return _tuneLast = r.Summary;
    }

    // ---------- low frame rate after a map load ----------
    double _lfStart, _lfUntil, _lfNext;
    readonly List<double> _lfSamples = new();
    bool _lfShown;
    PanelContainer _lfWin;
    Label _lfText;
    string _lfLast = "";

    bool _lfHeavy;
    double GfxLowFpsLimit => _lfHeavy ? GfxTuneLowFpsHeavy : GfxTuneLowFps;
    // After every map build: heavy maps (many prefabs) are watched longer and against a higher limit, so settings the test
    // picked that are too high for this map are offered lower soon after it loads.
    void GfxLowFpsArm() { double now = NowS; _lfHeavy = instances.Count >= GfxHeavyMapPrefabs; _lfStart = now + (_lfHeavy ? 5 : 8); _lfUntil = _lfStart + (_lfHeavy ? 300 : 180); _lfNext = 0; _lfSamples.Clear(); _lfShown = false; }

    void GfxLowFpsTick(double delta)
    {
        if (!_gfxLowFpsAsk || _lfShown || _lfUntil <= 0) return;
        double now = NowS;
        if (now > _lfUntil) { _lfUntil = 0; return; }
        if (now < _lfStart || now < _lfNext) return;
        _lfNext = now + 1;
        var w = GetWindow();
        if (MapLoading || BusyActive || _benchRunning || _tuneRunning || _shotBusy || _perfFpsBusy || _gfxApplying || instances.Count == 0
            || (w != null && (!w.HasFocus() || w.Mode == Window.ModeEnum.Minimized)) || (Engine.MaxFps > 0 && Engine.MaxFps < 45)) { _lfSamples.Clear(); return; }
        _lfSamples.Add(Engine.GetFramesPerSecond());
        if (_lfSamples.Count > 15) _lfSamples.RemoveAt(0);
        if (_lfSamples.Count < 15) return;
        double med = TuneMedian(_lfSamples);
        if (med >= GfxLowFpsLimit) return;
        _lfShown = true;
        if (GfxAtMinimum()) { GD.Print($"[gfx] low frame rate ({med:F0} FPS) at the lowest settings: no offer"); return; }
        GfxLowFpsShow(med);
    }

    bool GfxAtMinimum() => (_gfx.Preset == 0 || _gfx.Preset == 5) && _gfx.RenderScale <= 0.41f && _gfx.Vegetation <= 0.16f && !_gfxShadows;

    void GfxLowFpsShow(double fps)
    {
        if (_lfWin == null || !GodotObject.IsInstanceValid(_lfWin))
        {
            _lfWin = new PanelContainer { Name = "LowFpsPanel", Visible = false };
            var vb = new VBoxContainer();
            vb.AddThemeConstantOverride("separation", 8);
            _lfText = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
            vb.AddChild(_lfText);
            var hb = new HBoxContainer();
            hb.AddThemeConstantOverride("separation", 6);
            Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; hb.AddChild(b); return b; }
            B("Lower settings", "One step lower now (textures stay until the next map load).", () => { _lfWin.Visible = false; _ = GfxLowerAsync(); });
            B("Detect & tune…", "Run the hardware test; the result waits in Preferences ▸ Graphics for Apply.", () => { _lfWin.Visible = false; OpenSettings("Graphics"); _ = GfxTuneMenu(null); });
            B("Not now", "Keep the settings.", () => { _lfWin.Visible = false; _lfLast = "dismissed"; });
            B("Don't ask again", "Never offer this again (Preferences ▸ Graphics ▸ Offer lower settings).", () => { _lfWin.Visible = false; _gfxLowFpsAsk = false; SavePrefs(); GfxSyncUi(); _lfLast = "never"; });
            vb.AddChild(hb);
            _lfWin.AddChild(vb);
            MakeFloating(_lfWin, "Low frame rate", 420, 0);
        }
        _lfText.Text = $"The editor is running at about {fps:F0} FPS on this map{(_lfHeavy ? $" ({instances.Count:N0} prefabs)" : "")}, well below {GfxTuneTargetFps:F0}. Lower the graphics settings ({GfxPresetNames[Math.Clamp(_gfx.Preset, 0, 5)]} now)?" + VramNoteLine();   // Vram.cs
        var vs = GetViewport().GetVisibleRect().Size;
        _lfWin.Position = new Vector2(vs.X * 0.5f - 220, 90);
        _lfWin.Visible = true;
        _lfWin.MoveToFront();
        _lfLast = $"offered at {fps:F0} FPS";
        GD.Print($"[gfx] low frame rate notice: {fps:F0} FPS (preset {GfxPresetNames[Math.Clamp(_gfx.Preset, 0, 5)]})");
    }

    // One step lower: the preset below (texture settings kept: they need a map reload), or below Very Low / custom a cut of
    // every expensive setting. Applied at once; the frame rate is watched again afterwards.
    async Task GfxLowerAsync()
    {
        var s = GfxCapture();
        int p = _gfx.Preset;
        if (p >= 1 && p <= 4)
        {
            var keep = (s.G.MaxTex, s.G.TerrainTex, s.G.NormalMaps, s.G.CompressMeshes, s.BakeRes);
            GfxPresetInto(s, p - 1);
            (s.G.MaxTex, s.G.TerrainTex, s.G.NormalMaps, s.G.CompressMeshes, s.BakeRes) = keep;
            var pure = GfxCapture(); GfxPresetInto(pure, p - 1);
            if (GfxTexDiff(pure, s)) s.G.Preset = 5;
        }
        else
        {
            var g = s.G;
            g.RenderScale = Math.Max(0.4f, g.RenderScale - 0.1f); if (g.ScaleMode == 0 && g.RenderScale < 0.99f) g.ScaleMode = 1;
            g.Vegetation = Math.Max(0.15f, g.Vegetation * 0.7f);
            g.Detail = g.Detail <= 0f ? 150f : Math.Max(80f, g.Detail * 0.75f);
            s.ViewDist = Math.Max(3000f, s.ViewDist * 0.7f);
            float[] vl = { 2000f, 1000f, 400f, 300f };
            for (int c = 0; c < 4; c++) s.P.CatMax[c] = s.P.CatMax[c] <= 0f ? vl[c] : Math.Max(150f, s.P.CatMax[c] * 0.7f);
            s.P.LodBias = Math.Max(0.4f, s.P.LodBias * 0.75f);
            s.P.SmallShadows = false;
            g.Shadows = Math.Max(0, g.Shadows - 1); s.ShadowsOn = g.Shadows > 0;
            s.Msaa = 0; s.Ssao = false; s.Ssil = false; g.Ssr = false; s.Glow = false;
            g.Preset = 5;
        }
        _gs = null;
        await GfxApplyAsync(s, "Lowering graphics settings");
        Notify($"Graphics lowered to {GfxPresetNames[Math.Clamp(_gfx.Preset, 0, 5)]} (render scale {_gfx.RenderScale * 100:F0} %). Turn them up again in Preferences ▸ Graphics.");
        _lfLast = "lowered to " + GfxPresetNames[Math.Clamp(_gfx.Preset, 0, 5)];
        GfxLowFpsArm();
    }


    async Task DebugGfxTuneRun(string sim, bool apply)
    {
        try
        {
            OpenSettings("Graphics");
            string r = await GfxTuneMenu(string.IsNullOrEmpty(sim) ? null : sim);
            if (r == "busy" || r == "skipped") { _tuneLast = "FAIL " + r; return; }
            var st = Gs;
            var fails = new List<string>();
            bool same = GfxCapture().Key() == st.Key();
            if (!same && !GfxDirty) fails.Add("result not staged");
            string picked = $"picked: preset={GfxPresetNames[Math.Clamp(st.G.Preset, 0, 5)]} scale={st.G.RenderScale:F2} msaa={st.Msaa} postAa={st.G.PostAa} shadows={(st.ShadowsOn ? st.G.Shadows : 0)} ssao={st.Ssao} ssr={st.G.Ssr} glow={st.Glow} tex={st.G.MaxTex}/{st.G.TerrainTex} veg={st.G.Vegetation:F2} detail={st.G.Detail:F0} view={st.ViewDist:F0} lod={st.P.LodBias:F2} max=[{string.Join(",", st.P.CatMax.Select(v => v.ToString("F0")))}] threads={st.LoadThreads} ram={_gfxTuneRam:0.#}";
            if (apply)
            {
                await GfxApplyAsync(st.Clone());
                if (GfxDirty || GfxCapture().Key() != st.Key()) fails.Add("apply");
            }
            _tuneLast = (fails.Count == 0 ? "ok " : "FAIL " + string.Join(", ", fails) + " ") + (same ? "(same as the current settings) " : "") + picked + " | " + r;
        }
        catch (Exception e) { _tuneLast = "FAIL exception " + e.Message; }
        GD.Print("[tune] verifier: " + _tuneLast);
    }

}
