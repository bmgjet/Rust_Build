using Godot;
using System.Threading;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// File ▸ Import Heightmap (PNG): settings window with a live preview of the terrain it will create.
//   "Island" — bmgjet's MapGenny heightmap import (server/mapgenny.cs ConvertPNG2HeightMap): the
//     black-and-white image is scaled between a min and max height, the coastline is softened, the sea floor is
//     cut down in rings away from the shore (ocean cuts) down to an offshore depth and sea bed, and the map is
//     smoothed (with extra beach smoothing passes), optionally the map edge is faded into the sea bed.
//   "Raw" — the previous direct import (packed 16-bit RGB export is byte-exact; grayscale spans −500…+500 m).
// The preview is the full-resolution result (2-D hypsometric + hillshade image), optionally pushed into the
// 3-D terrain while the window is open; Import commits it as one undo step, Cancel restores the terrain.
public partial class Main
{
    sealed class HmSettings
    {
        public int Mode;                      // 0 island (mapgenny), 1 raw, 2 as is (HeightMapImportChecks.cs)
        public float MinH = -2f, MaxH = 200f; // metres (mapgenny height.min 498 / height.max 700)
        public int Smooth = 20, Cuts = 40;    // height.smooth / height.cuts
        public float Offshore = -30f, SeaBed = -35f, Water = 0f;   // height.offshore 470 / height.floor 465 / height.water 500
        public bool CoastBlur = true; public int CoastThreshold = 15, CoastRadius = 4;
        public int EdgePixels = 0;            // height.edge / height.pixels (0 = off), faded to the sea bed
        public bool Invert, FlipV, Normalize;
        public int Levels;                    // As is: the file's own levels (65535 / 32766 / 255, 0 = float), set by HmiSrcFor
        public HmSettings Clone() => (HmSettings)MemberwiseClone();
    }

    PanelContainer _hmiWin;   // floating tool window (an embedded Window kept the 3-D view from getting the mouse)
    TextureRect _hmiPreview;
    Label _hmiInfo, _hmiFile;
    CheckBox _hmiLive, _hmiAutoTex;
    readonly HmSettings _hmi = new();
    string _hmiPath;
    float[] _hmiSrc; int _hmiSrcW, _hmiSrcH; bool _hmiSrcPacked;
    short[] _hmiOrig, _hmiResult; int _hmiResultRes;
    int _hmiGen; bool _hmiRunning, _hmiDirty, _hmiLiveApplied;
    double _hmiDirtyAt;
    readonly System.Collections.Generic.List<Control> _hmiIslandOnly = new();

    // File dialog hook (Main.OpenImportHeightmapDialog)
    public void OpenHeightmapImportWindow(string path)
    {
        if (_heightRaw == null || _heightRes < 2) { GD.Print("[heightmap] no terrain to import into"); return; }
        string err = HmiLoadSource(path);
        if (err != null) { GD.Print("[heightmap] " + err); if (_status != null) _status.Text = err; return; }
        if (_hmiWin == null) HmiBuildWindow();
        if (_hmiWin.Visible) HmiRestoreLive();   // re-opened while open: start again from the terrain without the preview
        _hmiOrig = (short[])_heightRaw.Clone(); _hmiLiveApplied = false; _hmiResult = null; _hmClearOnce = null;
        _hmi.Mode = _hmiSrcPacked ? 1 : 0;
        HmiSyncUi();
        _hmiFile.Text = $"{System.IO.Path.GetFileName(path)}  ({_hmiSrcW}×{_hmiSrcH}, {_hmiSrcKind}) → {_heightRes}×{_heightRes}";
        if (!_hmiWin.Visible) { var vs = GetViewport().GetVisibleRect().Size; _hmiWin.Position = ((vs - _hmiWin.Size) * 0.5f).Max(Vector2.Zero).Round(); }
        _hmiWin.Visible = true; _hmiWin.MoveToFront();
        HmiMarkDirty(0);
    }

