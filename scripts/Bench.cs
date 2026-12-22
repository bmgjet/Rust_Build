extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Benchmark (Preferences ▸ Graphics ▸ Benchmark): generates a fixed procedural map whose height comes from
// https://bmgjet.com/NZMap.png (downloaded once, cached in the data folder; MapGenny island conversion as in File ▸
// Import Heightmap), Multi Island with 4 islands and no doubled-up monuments (RustWorldGen tunables "island.multi",
// "island.max", "mon.nodouble" — set when the generator has them), times generation + load, then flies the camera
// island by island to every monument and circles each one while the FPS is recorded (shown on screen).
// Result: FPS per monument, average / min / max, a score, and a settings key that encodes the graphics settings
// used — paste it into the key box to load the same settings on another machine for a fair comparison.
public partial class Main
{
    const string BenchImageUrl = "https://bmgjet.com/NZMap.png";
    const uint BenchSize = 6000, BenchSeed = 20261018;
    static string BenchDir => UserFile("benchmark");

    sealed class BenchStop
    {
        public string Name; public int Island; public Vector3 Pos; public float Radius;
        public int Frames; public double Time, Min = double.MaxValue, Max;
        public double Avg => Time > 0 ? Frames / Time : 0;
    }

    bool _benchRunning, _benchCancel;
    readonly List<BenchStop> _benchStops = new();
    int _benchIdx, _benchPhase;   // phase 0 = flying to the stop, 1 = circling it
    Vector3 _benchFrom, _benchTo;
    double _benchT, _benchLegDur, _benchHoverSec = 5, _benchWinT;
    int _benchWinFrames, _benchIslands;
    float _benchOrbit;
    int _benchFrames; double _benchTime, _benchMin = double.MaxValue, _benchMax, _benchGlobWinT; int _benchGlobWinFrames;
    double _benchGenSec, _benchLoadSec;
    string _benchKey = "", _benchStatus = "", _benchLast = "";
    Label _benchOverlay;
    TaskCompletionSource<bool> _benchFlyDone;
    (DisplayServer.VSyncMode vs, int maxFps, bool fps) _benchRestore;

    // ---------------------------------------------------------------- settings key
    // RB1-<base64url(varints + crc16)>: every graphics setting that changes what is drawn.
    int[] BenchKeyValues() => new[]
    {
        Math.Clamp(_gfx.Preset, 0, 5), (int)Math.Round(_gfx.RenderScale * 100), _gfx.ScaleMode, _gfxMsaa, _gfx.PostAa, _gfx.Shadows,
        _gfx.MaxTex, _gfx.TerrainTex, _gfx.NormalMaps ? 1 : 0, _gfx.Ssr ? 1 : 0, _gfxSsao ? 1 : 0, _gfxSsil ? 1 : 0, _gfxGlow ? 1 : 0,
        (int)Math.Round(_viewDistance / 100f), (int)Math.Round(_gfx.Detail), (int)Math.Round(_gfx.Vegetation * 100), _gfx.CompressMeshes ? 1 : 0,
        _perf.LodOn ? 1 : 0, (int)Math.Round(_perf.LodBias * 100), (int)_perf.CatMax[0], (int)_perf.CatMax[1], (int)_perf.CatMax[2], (int)_perf.CatMax[3],
        _perf.Occlusion ? 1 : 0, _perf.SmallShadows ? 1 : 0, _terrainBakeRes, UseSplatShader ? 1 : 0,
    };

    static ushort BenchCrc(IList<byte> d)
    {
        ushort c = 0xFFFF;
        foreach (byte b in d) { c ^= (ushort)(b << 8); for (int i = 0; i < 8; i++) c = (ushort)((c & 0x8000) != 0 ? (c << 1) ^ 0x1021 : c << 1); }
        return c;
    }

