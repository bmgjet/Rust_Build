using Godot;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// fix36: topographic (colour) height maps. A colour picture's pixels are placed on a colour scale (high → low) in CIE Lab:
// each pixel is projected onto every segment between neighbouring scale colours (t clamped 0…1), the nearest segment wins,
// position = i + t, height = 1 − position / (count − 1). Heights stay floats (16-bit precision and better), × Scale %, optional
// stretch to the full range and coast smoothing (box blur of pixels at or below a threshold). The Import Heightmap window
// shows a TOPOGRAPHIC COLOURS section for colour files: presets, editable scale (add / remove / reorder), live preview.
// Runs in parallel on a worker with progress; scale Lab cached per run, pixel colours cached.
public partial class Main
{
    sealed class TopoCfg
    {
        public List<Color> Scale = new();
        public float Pct = 100f; public bool Stretch, Coast; public int Thr = 15, Rad = 4;
        public TopoCfg Clone() { var c = (TopoCfg)MemberwiseClone(); c.Scale = new List<Color>(Scale); return c; }
    }
    static readonly (string name, uint[] cols)[] TopoPresets =
    {
        ("Default (pink peaks … blue sea)", new uint[] { 0xEAC7C8, 0xEC867E, 0xE6B879, 0xEBDE7D, 0x99EA7F, 0x79EBA8, 0x79E9E9, 0x79CFEC }),
        ("Atlas (white peaks … green … blue sea)", new uint[] { 0xFFFFFF, 0xA08C78, 0x8C6438, 0xC8B464, 0xE6DC96, 0x8CC878, 0x3C9650, 0xA8D8F0, 0x5A96D2, 0x1E4B96 }),
        ("Rainbow (red high … violet low)", new uint[] { 0xFF0000, 0xFF8000, 0xFFFF00, 0x00FF00, 0x00FFFF, 0x0000FF, 0x8000FF }),
        ("Terrain (white … brown … green)", new uint[] { 0xFFFFFF, 0x8C6E50, 0xC8AA6E, 0xE6E68C, 0x64B464, 0x328C50 }),
    };
    static List<Color> TopoColours(uint[] c) { var l = new List<Color>(); foreach (var u in c) l.Add(Color.Color8((byte)(u >> 16), (byte)(u >> 8), (byte)u)); return l; }

    readonly TopoCfg _hmTopo = new() { Scale = TopoColours(TopoPresets[0].cols) };
    byte[] _hmTopoRgb;            // set by HmLoadSource for colour pictures (RGB24)
    static byte[] _topographicHeightMapsRgb;    // HmReadPng16's colour pixels (8-bit) for HmLoadSource
    byte[] _hmiTopoRgb; bool _hmiTopoDirty;
    Control _hmiTopoBox; VBoxContainer _hmiTopoList; OptionButton _hmiTopoPreset; Label _hmiTopoInfo;

    static (double l, double a, double b) TopoLab(Color c) => HmiLab((int)Math.Round(c.R * 255), (int)Math.Round(c.G * 255), (int)Math.Round(c.B * 255));   // HeightmapImport.cs (D65, gamma 2.4)