    string HmiLoadSource(string path)
    {
        var src = HmLoadSource(path, out int w, out int h, out string kind);   // HeightmapPng.cs: 16-bit PNGs, 8-bit de-quantized
        if (src == null) return "failed to load " + path;
        _hmiPath = path; _hmiSrc = src; _hmiSrcExact = _hmExactSrc ?? src; _hmiSrcLevels = HeightMapImportChecksLevels(kind); _hmiTopoRgb = _hmTopoRgb; _hmiTopoDirty = false; _hmiSrcW = w; _hmiSrcH = h; _hmiSrcPacked = kind == "packed 16-bit"; _hmiSrcColour = kind.Contains("colour"); _hmiSrcKind = kind;
        return null;
    }
    string _hmiSrcKind;
    bool _hmiSrcColour;

    // MapGenny EnsureBlackAndWhite → ScaleImage(204): a coloured elevation picture (pink peaks … cyan sea) is mapped
    // onto its 8-colour scale in CIE Lab (nearest point on the polyline), then stretched to 0…204 grey.
    static readonly uint[] HmiScale = { 0xEAC7C8, 0xEC867E, 0xE6B879, 0xEBDE7D, 0x99EA7F, 0x79EBA8, 0x79E9E9, 0x79CFEC };
    static (double l, double a, double b) HmiLab(int red, int green, int blue)
    {
        static double Lin(double c) => c > 0.04045 ? System.Math.Pow((c + 0.055) / 1.055, 2.4) : c / 12.92;
        double r = Lin(red / 255.0), g = Lin(green / 255.0), b = Lin(blue / 255.0);
        double x = (r * 0.4124 + g * 0.3576 + b * 0.1805) * 1.052111060, y = r * 0.2126 + g * 0.7152 + b * 0.0722, z = (r * 0.0193 + g * 0.1192 + b * 0.9505) * 0.918417016;
        static double F(double v) => v > 0.008856 ? System.Math.Cbrt(v) : 7.787 * v + 0.1379310345;
        double fx = F(x), fy = F(y), fz = F(z);
        return (116.0 * fy - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz));
    }
    static float[] HmiColourToGray(byte[] d, int n)
    {
        var lab = new (double l, double a, double b)[HmiScale.Length];
        for (int i = 0; i < lab.Length; i++) lab[i] = HmiLab((int)(HmiScale[i] >> 16) & 255, (int)(HmiScale[i] >> 8) & 255, (int)HmiScale[i] & 255);
        var gray = new float[n];
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<int, float>();
        Parallel.For(0, n, p =>
        {
            int o = p * 3, key = (d[o] << 16) | (d[o + 1] << 8) | d[o + 2];
            if (cache.TryGetValue(key, out float gv)) { gray[p] = gv; return; }
            var (l0, a0, b0) = HmiLab(d[o], d[o + 1], d[o + 2]);
            double best = double.MaxValue, pos = 0;
            for (int i = 0; i < lab.Length - 1; i++)
            {
                var c1 = lab[i]; var c2 = lab[i + 1];
                double abL = c2.l - c1.l, abA = c2.a - c1.a, abB = c2.b - c1.b;
                double ab2 = abL * abL + abA * abA + abB * abB;
                double t = ab2 == 0 ? 0 : System.Math.Clamp(((l0 - c1.l) * abL + (a0 - c1.a) * abA + (b0 - c1.b) * abB) / ab2, 0, 1);
                double dl = l0 - (c1.l + abL * t), da = a0 - (c1.a + abA * t), db = b0 - (c1.b + abB * t);
                double dist = dl * dl + da * da + db * db;
                if (dist < best) { best = dist; pos = i + t; }
            }
            gv = (float)System.Math.Round(255.0 * (1.0 - pos / (lab.Length - 1)));
            cache[key] = gv; gray[p] = gv;
        });
        float lo = float.MaxValue, hi = float.MinValue;
        foreach (float v in gray) { lo = System.Math.Min(lo, v); hi = System.Math.Max(hi, v); }
        for (int p = 0; p < n; p++) gray[p] = hi > lo ? System.Math.Clamp((int)((gray[p] - lo) / (hi - lo) * 204.0), 0, 255) : 0f;
        return gray;
    }

    void HmiBuildWindow()
    {
        _hmiWin = new PanelContainer { Name = "HeightmapImport", Visible = false };
        var root = new MarginContainer();
        _hmiWin.AddChild(root);
        var hb = new HBoxContainer(); hb.AddThemeConstantOverride("separation", 12);
        root.AddChild(hb);
        var left = new VBoxContainer();
        _hmiPreview = new TextureRect { CustomMinimumSize = new Vector2(400, 400), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };
        left.AddChild(_hmiPreview);
        _hmiInfo = new Label { Text = "", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
        left.AddChild(_hmiInfo);
        hb.AddChild(left);
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        right.AddThemeConstantOverride("separation", 2);
        hb.AddChild(right);
        _hmiFile = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        right.AddChild(_hmiFile);
        right.AddChild(HeightMapImportChecksHmSizeRow());   // HeightMapImportChecks.cs: map size while Load Height Map runs
        var mode = new OptionButton();
        mode.AddItem("Island"); mode.AddItem("Raw (direct)"); mode.AddItem("As is (no processing)");
        mode.ItemSelected += i => { _hmi.Mode = (int)i; HmiSyncUi(); HmiMarkDirty(0); };
        right.AddChild(Row("Mode", mode));
        right.AddChild(TopographicHeightMapsTopoSection());   // TopographicHeightMaps.cs: colour scale of topographic pictures

        SpinBox Spin(string label, double min, double max, double step, System.Func<double> get, System.Action<double> set, string suffix, string tip, bool island = true)
        {
            var sb = new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = get(), Suffix = suffix, TooltipText = tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            sb.ValueChanged += v => { if (_panelSync) return; set(v); HmiMarkDirty(0.35); };
            var row = Row(label, sb); row.TooltipText = tip;
            right.AddChild(row);
            if (island) _hmiIslandOnly.Add(row);
            _hmiSpins.Add((sb, get));
            return sb;
        }
        CheckBox Check(string label, System.Func<bool> get, System.Action<bool> set, string tip, bool island = true)
        {
            var cb = new CheckBox { Text = label, ButtonPressed = get(), TooltipText = tip, FocusMode = Control.FocusModeEnum.None };
            cb.Toggled += on => { if (_panelSync) return; set(on); HmiMarkDirty(0); };
            right.AddChild(cb);
            if (island) _hmiIslandOnly.Add(cb);
            _hmiChecks.Add((cb, get));
            return cb;
        }
        right.AddChild(Header("HEIGHTS"));
        Spin("Min height", -200, 100, 0.5, () => _hmi.MinH, v => _hmi.MinH = (float)v, " m", "Height of black pixels (498 = −2 m)");
        Spin("Max height", 1, 500, 1, () => _hmi.MaxH, v => _hmi.MaxH = (float)v, " m", "Height of white pixels above sea level (700 = 200 m). 500 m is the top: Rust's terrain is 1000 m tall with the sea in the middle (0–1000, 500 = sea level), so it cannot go higher");
        Check("Normalize levels", () => _hmi.Normalize, v => _hmi.Normalize = v, "Stretch the darkest…brightest pixel of the image to the full min…max range");
        _hmiInvert = Check("Invert", () => _hmi.Invert, v => _hmi.Invert = v, "Swap black and white", false);
        Check("Flip vertically", () => _hmi.FlipV, v => _hmi.FlipV = v, "Image top = north by default", false);
        right.AddChild(Header("OCEAN & COAST"));
        _hmiIslandOnly.Add(right.GetChild<Control>(right.GetChildCount() - 1));
        Spin("Water level", -50, 50, 0.5, () => _hmi.Water, v => _hmi.Water = (float)v, " m", "Sea level the coast cuts and beach smoothing work from (500 = 0 m)");
        Spin("Ocean cuts", 0, 120, 1, () => _hmi.Cuts, v => _hmi.Cuts = (int)v, "", "Rings of sea floor cut down away from the shore");
        Spin("Offshore depth", -200, 0, 0.5, () => _hmi.Offshore, v => _hmi.Offshore = (float)v, " m", "Depth of the open sea beyond the cuts (470 = −30 m)");
        Spin("Sea bed", -300, 0, 0.5, () => _hmi.SeaBed, v => _hmi.SeaBed = (float)v, " m", "Lowest sea floor; the map edge fades to it (465 = −35 m)");
        Check("Soften coastline", () => _hmi.CoastBlur, v => _hmi.CoastBlur = v, "Blur the dark pixels along the coast before conversion");
        Spin("Coast threshold", 0, 128, 1, () => _hmi.CoastThreshold, v => _hmi.CoastThreshold = (int)v, "", "Pixels at or below this brightness are blurred");
        Spin("Coast blur radius", 1, 16, 1, () => _hmi.CoastRadius, v => _hmi.CoastRadius = (int)v, " px", "Box blur radius of the coastline");
        Spin("Edge fade", 0, 400, 1, () => _hmi.EdgePixels, v => _hmi.EdgePixels = (int)v, " px", "Fade the outer pixels of the map into the sea bed (0 = off)");
        right.AddChild(Header("SMOOTHING"));
        _hmiIslandOnly.Add(right.GetChild<Control>(right.GetChildCount() - 1));
        Spin("Smooth passes", 0, 100, 1, () => _hmi.Smooth, v => _hmi.Smooth = (int)v, "", "Whole-map smoothing passes, with extra beach passes");
        left.AddChild(new HSeparator());   // preview options + buttons under the preview: the window stays short enough for 900-px views
        _hmiLive = new CheckBox { Text = "Preview on the 3-D terrain", ButtonPressed = true, TooltipText = "Show the result on the terrain while this window is open (Cancel restores it)" };
        _hmiLive.Toggled += on => { if (on) HmiApplyLive(); else HmiRestoreLive(); };
        left.AddChild(_hmiLive);
        _hmiAutoTex = new CheckBox { Text = "Auto-texture after import", ButtonPressed = true, TooltipText = "Repaint the splat layers from height and slope (Tools ▸ Terrain ▸ Auto-Texture Terrain)" };
        left.AddChild(_hmiAutoTex);
        left.AddChild(HeightMapImportChecksHmSetupCheck());
        left.AddChild(HmClearSection());   // HeightImportClear.cs
        var btns = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        var reset = new Button { Text = "Defaults" };
        reset.Pressed += () => { var d = new HmSettings { Mode = _hmi.Mode }; HmiCopy(d, _hmi); HmiSyncUi(); HmiMarkDirty(0); };
        var cancel = new Button { Text = "Cancel" }; cancel.Pressed += () => HmiClose(false);
        var ok = new Button { Text = "Import" }; ok.Pressed += HmiCommitUi;   // CancelButtons.cs: progress window with Cancel
        btns.AddChild(reset); btns.AddChild(cancel); btns.AddChild(ok);
        left.AddChild(btns);
        MakeFloating(_hmiWin, "Import Heightmap", 760, 0);
        _hmiWin.Visible = false;
        _hmiWin.VisibilityChanged += () => { if (!_hmiWin.Visible && _hmiOrig != null) HmiClose(false); };   // ✕ = Cancel

        HBoxContainer Row(string label, Control c)
        {
            var r = new HBoxContainer();
            r.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(140, 0) });
            c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            r.AddChild(c);
            return r;
        }
    }
    readonly System.Collections.Generic.List<(SpinBox, System.Func<double>)> _hmiSpins = new();
    readonly System.Collections.Generic.List<(CheckBox, System.Func<bool>)> _hmiChecks = new();

    static void HmiCopy(HmSettings s, HmSettings d)
    {
        d.Mode = s.Mode; d.MinH = s.MinH; d.MaxH = s.MaxH; d.Smooth = s.Smooth; d.Cuts = s.Cuts; d.Offshore = s.Offshore; d.SeaBed = s.SeaBed; d.Water = s.Water;
        d.CoastBlur = s.CoastBlur; d.CoastThreshold = s.CoastThreshold; d.CoastRadius = s.CoastRadius; d.EdgePixels = s.EdgePixels; d.Invert = s.Invert; d.FlipV = s.FlipV; d.Normalize = s.Normalize;
    }

    void HmiSyncUi()
    {
        if (_hmiWin == null) return;
        bool was = _panelSync; _panelSync = true;
        foreach (var (sb, get) in _hmiSpins) sb.Value = get();
        foreach (var (cb, get) in _hmiChecks) cb.SetPressedNoSignal(get());
        foreach (var c in _hmiIslandOnly) c.Visible = _hmi.Mode == 0;
        HeightMapImportChecksHmSyncUi();
        foreach (var n in _hmiWin.FindChildren("*", "OptionButton", true, false)) if (n is OptionButton ob && ob != _hmiTopoPreset) ob.Selected = _hmi.Mode;
        _panelSync = was;
    }

    void HmiMarkDirty(double delay) { _hmiDirty = true; _hmiDirtyAt = Time.GetTicksMsec() / 1000.0 + delay; _hmiGen++; HmiPump(); }

    // runs the conversion when settings settled; re-pumps itself with a timer (no _Process hook needed)
    async void HmiPump()
    {
        while (_hmiWin != null && _hmiWin.Visible && _hmiDirty)
        {
            double now = Time.GetTicksMsec() / 1000.0;
            if (!_hmiRunning && now >= _hmiDirtyAt) { _hmiDirty = false; await HmiCompute(); continue; }
            await ToSignal(GetTree().CreateTimer(0.05), SceneTreeTimer.SignalName.Timeout);
        }
    }

    async Task HmiCompute()
    {
        if (_hmiSrc == null) return;
        _hmiRunning = true;
        await TopographicHeightMapsTopoEnsure();   // TopographicHeightMaps.cs: colour scale changed → new source
        int gen = _hmiGen, res = _heightRes;
        var s = _hmi.Clone();
        var src = HmiSrcFor(s); int w = _hmiSrcW, h = _hmiSrcH;
        if (_hmiInfo != null) _hmiInfo.Text = "computing…";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        short[] r = null; Image prev = null; string stats = "";
        try
        {
            r = await Task.Run(() => HmiConvert(src, w, h, res, s, () => gen != _hmiGen));
            if (r != null) prev = await Task.Run(() => HmiPreviewImage(r, res, out stats));
        }
        catch (System.Exception ex) { GD.PrintErr("[heightmap] " + ex); }
        finally { _hmiRunning = false; }
        if (r == null || gen != _hmiGen || _hmiWin == null || !_hmiWin.Visible) return;
        _hmiResult = r; _hmiResultRes = res;
        _hmiPreview.Texture = ImageTexture.CreateFromImage(prev);
        _hmiInfo.Text = $"{stats}   ({sw.ElapsedMilliseconds} ms){HeightMapImportChecksHmNote(s, res)}";
        if (_hmiLive.ButtonPressed) HmiApplyLive();
    }

    void HmiApplyLive()
    {
        if (_hmiResult == null || _hmiResultRes != _heightRes || _hmiOrig == null || _hmiOrig.Length != _heightRaw.Length) return;
        System.Array.Copy(_hmiResult, _heightRaw, _hmiResult.Length);
        RecomputeDecimated();
        RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1);
        _hmiLiveApplied = true;
    }
    void HmiRestoreLive()
    {
        if (!_hmiLiveApplied || _hmiOrig == null || _hmiOrig.Length != _heightRaw.Length) return;
        System.Array.Copy(_hmiOrig, _heightRaw, _hmiOrig.Length);
        RecomputeDecimated();
        RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1);
        _hmiLiveApplied = false;
    }

    void HmiClose(bool commit)
    {
        _hmiGen++;
        if (commit && _hmiResult == null && _hmiSrc != null) _hmiResult = HmiConvert(HmiSrcFor(_hmi), _hmiSrcW, _hmiSrcH, _heightRes, _hmi.Clone(), null);   // closed before the first preview finished
        if (commit && _hmiResult != null && _hmiOrig != null && _hmiOrig.Length == _heightRaw.Length)
        {
            System.Array.Copy(_hmiResult, _heightRaw, _hmiResult.Length);
            RecomputeDecimated();
            RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1);
            string msg = $"heightmap imported from {System.IO.Path.GetFileName(_hmiPath)} ({(_hmi.Mode == 0 ? "island" : _hmi.Mode == 1 ? "raw" : "as is")})";
            _hmiCommits++;
            var clear = _hmClearOnce ?? _hmClear; _hmClearOnce = null;
            bool autoTex = _hmiAutoTex != null && _hmiAutoTex.ButtonPressed && _splat != null;
            HmImportPush(new HeightmapOp(this, _hmiOrig, (short[])_heightRaw.Clone()), "heightmap import", clear, autoTex ? () =>
            {
                float hs = _heightSize * 0.5f;
                AutoTextureTerrain(false, 110f, 30f, -hs, hs, -hs, hs);
            } : null);   // HeightImportClear.cs: clears + auto-texture in the same undo step
            if (clear != 0) msg += " + cleared " + HmClearText(clear);
            if (autoTex) msg += " + auto-textured";
            GD.Print("[heightmap] " + msg); if (_status != null) _status.Text = msg;
        }
        else HmiRestoreLive();
        _hmiLiveApplied = false; _hmiOrig = null; _hmiResult = null;
        _hmiWin?.Hide();
    }

    // ---- conversion (worker thread; pure) ----
    static short M2S(float m) => (short)System.Math.Clamp(System.Math.Round((m + 500f) / 1000f * 32766f), 0, 32766);

    static short[] HmiConvert(float[] src, int w, int h, int res, HmSettings s, System.Func<bool> cancelled)
    {
        if (s.Mode == 2) return HmiAsIs(src, w, h, res, s.FlipV, s.Levels);   // HeightMapImportChecks.cs
        // resize to the heightmap resolution (Catmull-Rom, texel centres; HeightmapPng.cs), editor layout: row 0 = image top = north
        var g = HmResample(src, w, h, res, s.FlipV);
        if (s.Invert) for (int i = 0; i < g.Length; i++) g[i] = 255f - g[i];
        if (s.Mode == 1)
        {
            var raw = new short[res * res];
            for (int i = 0; i < raw.Length; i++) raw[i] = (short)System.Math.Clamp(System.Math.Round(g[i] / 255f * 32766f), 0, 32766);
            return raw;
        }
        if (s.Normalize)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (float v in g) { lo = System.Math.Min(lo, v); hi = System.Math.Max(hi, v); }
            if (hi > lo + 1e-3f) for (int i = 0; i < g.Length; i++) g[i] = (g[i] - lo) / (hi - lo) * 255f;
        }
        if (s.CoastBlur)   // SmoothCoastlineWithGradient: dark (sea/coast) pixels get a box blur of the original image
        {
            var o = (float[])g.Clone(); int br = System.Math.Max(1, s.CoastRadius);
            Parallel.For(0, res, y =>
            {
                for (int x = 0; x < res; x++)
                {
                    if (o[y * res + x] > s.CoastThreshold) continue;
                    float t = 0; int c = 0;
                    for (int dy = -br; dy <= br; dy++) { int ny = y + dy; if (ny < 0 || ny >= res) continue; for (int dx = -br; dx <= br; dx++) { int nx = x + dx; if (nx < 0 || nx >= res) continue; t += o[ny * res + nx]; c++; } }
                    g[y * res + x] = (float)System.Math.Floor(t / c);
                }
            });
        }
        short smin = M2S(s.MinH), smax = M2S(s.MaxH);
        short water = M2S(s.Water), offshore = M2S(s.Offshore), seaBed = M2S(s.SeaBed);
        var hm = new short[res * res];
        for (int i = 0; i < hm.Length; i++) hm[i] = (short)System.Math.Clamp(g[i] / 254f * (smax - smin) + smin, 0, 32766);
        var tmp = new short[hm.Length];
        bool Stop() => cancelled != null && cancelled();
        for (int i = 1; i <= s.Cuts; i++)
        {
            if (Stop()) return null;
            HmiDeepOcean(hm, tmp, res, i + i, (short)System.Math.Min(smin - i * (i - 15) / 3, smin - 2 * i), water, offshore);
            HmiSmooth(hm, tmp, res, water + 16);
        }
        HmiDeepOcean(hm, tmp, res, s.Cuts + 2, offshore, water, seaBed);
        HmiSmooth(hm, tmp, res, water + 16);
        for (int loops = 0; loops < s.Smooth; loops++)
        {
            if (Stop()) return null;
            HmiSmooth(hm, tmp, res, 0);
            if ((loops & 1) == 1)   // MapGenny: extra beach passes every other loop
                foreach (int band in new[] { 40, 20, 10 })
                    for (int k = 0; k <= 4; k++) HmiSmooth(hm, tmp, res, water + band);
        }
        if (s.EdgePixels > 0) HmiCutEdges(hm, res, s.EdgePixels, seaBed);
        return hm;
    }

    // DeepOcean_Burst: a texel between seaBed and trimDepth whose 8 neighbours `radius` away are all below
    // trimDepth (i.e. far enough from land) is set to depth. Linear-index neighbours as in MapGenny.
    static void HmiDeepOcean(short[] h, short[] dst, int res, int radius, short depth, int trimDepth, int seaBed)
    {
        int len = h.Length, max = len - 1, hr = res * radius;
        Parallel.For(0, res, row =>
        {
            for (int x = 0; x < res; x++)
            {
                int i = row * res + x;
                short c = h[i];
                if (i < res * 4 || i >= len - res * 4 || c <= seaBed || c > trimDepth) { dst[i] = c; continue; }
                bool all = h[System.Math.Max(i - radius, 0)] < trimDepth && h[System.Math.Min(i + radius, max)] < trimDepth
                    && h[System.Math.Max(i - hr, 0)] < trimDepth && h[System.Math.Min(i + hr, max)] < trimDepth
                    && h[System.Math.Max(i - (hr + 1), 0)] < trimDepth && h[System.Math.Max(i - (hr - 1), 0)] < trimDepth
                    && h[System.Math.Min(i + hr + 1, max)] < trimDepth && h[System.Math.Min(i + hr - 1, max)] < trimDepth;
                dst[i] = all ? depth : c;
            }
        });
        System.Array.Copy(dst, h, len);
    }

    // SmoothMap: 8-neighbour average; with trimDepth only texels between the sea floor and trimDepth (coast band),
    // without it everything except a 10-texel border. (Jacobi instead of MapGenny's in-place sweep, so it can run in parallel.)
    static void HmiSmooth(short[] h, short[] dst, int res, int trimDepth)
    {
        int len = h.Length, max = len - 1;
        short mn = short.MaxValue; foreach (short v in h) if (v < mn) mn = v;
        short seaFloor = (short)(mn + 5);
        int off = res - 10;
        Parallel.For(0, res, y =>
        {
            for (int x = 0; x < res; x++)
            {
                int i = y * res + x; short c = h[i];
                if (trimDepth != 0) { if (c < seaFloor || c >= trimDepth) { dst[i] = c; continue; } }
                else if (y >= off || x >= off || y <= 10 || x <= 10) { dst[i] = c; continue; }
                if (c < seaFloor) { dst[i] = seaFloor; continue; }
                int sum = h[System.Math.Max(i - 1, 0)] + h[System.Math.Min(i + 1, max)] + h[System.Math.Max(i - res, 0)] + h[System.Math.Min(i + res, max)]
                        + h[System.Math.Max(i - res - 1, 0)] + h[System.Math.Max(i - res + 1, 0)] + h[System.Math.Min(i + res + 1, max)] + h[System.Math.Min(i + res - 1, max)];
                dst[i] = (short)(sum / 8);
            }
        });
        System.Array.Copy(dst, h, len);
    }

    static void HmiCutEdges(short[] h, int res, int pixels, short depth)
    {
        for (int y = 0; y < res; y++)
            for (int x = 0; x < res; x++)
            {
                int dX = System.Math.Min(x, res - 1 - x), dY = System.Math.Min(y, res - 1 - y);
                float d;
                if (dX < pixels && dY < pixels) { float a = pixels - dX, b = pixels - dY; d = System.Math.Max(0f, pixels - Mathf.Sqrt(a * a + b * b)); }
                else d = System.Math.Min(dX, dY);
                if (d >= pixels) continue;
                float t = Mathf.Clamp(d / pixels, 0f, 1f);
                t = t * t * t * (t * (t * 6f - 15f) + 10f);
                int i = y * res + x;
                h[i] = (short)System.Math.Round(depth + (h[i] - depth) * t);
            }
    }

    // hypsometric colour (minimap ramp) × hillshade, ≤ 512 px; stats line
    Image HmiPreviewImage(short[] hm, int res, out string stats)
    {
        int n = System.Math.Min(512, res);
        var px = new byte[n * n * 3];
        float mps = (float)_heightSize / (res - 1);
        float Y(int r, int c) => YOff + hm[System.Math.Clamp(r, 0, res - 1) * res + System.Math.Clamp(c, 0, res - 1)] / 32766f * MaxH;
        var light = new Vector3(-1f, 1.6f, -1f).Normalized();
        Parallel.For(0, n, a =>
        {
            int r = (int)((a + 0.5f) / n * res);
            for (int b = 0; b < n; b++)
            {
                int c = (int)((b + 0.5f) / n * res);
                float y = Y(r, c);
                float dx = (Y(r, c + 1) - Y(r, c - 1)) / (2f * mps), dz = (Y(r + 1, c) - Y(r - 1, c)) / (2f * mps);
                float sh = Mathf.Clamp(new Vector3(-dx, 1f, -dz).Normalized().Dot(light) * 1.1f, 0.45f, 1.15f);
                var col = MinimapColor(y);
                if (y >= 0f) col = new Color(col.R * sh, col.G * sh, col.B * sh);
                int o = (a * n + b) * 3;
                px[o] = (byte)Mathf.Clamp(col.R * 255f, 0, 255); px[o + 1] = (byte)Mathf.Clamp(col.G * 255f, 0, 255); px[o + 2] = (byte)Mathf.Clamp(col.B * 255f, 0, 255);
            }
        });
        int land = 0; float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < hm.Length; i++) { float y = YOff + hm[i] / 32766f * MaxH; if (y > 0f) land++; lo = System.Math.Min(lo, y); hi = System.Math.Max(hi, y); }
        stats = $"land {100.0 * land / hm.Length:F1} %, height {lo:F1} … {hi:F1} m";
        return Image.CreateFromData(n, n, false, Image.Format.Rgb8, px);
    }


    static float[] LoadFloatGray(string path, out int w, out int h)
    {
        var img = Image.LoadFromFile(path); img.Convert(Image.Format.Rgb8);
        w = img.GetWidth(); h = img.GetHeight(); var d = img.GetData();
        var f = new float[w * h];
        for (int p = 0; p < w * h; p++) f[p] = (d[p * 3] + d[p * 3 + 1] + d[p * 3 + 2]) / 3f;
        return f;
    }

    // eval: drive the real window with a file (preview + live terrain); poll HmiState, then HmiFinish(true/false)
    public string HmiState() => _hmiWin == null ? "closed" : $"visible={_hmiWin.Visible} running={_hmiRunning} dirty={_hmiDirty} result={(_hmiResult != null)} live={_hmiLiveApplied} info={_hmiInfo?.Text}";
    public string HmiFinish(bool commit) { HmiClose(commit); return "ok"; }
    public string HmiSet(string key, float v)
    {
        switch (key)
        {
            case "min": _hmi.MinH = v; break; case "max": _hmi.MaxH = v; break; case "smooth": _hmi.Smooth = (int)v; break; case "cuts": _hmi.Cuts = (int)v; break;
            case "offshore": _hmi.Offshore = v; break; case "seabed": _hmi.SeaBed = v; break; case "edge": _hmi.EdgePixels = (int)v; break; case "mode": _hmi.Mode = (int)v; break;
            case "water": _hmi.Water = v; break; case "coast": _hmi.CoastBlur = v != 0; break; case "normalize": _hmi.Normalize = v != 0; break;
            default: return "unknown key";
        }
        HmiSyncUi(); HmiMarkDirty(0); return "ok";
    }
}