    public string BenchSettingsKey()
    {
        var bytes = new List<byte>();
        foreach (int v0 in BenchKeyValues()) { uint v = (uint)Math.Max(0, v0); do { byte b = (byte)(v & 0x7F); v >>= 7; if (v != 0) b |= 0x80; bytes.Add(b); } while (v != 0); }
        ushort crc = BenchCrc(bytes);
        bytes.Add((byte)(crc >> 8)); bytes.Add((byte)crc);
        return "RB1-" + Convert.ToBase64String(bytes.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    // Loads the settings of a key; returns null on success, else why not.
    public string BenchApplyKey(string key)
    {
        var s = GfxCapture();
        string e = BenchParseKey(key, s);
        if (e != null) return e;
        bool tex = GfxApplyNow(s);   // GfxStaging.cs
        GD.Print($"[bench] settings key applied ({GfxPresetNames[Math.Clamp(_gfx.Preset, 0, 5)]}){(tex ? ", texture settings change with the next map load" : "")}");
        return null;
    }

    // Reads a key into a settings snapshot (the Graphics page stages it until Apply); null on success, else why not.
    string BenchParseKey(string key, GfxSnap s)
    {
        key = (key ?? "").Trim();
        if (!key.StartsWith("RB1-")) return "Not a RustBuild settings key (it starts with RB1-).";
        byte[] bytes;
        try
        {
            string b64 = key[4..].Replace('-', '+').Replace('_', '/');
            b64 += new string('=', (4 - b64.Length % 4) % 4);
            bytes = Convert.FromBase64String(b64);
        }
        catch { return "The key is damaged (not base64)."; }
        if (bytes.Length < 3) return "The key is too short.";
        ushort crc = (ushort)(bytes[^2] << 8 | bytes[^1]);
        var body = new ArraySegment<byte>(bytes, 0, bytes.Length - 2);
        if (BenchCrc(body) != crc) return "The key is damaged (checksum).";
        var vals = new List<int>();
        for (int i = 0; i < body.Count;)
        {
            uint v = 0; int sh = 0; byte b;
            do { b = body[i++]; v |= (uint)(b & 0x7F) << sh; sh += 7; } while ((b & 0x80) != 0 && i < body.Count);
            vals.Add((int)v);
        }
        if (vals.Count < 27) return "The key is from a different RustBuild version.";
        int k = 0;
        var g = s.G; var pf = s.P;
        g.Preset = vals[k++]; g.RenderScale = vals[k++] / 100f; g.ScaleMode = vals[k++]; s.Msaa = vals[k++]; g.PostAa = vals[k++]; g.Shadows = vals[k++];
        s.ShadowsOn = g.Shadows > 0;
        g.MaxTex = vals[k++]; g.TerrainTex = vals[k++]; g.NormalMaps = vals[k++] != 0; g.Ssr = vals[k++] != 0; s.Ssao = vals[k++] != 0; s.Ssil = vals[k++] != 0; s.Glow = vals[k++] != 0;
        s.ViewDist = vals[k++] * 100f; g.Detail = vals[k++]; g.Vegetation = vals[k++] / 100f; g.CompressMeshes = vals[k++] != 0;
        pf.LodOn = vals[k++] != 0; pf.LodBias = vals[k++] / 100f;
        for (int c = 0; c < 4; c++) pf.CatMax[c] = vals[k++];
        pf.Occlusion = vals[k++] != 0; pf.SmallShadows = vals[k++] != 0;
        s.BakeRes = vals[k++]; s.Splat = vals[k++] != 0;
        return null;
    }

    // ---------------------------------------------------------------- height from the image (pipeline step)
    // Inserted after GenerateHeight: replaces the native noise height with the MapGenny island conversion of the image.
    public class BenchHeightFromImage : wg::ProceduralComponent
    {
        public static float[] Src; public static int W, H;
        public override void Process(uint seed)
        {
            if (Src == null) return;
            var hm = wg::TerrainMeta.HeightMap;
            int res = (int)Math.Round(Math.Sqrt(hm.Data.Length));
            var hs = BenchHeightSettings();
            hs.EdgePixels = BenchEdgePixels(res);   // MapGenny edge cut: no land within ~6 % of the map edge
            var h = HmiConvert(Src, W, H, res, hs, null);   // editor layout: row 0 = north
            for (int z = 0; z < res; z++)   // Unity: row 0 = south
            {
                int er = (res - 1 - z) * res;
                for (int x = 0; x < res; x++) hm.SetHeight(x, z, h[er + x] / 32766f);
            }
        }
    }

    // RustWorldGen tunables (TuneRegistry): Multi Island with 4 islands, each monument once; the NZ relief is steep, so ring
    // roads may climb 30° (game 20°).
    static void BenchIslandOptions(WGen.WorldGenConfig cfg, out string note)
    {
        cfg.Tuning["island.multi"] = 1; cfg.Tuning["island.max"] = 4; cfg.Tuning["mon.nodouble"] = 1;
        cfg.Tuning["road.cost.maxslope"] = 30;
        note = "multi island x4, no double-ups";
    }
    static HmSettings BenchHeightSettings() => new HmSettings { MaxH = 120f };   // gentler than the import default (200 m)
    static int BenchEdgePixels(int res) => Math.Max(16, res / 16);

    async Task<string> BenchGetImage()
    {
        string path = Path.Combine(BenchDir, "NZMap.png");
        if (File.Exists(path) && new FileInfo(path).Length > 1000) return path;
        Directory.CreateDirectory(BenchDir);
        BenchSay("Downloading the benchmark heightmap…");
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RustBuild-Benchmark");
        var bytes = await http.GetByteArrayAsync(BenchImageUrl);
        if (bytes.Length < 1000 || bytes[0] != 0x89 || bytes[1] != (byte)'P') throw new IOException("the download is not a PNG image");
        File.WriteAllBytes(path + ".part", bytes);
        File.Move(path + ".part", path, true);
        GD.Print($"[bench] downloaded {BenchImageUrl} ({bytes.Length / 1024} KB) -> {path}");
        return path;
    }

    // ---------------------------------------------------------------- run
    public void BenchStartMenu()
    {
        if (_benchRunning || _genRunning) return;
        var dlg = new ConfirmationDialog
        {
            Title = "Benchmark",
            DialogText = $"The benchmark generates a new {BenchSize} m procedural map (it replaces the open map - unsaved changes are lost),\n" +
                         "times generation and loading, then flies over every monument while measuring FPS.\n" +
                         $"Generation takes about {GenDuration(GenEstimate(BenchSize, Enumerable.Range(0, GenStepCost2000.Length)))} here, the fly-through 10-15 minutes.\nEsc cancels. Start now?",
            OkButtonText = "Start",
        };
        dlg.Confirmed += () => { _ = RunBenchmark(5); dlg.QueueFree(); };
        dlg.Canceled += () => dlg.QueueFree();
        AddChild(dlg);
        dlg.PopupCentered();
    }

    void BenchSay(string s) { _benchStatus = s; if (_status != null) _status.Text = s; if (_benchOverlay != null) _benchOverlay.Text = s; GD.Print("[bench] " + s); }

    public async Task RunBenchmark(double hoverSec)
    {
        if (_benchRunning) return;
        _benchRunning = true; _benchCancel = false; _benchHoverSec = Math.Max(0.5, hoverSec);
        _benchKey = BenchSettingsKey();
        _benchLast = "";
        BenchShowOverlay(true);
        if (_prefsPanel != null) _prefsPanel.Visible = false;
        try
        {
            if (!GenSourceValid) throw new Exception("set the Rust client folder first (Preferences > Folders)");
            string native = GenNativeDll(null, ClientRoot) ?? throw new Exception("RustNative.dll not found in the client folder");
            string png = await BenchGetImage();
            string err = HmiLoadSource(png);
            if (err != null) throw new Exception(err);
            BenchHeightFromImage.Src = _hmiSrc; BenchHeightFromImage.W = _hmiSrcW; BenchHeightFromImage.H = _hmiSrcH;

            var cfg = new WGen.WorldGenConfig { Size = BenchSize, Seed = BenchSeed };
            var pipe = WGen.WorldSetupPipeline.LoadEmbedded();
            int hi = pipe.FindIndex(e => e.Type == "GenerateHeight");
            if (hi < 0) throw new Exception("generator pipeline has no GenerateHeight step");
            var step = new WGen.PipelineEntry { Type = nameof(BenchHeightFromImage) };
            step.Parameters["Description"] = "Height from NZMap.png";
            pipe.Insert(hi + 1, step);
            cfg.Pipeline = pipe;
            BenchIslandOptions(cfg, out string islandNote);
            string clientRoot = ClientRoot, cacheDir = GenCacheDir;
            BenchSay($"Generating the benchmark map ({BenchSize} m, {islandNote})…");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _genRunning = true;
            MapIO.WorldData data;
            var busy = BusyBegin($"Benchmark: generating the {BenchSize} m map", cancellable: true);   // ProgressUI.cs
            cfg.Cancel = busy.Token;
            try
            {
                data = await Task.Run(() =>
                {
                    WGen.RustNativeLoader.DllPath = native;
                    return WGen.WorldGenerator.Generate(cfg, GenSource(clientRoot, cacheDir, "bench"), (s, frac) =>
                    {
                        BusyReport(busy, frac, s);
                        Callable.From(() => BenchSay($"Generating the benchmark map… {(int)(frac * 100)}%  {s}")).CallDeferred();
                    });
                });
                _genWarm = true;
            }
            catch (OperationCanceledException) { _benchCancel = true; throw new Exception("cancelled"); }
            finally { BusyEnd(busy); _genRunning = false; BenchHeightFromImage.Src = null; }
            _benchGenSec = sw.Elapsed.TotalSeconds;
            var rep = WGen.WorldGenerator.LastReport;
            var hs = rep?.Steps.FirstOrDefault(s => s.Type == nameof(BenchHeightFromImage));
            if (hs == null || hs.Status != "ran") throw new Exception("the height-from-image step did not run" + (hs?.Error != null ? ": " + hs.Error : ""));
            if (rep.Islands != null) islandNote += $", generator found {rep.Islands.Count} island(s)";
            if (data?.prefabs == null || data.prefabs.Count == 0) throw new Exception("generation produced no prefabs");
            string map = Path.Combine(BenchDir, "benchmark_nz.map");
            MapIO.WorldFile.Save(map, data);
            WGen.WorldGenerator.ReleaseScene();   // free the generator's scene (spawned prefabs, maps) before the map loads
            BenchSay($"Generated in {_benchGenSec:F1} s ({data.prefabs.Count} prefabs). Loading…");
            sw.Restart();
            data = null;   // the generated WorldData (terrain maps, 34k prefabs) is on disk now: not kept alive through the load
            await ReloadMapAsync(map);
            if (LoadCancelled) { _benchCancel = true; throw new Exception("cancelled"); }   // MapLoadingView.cs
            _benchLoadSec = sw.Elapsed.TotalSeconds;
            if (MapFile != map) throw new Exception("the benchmark map did not load");
            for (int i = 0; i < 30; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);   // first frames settle
            BenchPlanStops();
            if (_benchStops.Count == 0) throw new Exception("no monuments on the benchmark map");
            await BenchFly();
            _benchLast = _benchCancel ? "cancelled" : BenchReport(islandNote);
            if (!_benchCancel) BenchShowResults();
        }
        catch (Exception e)
        {
            _benchLast = "failed: " + e.Message;
            BenchSay("Benchmark " + _benchLast);
            GD.PrintErr("[bench] " + e);
        }
        finally
        {
            _benchRunning = false;
            BenchShowOverlay(false);
        }
    }

    // Islands = connected land (> 1 m) on a coarse grid, biggest first (4); monuments in a nearest-neighbour tour per island.
    void BenchPlanStops()
    {
        _benchStops.Clear();
        float size = _heightSize, half = size * 0.5f;
        int n = 160; float cell = size / n;
        bool Land(int x, int z) => SampleTerrain(-half + (x + 0.5f) * cell, -half + (z + 0.5f) * cell) > 1f;
        var comp = new int[n * n]; Array.Fill(comp, -1);
        var areas = new List<int>(); var cent = new List<Vector2>();
        var q = new Queue<int>();
        for (int s = 0; s < n * n; s++)
        {
            if (comp[s] >= 0 || !Land(s % n, s / n)) continue;
            int id = areas.Count, cnt = 0; double sx = 0, sz = 0;
            q.Enqueue(s); comp[s] = id;
            while (q.Count > 0)
            {
                int c = q.Dequeue(); int cx = c % n, cz = c / n;
                cnt++; sx += cx; sz += cz;
                for (int d = 0; d < 4; d++)
                {
                    int x = cx + (d == 0 ? 1 : d == 1 ? -1 : 0), z = cz + (d == 2 ? 1 : d == 3 ? -1 : 0);
                    if (x < 0 || z < 0 || x >= n || z >= n) continue;
                    int o = z * n + x;
                    if (comp[o] >= 0 || !Land(x, z)) continue;
                    comp[o] = id; q.Enqueue(o);
                }
            }
            areas.Add(cnt); cent.Add(new Vector2(-half + (float)(sx / cnt + 0.5) * cell, -half + (float)(sz / cnt + 0.5) * cell));
        }
        var order = Enumerable.Range(0, areas.Count).OrderByDescending(i => areas[i]).ToList();
        int keep = Math.Min(4, order.Count);
        var islandOf = new Dictionary<int, int>();
        for (int r = 0; r < keep; r++) islandOf[order[r]] = r;
        int IslandAt(Vector3 p)
        {
            int x = Math.Clamp((int)((p.X + half) / cell), 0, n - 1), z = Math.Clamp((int)((p.Z + half) / cell), 0, n - 1);
            int c = comp[z * n + x];
            if (c >= 0 && islandOf.TryGetValue(c, out int r)) return r;
            int best = 0; float bd = float.MaxValue;   // offshore / small land: nearest big island
            for (int k = 0; k < keep; k++) { float d = cent[order[k]].DistanceTo(new Vector2(p.X, p.Z)); if (d < bd) { bd = d; best = k; } }
            return best;
        }
        var mons = new List<BenchStop>();
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) continue;
            string name = MonumentMapName(ins.NewPath ?? pool?.TryGet(ins.Id));
            if (name == null) continue;
            var p = ins.Node.GlobalPosition;
            float rad = 60f;
            if (InstanceAabb(ins, out var bb)) { p = bb.GetCenter(); rad = Math.Clamp(bb.Size.Length() * 0.5f, 40f, 260f); }
            if (mons.Any(o => o.Pos.DistanceTo(p) < 30f)) continue;
            mons.Add(new BenchStop { Name = name, Pos = p, Radius = rad, Island = keep > 0 ? IslandAt(p) : 0 });
        }
        _benchIslands = Math.Max(1, keep);
        var cur = Vector2.Zero;
        for (int isl = 0; isl < _benchIslands; isl++)
        {
            var left = mons.Where(m => m.Island == isl).ToList();
            while (left.Count > 0)
            {
                var nx = left.OrderBy(m => new Vector2(m.Pos.X, m.Pos.Z).DistanceTo(cur)).First();
                left.Remove(nx); _benchStops.Add(nx); cur = new Vector2(nx.Pos.X, nx.Pos.Z);
            }
        }
        GD.Print($"[bench] {_benchStops.Count} monuments on {_benchIslands} island(s) (land masses {areas.Count}): " + string.Join(", ", _benchStops.Select(s => $"{s.Island + 1}:{s.Name}")));
    }