    // RGB24 → heights 0…255 (float). progress: rows done (may be null).
    static float[] HmiTopoGray(byte[] d, int n, TopoCfg cfg, int[] progress, int w = 0)
    {
        var scale = cfg.Scale.Count >= 2 ? cfg.Scale : TopoColours(TopoPresets[0].cols);
        int cnt = scale.Count;
        var lab = new (double l, double a, double b)[cnt];
        for (int i = 0; i < cnt; i++) lab[i] = TopoLab(scale[i]);
        var gray = new float[n];
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<int, float>();
        int chunk = 4096, chunks = (n + chunk - 1) / chunk;
        float k = Math.Clamp(cfg.Pct, 1f, 100f) / 100f * 255f;
        Parallel.For(0, chunks, ci =>
        {
            int end = Math.Min(n, (ci + 1) * chunk);
            for (int p = ci * chunk; p < end; p++)
            {
                int o = p * 3, key = (d[o] << 16) | (d[o + 1] << 8) | d[o + 2];
                if (!cache.TryGetValue(key, out float gv))
                {
                    var (l0, a0, b0) = HmiLab(d[o], d[o + 1], d[o + 2]);
                    double best = double.MaxValue, pos = 0;
                    for (int i = 0; i < cnt - 1; i++)
                    {
                        var c1 = lab[i]; var c2 = lab[i + 1];
                        double abL = c2.l - c1.l, abA = c2.a - c1.a, abB = c2.b - c1.b, ab2 = abL * abL + abA * abA + abB * abB;
                        double t = ab2 == 0 ? 0 : Math.Clamp(((l0 - c1.l) * abL + (a0 - c1.a) * abA + (b0 - c1.b) * abB) / ab2, 0, 1);
                        double dl = l0 - (c1.l + abL * t), da = a0 - (c1.a + abA * t), db = b0 - (c1.b + abB * t), dist = dl * dl + da * da + db * db;
                        if (dist < best) { best = dist; pos = i + t; }
                    }
                    gv = (float)(1.0 - pos / (cnt - 1));
                    cache.TryAdd(key, gv);
                }
                gray[p] = gv;
            }
            if (progress != null) Interlocked.Increment(ref progress[0]);
        });
        if (cfg.Stretch)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (float v in gray) { lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
            if (hi > lo + 1e-6f) for (int p = 0; p < n; p++) gray[p] = (gray[p] - lo) / (hi - lo);
        }
        for (int p = 0; p < n; p++) gray[p] *= k;
        if (cfg.Coast && w > 0 && n % w == 0)   // smooth the coastline: box blur of the pixels at or below the threshold
        {
            int h = n / w, r = Math.Max(1, cfg.Rad); var o = (float[])gray.Clone(); float thr = cfg.Thr;
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    if (o[y * w + x] > thr) continue;
                    double t = 0; int c = 0;
                    for (int dy = -r; dy <= r; dy++) { int ny = y + dy; if (ny < 0 || ny >= h) continue; for (int dx = -r; dx <= r; dx++) { int nx = x + dx; if (nx < 0 || nx >= w) continue; t += o[ny * w + nx]; c++; } }
                    gray[y * w + x] = (float)(t / c);
                }
            });
        }
        if (progress != null) progress[1] = 1;
        return gray;
    }

    // window: recompute the source after a colour-scale change (worker + progress in the info line)
    async Task TopographicHeightMapsTopoEnsure()
    {
        if (!_hmiTopoDirty || _hmiTopoRgb == null) return;
        _hmiTopoDirty = false;
        var rgb = _hmiTopoRgb; int n = _hmiSrcW * _hmiSrcH, w = _hmiSrcW; var cfg = _hmTopo.Clone();
        var prog = new int[2]; int chunks = (n + 4095) / 4096;
        var task = Task.Run(() => HmiTopoGray(rgb, n, cfg, prog, w));
        while (!task.IsCompleted)
        {
            if (_hmiInfo != null) _hmiInfo.Text = $"converting colours… {100 * prog[0] / Math.Max(1, chunks)} %";
            await ToSignal(GetTree().CreateTimer(0.1), SceneTreeTimer.SignalName.Timeout);
        }
        if (rgb != _hmiTopoRgb) return;   // another file meanwhile
        _hmiSrc = _hmiSrcExact = task.Result;
        TopographicHeightMapsTopoStats();
    }
    void TopographicHeightMapsTopoSync()
    {
        if (!_hmiTopoDirty || _hmiTopoRgb == null) return;
        _hmiTopoDirty = false;
        _hmiSrc = _hmiSrcExact = HmiTopoGray(_hmiTopoRgb, _hmiSrcW * _hmiSrcH, _hmTopo.Clone(), null, _hmiSrcW);
    }
    void TopographicHeightMapsTopoStats()
    {
        if (_hmiTopoInfo == null || _hmiSrc == null) return;
        float lo = float.MaxValue, hi = float.MinValue; foreach (var v in _hmiSrc) { lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
        _hmiTopoInfo.Text = $"Heights from colours: {lo / 2.55f:0.#} … {hi / 2.55f:0.#} % of the range";
    }
    void TopographicHeightMapsTopoChanged(bool rebuildList = false)
    {
        _hmiTopoDirty = true;
        if (rebuildList) TopographicHeightMapsTopoRows();
        HmiMarkDirty(0.3);
    }

    Control TopographicHeightMapsTopoSection()
    {
        var box = new VBoxContainer { Visible = false };
        box.AddThemeConstantOverride("separation", 2);
        var hdr = new Label { Text = "TOPOGRAPHIC COLOURS" }; hdr.AddThemeColorOverride("font_color", new Color(0.6f, 0.75f, 1f)); hdr.AddThemeFontSizeOverride("font_size", 12);
        box.AddChild(hdr);
        box.AddChild(new Label { Text = "Each pixel's colour becomes a height along this scale (top = highest).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Modulate = new Color(1, 1, 1, 0.65f) });
        HBoxContainer Row(string label, Control c, string tip)
        {
            var r = new HBoxContainer { TooltipText = tip };
            r.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(140, 0), TooltipText = tip });
            c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; r.AddChild(c); box.AddChild(r); return r;
        }
        _hmiTopoPreset = new OptionButton { TooltipText = "Colour scales of common topographic maps" };
        foreach (var p in TopoPresets) _hmiTopoPreset.AddItem(p.name);
        _hmiTopoPreset.AddItem("Custom");
        _hmiTopoPreset.ItemSelected += i => { if (i < TopoPresets.Length) { _hmTopo.Scale = TopoColours(TopoPresets[i].cols); TopographicHeightMapsTopoChanged(true); } };
        Row("Colour scale", _hmiTopoPreset, _hmiTopoPreset.TooltipText);
        _hmiTopoList = new VBoxContainer(); _hmiTopoList.AddThemeConstantOverride("separation", 1);
        box.AddChild(_hmiTopoList);
        var add = new Button { Text = "+ Add colour", TooltipText = "Add a colour at the bottom (lowest); move it with ▲ ▼" };
        add.Pressed += () => { _hmTopo.Scale.Add(_hmTopo.Scale.Count > 0 ? _hmTopo.Scale[^1] : Colors.White); TopographicHeightMapsTopoChanged(true); };
        box.AddChild(add);
        var pct = new SpinBox { MinValue = 10, MaxValue = 100, Step = 1, Value = _hmTopo.Pct, Suffix = "%", TooltipText = "Contrast: the top of the scale becomes this share of the full height range (80 % is a good start)" };
        pct.ValueChanged += v => { _hmTopo.Pct = (float)v; TopographicHeightMapsTopoChanged(); };
        Row("Scale", pct, pct.TooltipText);
        var st = new CheckBox { Text = "Stretch to the full range", ButtonPressed = _hmTopo.Stretch, TooltipText = "The highest colour found becomes the top and the lowest the bottom, even when the picture doesn't use the whole scale" };
        st.Toggled += on => { _hmTopo.Stretch = on; TopographicHeightMapsTopoChanged(); };
        box.AddChild(st);
        var coast = new CheckBox { Text = "Smooth the coastline", ButtonPressed = _hmTopo.Coast, TooltipText = "Box blur of the low pixels (at or below the threshold) so the coast has no colour-band steps" };
        coast.Toggled += on => { _hmTopo.Coast = on; TopographicHeightMapsTopoChanged(); };
        box.AddChild(coast);
        var thr = new SpinBox { MinValue = 0, MaxValue = 255, Step = 1, Value = _hmTopo.Thr, TooltipText = "Pixels at or below this height (0…255) are blurred" };
        thr.ValueChanged += v => { _hmTopo.Thr = (int)v; if (_hmTopo.Coast) TopographicHeightMapsTopoChanged(); };
        Row("Coast threshold", thr, thr.TooltipText);
        var rad = new SpinBox { MinValue = 1, MaxValue = 16, Step = 1, Value = _hmTopo.Rad, Suffix = "px", TooltipText = "Box blur radius" };
        rad.ValueChanged += v => { _hmTopo.Rad = (int)v; if (_hmTopo.Coast) TopographicHeightMapsTopoChanged(); };
        Row("Smoothing radius", rad, rad.TooltipText);
        _hmiTopoInfo = new Label { Modulate = new Color(1, 1, 1, 0.65f), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        box.AddChild(_hmiTopoInfo);
        _hmiTopoBox = box;
        TopographicHeightMapsTopoRows();
        return box;
    }

    void TopographicHeightMapsTopoRows()
    {
        if (_hmiTopoList == null) return;
        foreach (var c in _hmiTopoList.GetChildren()) { _hmiTopoList.RemoveChild(c); c.QueueFree(); }
        var sc = _hmTopo.Scale;
        for (int i = 0; i < sc.Count; i++)
        {
            int k = i;
            var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 3);
            r.AddChild(new Label { Text = i == 0 ? "high" : i == sc.Count - 1 ? "low" : "", CustomMinimumSize = new Vector2(34, 0), Modulate = new Color(1, 1, 1, 0.6f) });
            var cp = new ColorPickerButton { Color = sc[i], EditAlpha = false, CustomMinimumSize = new Vector2(70, 22), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "#" + sc[i].ToHtml(false).ToUpperInvariant() };
            cp.PopupClosed += () => { if (k < _hmTopo.Scale.Count && _hmTopo.Scale[k] != cp.Color) { _hmTopo.Scale[k] = cp.Color; TopographicHeightMapsTopoCustom(); TopographicHeightMapsTopoChanged(true); } };
            r.AddChild(cp);
            Button B(string t, string tip, bool en, Action a) { var b = new Button { Text = t, TooltipText = tip, Disabled = !en, FocusMode = Control.FocusModeEnum.None }; b.Pressed += () => { a(); TopographicHeightMapsTopoCustom(); TopographicHeightMapsTopoChanged(true); }; r.AddChild(b); return b; }
            B("▲", "Move up (higher)", k > 0, () => (_hmTopo.Scale[k - 1], _hmTopo.Scale[k]) = (_hmTopo.Scale[k], _hmTopo.Scale[k - 1]));
            B("▼", "Move down (lower)", k < sc.Count - 1, () => (_hmTopo.Scale[k + 1], _hmTopo.Scale[k]) = (_hmTopo.Scale[k], _hmTopo.Scale[k + 1]));
            B("✕", "Remove (at least 2 colours stay)", sc.Count > 2, () => _hmTopo.Scale.RemoveAt(k));
            _hmiTopoList.AddChild(r);
        }
    }
    void TopographicHeightMapsTopoCustom() { if (_hmiTopoPreset != null) _hmiTopoPreset.Selected = TopoPresets.Length; }

    // ---- verifier part: synthetic topo picture with known heights → window source / import
    string TopographicHeightMapsTopoCheck(string dir, out bool ok)
    {
        int n = 256; var img = Image.CreateEmpty(n, n, false, Image.Format.Rgb8);
        var sc = TopoColours(TopoPresets[0].cols); int cnt = sc.Count;
        var truth = new float[n * n];
        for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
        {
            float hgt = Mathf.Clamp(1f - new Vector2(x - 128, y - 128).Length() / 150f, 0f, 1f);   // 1 at the centre
            float pos = (1f - hgt) * (cnt - 1); int i = Math.Min(cnt - 2, (int)pos); float t = pos - i;
            img.SetPixel(x, y, sc[i].Lerp(sc[i + 1], t)); truth[y * n + x] = hgt;
        }
        string p = System.IO.Path.Combine(dir, "topo.png"); img.SavePng(p);
        var keep = _hmTopo.Clone();
        try
        {
            _hmTopo.Scale = sc; _hmTopo.Pct = 100; _hmTopo.Stretch = false; _hmTopo.Coast = false;
            var src = HmLoadSource(p, out int w, out int h, out string kind);
            double sum = 0, worst = 0; var uniq = new HashSet<float>();
            for (int i = 0; i < truth.Length; i++) { double e = Math.Abs(src[i] / 255.0 - truth[i]); sum += e; worst = Math.Max(worst, e); uniq.Add(src[i]); }
            // custom 3-colour scale + 50 %: white high, red mid, blue low
            var img2 = Image.CreateEmpty(64, 1, false, Image.Format.Rgb8);
            var s3 = new List<Color> { Colors.White, Colors.Red, Colors.Blue };
            for (int x = 0; x < 64; x++) { float pos = x / 63f * 2f; int i = Math.Min(1, (int)pos); img2.SetPixel(x, 0, s3[i].Lerp(s3[i + 1], pos - i)); }
            string p2 = System.IO.Path.Combine(dir, "topo3.png"); img2.SavePng(p2);
            _hmTopo.Scale = s3; _hmTopo.Pct = 50;
            var s2 = HmLoadSource(p2, out _, out _, out _);
            bool c3 = Math.Abs(s2[0] - 127.5f) < 1f && s2[63] < 1f && Math.Abs(s2[31] - 64f) < 6f;
            // the window: colour section shown, preset change recomputes on the worker
            _hmTopo.Scale = sc; _hmTopo.Pct = 100;
            OpenHeightmapImportWindow(p);
            bool shown = _hmiTopoBox?.Visible == true && _hmiTopoList.GetChildCount() == cnt;
            ok = kind.Contains("colour") && sum / truth.Length < 0.01 && worst < 0.05 && uniq.Count > 256 && c3 && shown;
            return $"topo kind='{kind}' mean={sum / truth.Length:F4} worst={worst:F4} levels={uniq.Count} custom3={c3} ({s2[0]:F1}/{s2[31]:F1}/{s2[63]:F1}) section={shown}";
        }
        finally { _hmTopo.Scale = keep.Scale; _hmTopo.Pct = keep.Pct; _hmTopo.Stretch = keep.Stretch; _hmTopo.Coast = keep.Coast; }
    }
}