    Vector3 BenchViewPoint(BenchStop s, float ang)
    {
        float r = s.Radius * 1.6f + 60f;
        var p = s.Pos + new Vector3(Mathf.Cos(ang) * r, 0, Mathf.Sin(ang) * r);
        p.Y = Math.Max(Math.Max(SampleTerrain(p.X, p.Z), 0f), s.Pos.Y) + s.Radius * 0.5f + 45f;
        return p;
    }

    void BenchLookAt(Vector3 from, Vector3 at)
    {
        var d = at - from;
        _yaw = Mathf.Atan2(-d.X, -d.Z);
        _pitch = Mathf.Atan2(d.Y, new Vector2(d.X, d.Z).Length());
    }

    async Task BenchFly()
    {
        _benchRestore = (DisplayServer.WindowGetVsyncMode(), Engine.MaxFps, _fpsOn);
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled); Engine.MaxFps = 0; SetFpsCounter(true);
        Select(null);
        _captured = false; Input.MouseMode = Input.MouseModeEnum.Visible;
        _benchFrames = 0; _benchTime = 0; _benchMin = double.MaxValue; _benchMax = 0; _benchGlobWinT = 0; _benchGlobWinFrames = 0;
        _benchIdx = 0; _benchFrom = _cam.GlobalPosition;
        BenchBeginLeg();
        _benchFlyDone = new TaskCompletionSource<bool>();
        try { await _benchFlyDone.Task; }
        finally { DisplayServer.WindowSetVsyncMode(_benchRestore.vs); Engine.MaxFps = _benchRestore.maxFps; SetFpsCounter(_benchRestore.fps); }
    }

    void BenchBeginLeg()
    {
        var s = _benchStops[_benchIdx];
        _benchOrbit = Mathf.Atan2(_benchFrom.Z - s.Pos.Z, _benchFrom.X - s.Pos.X);
        _benchTo = BenchViewPoint(s, _benchOrbit);
        _benchLegDur = Math.Clamp(_benchFrom.DistanceTo(_benchTo) / 70f, 2.5, 12.0);
        _benchT = 0; _benchPhase = 0;
    }

    // PerfTick: drives the camera during the fly-through and records frame times.
    void BenchTick(double delta)
    {
        if (!_benchRunning || _benchFlyDone == null || _benchFlyDone.Task.IsCompleted || _benchStops.Count == 0 || _cam == null) return;
        if (Input.IsKeyPressed(Key.Escape)) { _benchCancel = true; BenchSay("Benchmark cancelled."); _benchFlyDone.TrySetResult(false); return; }
        var s = _benchStops[_benchIdx];
        _benchFrames++; _benchTime += delta; _benchGlobWinFrames++; _benchGlobWinT += delta;
        if (_benchGlobWinT >= 0.5) { double f = _benchGlobWinFrames / _benchGlobWinT; _benchMin = Math.Min(_benchMin, f); _benchMax = Math.Max(_benchMax, f); _benchGlobWinT = 0; _benchGlobWinFrames = 0; }
        _benchT += delta;
        if (_benchPhase == 0)
        {
            double u = Math.Clamp(_benchT / _benchLegDur, 0, 1), e = u * u * (3 - 2 * u);
            var p = _benchFrom.Lerp(_benchTo, (float)e);
            float lift = Math.Min(150f, _benchFrom.DistanceTo(_benchTo) * 0.12f) * Mathf.Sin((float)(Math.PI * u));
            p.Y = Math.Max(p.Y + lift, Math.Max(SampleTerrain(p.X, p.Z), 0f) + 25f);
            _cam.GlobalPosition = p;
            BenchLookAt(p, s.Pos);
            if (u >= 1) { _benchPhase = 1; _benchT = 0; _benchWinT = 0; _benchWinFrames = 0; }
        }
        else
        {
            _benchOrbit += (float)(delta * 0.18);
            var p = BenchViewPoint(s, _benchOrbit);
            _cam.GlobalPosition = p;
            BenchLookAt(p, s.Pos);
            s.Frames++; s.Time += delta; _benchWinFrames++; _benchWinT += delta;
            if (_benchWinT >= 0.5) { double f = _benchWinFrames / _benchWinT; s.Min = Math.Min(s.Min, f); s.Max = Math.Max(s.Max, f); _benchWinT = 0; _benchWinFrames = 0; }
            if (_benchT >= _benchHoverSec)
            {
                if (s.Min == double.MaxValue) s.Min = s.Max = s.Avg;
                if (++_benchIdx >= _benchStops.Count) { _benchFlyDone.TrySetResult(true); return; }
                _benchFrom = p;
                BenchBeginLeg();
                s = _benchStops[_benchIdx];
            }
        }
        if (_benchOverlay != null)
            _benchOverlay.Text = $"BENCHMARK   island {s.Island + 1}/{_benchIslands}   monument {_benchIdx + 1}/{_benchStops.Count}: {s.Name}   {(_benchPhase == 0 ? "flying" : "measuring")}   FPS {Engine.GetFramesPerSecond():F0}      (Esc cancels)";
    }

    void BenchShowOverlay(bool on)
    {
        if (on && _benchOverlay == null && _uiLayer != null)
        {
            _benchOverlay = new Label { Name = "BenchOverlay", MouseFilter = Control.MouseFilterEnum.Ignore, Position = new Vector2(12, 100) };
            _benchOverlay.AddThemeFontSizeOverride("font_size", 18);
            _benchOverlay.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.4f));
            _benchOverlay.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0));
            _benchOverlay.AddThemeConstantOverride("outline_size", 6);
            _uiLayer.AddChild(_benchOverlay);
        }
        if (_benchOverlay != null) { _benchOverlay.Visible = on; if (on) _benchOverlay.Text = _benchStatus; }
        CancelButtonsCancel(on);   // CancelButtons.cs
    }

    // ---------------------------------------------------------------- results
    double BenchScore() => _benchStops.Count == 0 ? 0 : _benchStops.Average(s => s.Avg) * 10;
    double BenchAvg => _benchTime > 0 ? _benchFrames / _benchTime : 0;
    double BenchMinFps => _benchMin == double.MaxValue ? 0 : _benchMin;

    string BenchReport(string islandNote)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"RustBuild benchmark {DateTime.Now:yyyy-MM-dd HH:mm}  -  score {BenchScore():F0}");
        sb.AppendLine($"GPU: {_gfxDetected} ({RenderingServer.GetCurrentRenderingDriverName()}), CPU threads: {System.Environment.ProcessorCount}, loading threads: {PerfThreads()}");
        sb.AppendLine($"Map: NZMap.png, {BenchSize} m, seed {BenchSeed}, {islandNote}, {instances.Count} prefabs, {_benchStops.Count} monuments on {_benchIslands} island(s)");
        sb.AppendLine($"Generation {_benchGenSec:F1} s, loading {_benchLoadSec:F1} s");
        sb.AppendLine($"FPS over the fly-through: average {BenchAvg:F1}, min {BenchMinFps:F1}, max {_benchMax:F1}");
        sb.AppendLine($"Settings key: {_benchKey}");
        foreach (var s in _benchStops) sb.AppendLine($"  island {s.Island + 1}  {s.Name,-34} avg {s.Avg,6:F1}  min {s.Min,6:F1}  max {s.Max,6:F1}");
        string txt = sb.ToString();
        try { Directory.CreateDirectory(BenchDir); File.AppendAllText(Path.Combine(BenchDir, "results.txt"), txt + System.Environment.NewLine); } catch { }
        GD.Print("[bench] " + txt);
        return txt;
    }

    PanelContainer _benchPanel;
    void BenchShowResults()
    {
        FreeFloating(_benchPanel);   // WindowNames.cs
        _benchPanel = new PanelContainer { Name = "BenchmarkResults", Position = new Vector2(420, 90) };
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 4);
        _benchPanel.AddChild(vb);
        MakeFloating(_benchPanel, "Benchmark results", 580, 0);
        var head = new Label { Text = $"Score {BenchScore():F0}   ·   FPS avg {BenchAvg:F1}   min {BenchMinFps:F1}   max {_benchMax:F1}" };
        head.AddThemeFontSizeOverride("font_size", 18);
        head.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        vb.AddChild(head);
        vb.AddChild(new Label { Text = $"Generation {_benchGenSec:F1} s · loading {_benchLoadSec:F1} s · {_benchStops.Count} monuments on {_benchIslands} island(s)\nGPU: {_gfxDetected} · {System.Environment.ProcessorCount} CPU threads" });
        var grid = new GridContainer { Columns = 5 };
        grid.AddThemeConstantOverride("h_separation", 14);
        foreach (var t in new[] { "Island", "Monument", "Avg FPS", "Min", "Max" }) grid.AddChild(new Label { Text = t, Modulate = new Color(0.6f, 0.8f, 1f) });
        foreach (var s in _benchStops)
        {
            grid.AddChild(new Label { Text = (s.Island + 1).ToString() });
            grid.AddChild(new Label { Text = s.Name });
            grid.AddChild(new Label { Text = s.Avg.ToString("F1") });
            grid.AddChild(new Label { Text = s.Min.ToString("F1") });
            grid.AddChild(new Label { Text = s.Max.ToString("F1") });
        }
        var sc = new ScrollContainer { CustomMinimumSize = new Vector2(560, Math.Min(360, 26 * (_benchStops.Count + 1) + 8)), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        sc.AddChild(grid);
        vb.AddChild(sc);
        vb.AddChild(new Label { Text = "Settings key (paste it in Preferences > Graphics > Benchmark on another PC to compare with the same settings):" });
        var hb = new HBoxContainer();
        var key = new LineEdit { Text = _benchKey, Editable = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SelectAllOnFocus = true };
        var copy = new Button { Text = "Copy", FocusMode = Control.FocusModeEnum.None };
        copy.Pressed += () => DisplayServer.ClipboardSet(_benchKey);
        hb.AddChild(key); hb.AddChild(copy);
        vb.AddChild(hb);
        vb.AddChild(new Label { Text = $"Saved to {Path.Combine(BenchDir, "results.txt")}", Modulate = new Color(1, 1, 1, 0.6f) });
        _benchPanel.Visible = true;
        _benchPanel.MoveToFront();
    }

    // Graphics tab rows (from PerfGraphicsRows).
    void BenchGraphicsRows(Action<string> head, Action<string, Control, string> row)
    {
        head("Benchmark");
        var run = new Button { Text = "Run benchmark…", FocusMode = Control.FocusModeEnum.None };
        run.Pressed += BenchStartMenu;
        row("Benchmark", run, "Generates the NZ benchmark map (4 islands), times generation and loading, then flies to every monument and measures FPS.");
        var hb = new HBoxContainer();
        var key = new LineEdit { PlaceholderText = "RB1-…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SelectAllOnFocus = true };
        var apply = new Button { Text = "Load", FocusMode = Control.FocusModeEnum.None, TooltipText = "Load the graphics settings encoded in the key." };
        var copy = new Button { Text = "Copy mine", FocusMode = Control.FocusModeEnum.None, TooltipText = "Copy the key of the current settings." };
        var note = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(280, 0), Modulate = new Color(1, 1, 1, 0.75f) };
        apply.Pressed += () => { string e = BenchParseKey(key.Text, Gs); if (e == null) GfxChanged(false); note.Text = e ?? "Settings loaded: press Apply to use them (texture settings change with the next map load)."; };
        copy.Pressed += () => { key.Text = BenchSettingsKey(); DisplayServer.ClipboardSet(key.Text); note.Text = "Copied."; };
        hb.AddChild(key); hb.AddChild(apply); hb.AddChild(copy);
        row("Settings key", hb, "A key encodes the graphics settings; paste one from another machine to benchmark with the same settings.");
        row(" ", note, null);
    }


}
