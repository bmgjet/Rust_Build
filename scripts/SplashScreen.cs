using Godot;
using System;

namespace RustBuild;

// Animated start splash: picks up exactly where Godot's static boot splash (project boot_splash/image =
// splash.png, keep aspect, same bg colour) leaves off, so the hand-over is invisible. Then the logo slowly pushes in, a
// light sweep crosses it, embers rise, "Rust Build" flies in letter by letter over it with a spark burst, and the whole
// layer fades out to the loading / client-folder screen underneath. ~3 s; any key or mouse button skips to the fade.
// Driven by elapsed time in _Process (no tweens) so a skip or a frame hitch never leaves it half-way.
public partial class SplashScreen : CanvasLayer
{
    public const float Length = 3.0f, FadeAt = 2.35f, SkipFade = 0.25f;
    public static readonly Color BootBg = new(0.09f, 0.1f, 0.12f, 1f);   // project.godot boot_splash/bg_color
    public bool Finished { get; private set; }
    public bool Skipped { get; private set; }
    public int Frames { get; private set; }
    public float Elapsed => _t;
    public event Action Done;
    public float FreezeAt = -1f;   // debug: hold the animation at this time (screenshots)
    // Loading-screen backdrop: the finished pose is
    // held (embers keep rising, the light sweep repeats), no fade, no input; the visuals move under BackdropHost (the
    // loading layer, MoveVisualsTo) so they show and hide with it.
    public bool Backdrop; public CanvasLayer BackdropHost;
    const float HoldAt = 2.3f, SweepEvery = 7f;

    const string Title = "Rust Build";
    Control _root;
    TextureRect _img;
    ColorRect _band;
    Label[] _letters;
    Label _sub;
    ColorRect _bar;
    CpuParticles2D _embers, _burst;
    ShaderMaterial _imgMat, _textMat;
    float _t, _fadeFrom = -1f, _fadeLen;
    bool _burstDone;

    const string ImgShader = @"shader_type canvas_item;
uniform float sweep = -1.0;     // light band position across the logo square (0..1), <0 off
uniform float heat = 0.0;       // warm glow on the logo square
uniform vec4 logo_rect = vec4(0.3177, 0.1759, 0.3646, 0.6481);   // logo square inside splash.png (uv x, y, w, h)
void fragment() {
    vec2 l = (UV - logo_rect.xy) / logo_rect.zw;
    float inside = step(0.0, l.x) * step(l.x, 1.0) * step(0.0, l.y) * step(l.y, 1.0);
    float d = (l.x + l.y * 0.55) - (sweep * 2.0 - 0.3);
    float band = sweep < 0.0 ? 0.0 : exp(-d * d * 90.0);
    float lum = dot(COLOR.rgb, vec3(0.299, 0.587, 0.114));
    COLOR.rgb += inside * (vec3(1.0, 0.86, 0.62) * band * (0.25 + lum * 0.6) + vec3(0.9, 0.35, 0.12) * heat * lum * 0.35);
}";
    const string TextShader = @"shader_type canvas_item;
uniform float sweep_x = -10000.0;   // canvas x of the shine band
uniform float band_w = 60.0;
varying vec2 wpos;
void vertex() { wpos = (MODEL_MATRIX * vec4(VERTEX, 0.0, 1.0)).xy; }
void fragment() {
    float d = (wpos.x + wpos.y * 0.35 - sweep_x) / band_w;
    float s = exp(-d * d * 2.0);
    float lit = smoothstep(0.25, 0.55, max(COLOR.r, max(COLOR.g, COLOR.b)));
    COLOR.rgb = mix(COLOR.rgb, vec3(1.0, 0.97, 0.88), s * lit * 0.85);
}";

    public override void _Ready()
    {
        Layer = 50;
        _root = new Control { MouseFilter = Control.MouseFilterEnum.Stop };
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);
        var bg = new ColorRect { Color = BootBg, MouseFilter = Control.MouseFilterEnum.Ignore };
        bg.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(bg);
        _imgMat = new ShaderMaterial { Shader = new Shader { Code = ImgShader } };
        _img = new TextureRect
        {
            Texture = GD.Load<Texture2D>("res://splash.png"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Material = _imgMat,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _root.AddChild(_img);
        _embers = new CpuParticles2D
        {
            Amount = 150, Lifetime = 3.2f, Emitting = true, LocalCoords = false,
            EmissionShape = CpuParticles2D.EmissionShapeEnum.Rectangle,
            Direction = new Vector2(0, -1), Spread = 22f, Gravity = new Vector2(0, -25f),
            InitialVelocityMin = 50f, InitialVelocityMax = 170f,
            AngularVelocityMin = -90f, AngularVelocityMax = 90f,
            ScaleAmountMin = 0.12f, ScaleAmountMax = 0.42f,
            Texture = Dot(), ColorRamp = Ramp(new Color(1f, 0.8f, 0.45f, 0f), new Color(1f, 0.55f, 0.18f, 0.95f), new Color(0.85f, 0.22f, 0.08f, 0f)),
            Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
        };
        _root.AddChild(_embers);
        _band = new ColorRect { Color = new Color(0, 0, 0, 0), MouseFilter = Control.MouseFilterEnum.Ignore };
        _band.Material = new ShaderMaterial { Shader = new Shader { Code = "shader_type canvas_item;\nvoid fragment(){ float y = abs(UV.y - 0.5) * 2.0; COLOR.a *= 1.0 - smoothstep(0.35, 1.0, y); }" } };
        _root.AddChild(_band);
        _textMat = new ShaderMaterial { Shader = new Shader { Code = TextShader } };
        var font = new SystemFont { FontNames = new[] { "Impact", "Arial Black", "Segoe UI Black", "Franklin Gothic Heavy", "sans-serif" }, FontWeight = 900 };
        _letters = new Label[Title.Length];
        for (int i = 0; i < Title.Length; i++)
        {
            bool rust = i < 4;
            _letters[i] = new Label
            {
                Text = Title[i].ToString(),
                Material = _textMat,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                LabelSettings = new LabelSettings
                {
                    Font = font, FontSize = 96,
                    FontColor = rust ? new Color(0.86f, 0.27f, 0.15f) : new Color(0.93f, 0.9f, 0.84f),
                    OutlineSize = 10, OutlineColor = new Color(0.04f, 0.035f, 0.03f, 0.95f),
                    ShadowSize = 14, ShadowColor = new Color(0, 0, 0, 0.55f), ShadowOffset = new Vector2(4, 6),
                },
                Modulate = new Color(1, 1, 1, 0),
            };
            _root.AddChild(_letters[i]);
        }
        _bar = new ColorRect { Color = new Color(0.86f, 0.27f, 0.15f, 0.9f), MouseFilter = Control.MouseFilterEnum.Ignore };
        _root.AddChild(_bar);
        _sub = new Label
        {
            Text = "MAP EDITOR FOR RUST",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            LabelSettings = new LabelSettings { Font = font, FontSize = 24, FontColor = new Color(0.85f, 0.83f, 0.78f), OutlineSize = 6, OutlineColor = new Color(0, 0, 0, 0.8f) },
            Modulate = new Color(1, 1, 1, 0),
        };
        _root.AddChild(_sub);
        _burst = new CpuParticles2D
        {
            Amount = 90, Lifetime = 1.1f, OneShot = true, Explosiveness = 0.95f, Emitting = false, LocalCoords = false,
            EmissionShape = CpuParticles2D.EmissionShapeEnum.Rectangle,
            Direction = new Vector2(0, -1), Spread = 180f, Gravity = new Vector2(0, 260f),
            InitialVelocityMin = 120f, InitialVelocityMax = 420f, DampingMin = 40f, DampingMax = 90f,
            ScaleAmountMin = 0.08f, ScaleAmountMax = 0.26f,
            Texture = Dot(), ColorRamp = Ramp(new Color(1f, 0.95f, 0.75f, 1f), new Color(1f, 0.6f, 0.2f, 1f), new Color(0.8f, 0.2f, 0.05f, 0f)),
            Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
        };
        _root.AddChild(_burst);
        if (Backdrop) { _burstDone = true; _root.MouseFilter = Control.MouseFilterEnum.Ignore; _embers.Preprocess = 3f; }
        Layout(0f);
    }

    // Backdrop: the visuals live under the loading layer (drawn and hidden with it); this node only drives them.
    public void MoveVisualsTo(CanvasLayer host, int index)
    {
        BackdropHost = host;
        RemoveChild(_root);
        host.AddChild(_root);
        host.MoveChild(_root, Mathf.Clamp(index, 0, host.GetChildCount() - 1));
    }

    static Texture2D Dot()
    {
        var g = new Gradient();
        g.SetColor(0, new Color(1, 1, 1, 1)); g.SetColor(1, new Color(1, 1, 1, 0));
        g.AddPoint(0.35f, new Color(1, 1, 1, 0.55f));
        return new GradientTexture2D { Gradient = g, Fill = GradientTexture2D.FillEnum.Radial, FillFrom = new Vector2(0.5f, 0.5f), FillTo = new Vector2(1f, 0.5f), Width = 48, Height = 48 };
    }
    static Gradient Ramp(Color a, Color b, Color c)
    {
        var g = new Gradient();
        g.SetColor(0, a); g.SetColor(1, c); g.AddPoint(0.18f, b);
        return g;
    }

    public void Skip()
    {
        if (Finished || _fadeFrom >= 0f) return;
        Skipped = true;
        _fadeFrom = _t; _fadeLen = SkipFade;
    }

    public override void _Input(InputEvent e)
    {
        if (Finished || Backdrop) return;
        if ((e is InputEventKey k && k.Pressed && !k.Echo) || (e is InputEventMouseButton mb && mb.Pressed))
        {
            Skip();
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _Process(double delta)
    {
        if (Backdrop)
        {
            bool on = BackdropHost == null || BackdropHost.Visible;
            if (_embers.Emitting != on) _embers.Emitting = on;
            if (!on) return;
            _t += Mathf.Min((float)delta, 1f / 20f);
            Layout(_t);
            return;
        }
        if (Finished) return;
        Frames++;
        // first frames after boot can carry a long delta (shader compile): clamp so the animation is never skipped through
        _t += Mathf.Min((float)delta, 1f / 20f);
        if (FreezeAt >= 0f && _t > FreezeAt && _fadeFrom < 0f) _t = FreezeAt;
        if (_fadeFrom < 0f && _t >= FadeAt) { _fadeFrom = FadeAt; _fadeLen = Length - FadeAt; }
        Layout(_t);
        if (_fadeFrom >= 0f && _t >= _fadeFrom + _fadeLen)
        {
            Finished = true;
            Visible = false;
            Done?.Invoke();
            QueueFree();
        }
    }

    static float Clamp01(float x) => Mathf.Clamp(x, 0f, 1f);
    static float EaseOut(float x) { x = Clamp01(x); return 1f - (1f - x) * (1f - x) * (1f - x); }
    static float EaseInOut(float x) { x = Clamp01(x); return x * x * (3f - 2f * x); }
    static float BackOut(float x) { x = Clamp01(x); const float c1 = 1.70158f, c3 = c1 + 1f; return 1f + c3 * Mathf.Pow(x - 1f, 3f) + c1 * Mathf.Pow(x - 1f, 2f); }

    void Layout(float t)
    {
        var vs = _root.GetViewportRect().Size;
        float W = vs.X, H = vs.Y;
        float cyc = -1f;
        if (Backdrop) { cyc = t % SweepEvery; t = HoldAt; }
        float fade = _fadeFrom >= 0f ? Clamp01((t - _fadeFrom) / Mathf.Max(0.01f, _fadeLen)) : 0f;
        _root.Modulate = new Color(1, 1, 1, 1f - EaseInOut(fade));
        // logo: exact boot-splash framing at t=0, then a slow push-in (zoom only, so the image edges never show)
        float push = EaseInOut((t - 0.1f) / 2.6f) * 0.07f + fade * 0.04f;
        _img.Size = vs * (1f + push);
        _img.Position = -vs * push * 0.5f + new Vector2(0, -H * 0.02f * EaseInOut((t - 0.1f) / 2.6f));
        float st = Backdrop ? cyc : t;
        _imgMat.SetShaderParameter("sweep", st > 0.55f && st < 1.75f ? (st - 0.55f) / 1.2f : -1f);
        _imgMat.SetShaderParameter("heat", EaseOut((t - 1.1f) / 0.5f) * (1f - EaseInOut((t - 1.9f) / 0.8f)) * 0.8f);
        _embers.EmissionRectExtents = new Vector2(W * 0.55f, 8f);
        _embers.Position = new Vector2(W * 0.5f, H + 20f);
        if (!Backdrop) _embers.Emitting = t > 0.15f && fade < 0.6f;
        // text: one label per letter, centred on a line over the lower part of the logo
        int fs = Mathf.Max(28, (int)(H * 0.115f));
        float y = H * 0.70f;
        float total = 0f;
        var adv = new float[_letters.Length];
        for (int i = 0; i < _letters.Length; i++)
        {
            var ls = _letters[i].LabelSettings;
            if (ls.FontSize != fs) { ls.FontSize = fs; ls.OutlineSize = Mathf.Max(4, fs / 11); ls.ShadowSize = Mathf.Max(4, fs / 7); ls.ShadowOffset = new Vector2(fs / 26f, fs / 16f); }
            adv[i] = Title[i] == ' ' ? fs * 0.32f : ls.Font.GetStringSize(_letters[i].Text, HorizontalAlignment.Left, -1, fs).X + fs * 0.04f;
            total += adv[i];
        }
        float bandA = EaseOut((t - 0.3f) / 0.6f) * 0.55f;
        _band.Color = new Color(0.02f, 0.02f, 0.025f, bandA);
        _band.Position = new Vector2(0, y - fs * 0.95f);
        _band.Size = new Vector2(W, fs * 2.6f);
        float x = W * 0.5f - total * 0.5f;
        float landAt = 0f;
        for (int i = 0; i < _letters.Length; i++)
        {
            var l = _letters[i];
            var sz = l.GetMinimumSize();
            l.Size = sz;
            l.PivotOffset = sz * 0.5f;
            float t0 = 0.35f + i * 0.07f, dur = 0.55f;
            landAt = Mathf.Max(landAt, t0 + dur);
            float p = Clamp01((t - t0) / dur), e = BackOut(p), a = EaseOut(p * 1.6f);
            var final = new Vector2(x + adv[i] * 0.5f - sz.X * 0.5f, y - sz.Y * 0.5f);
            float side = (i % 2 == 0 ? -1f : 1f);
            var from = final + new Vector2(side * W * (0.35f + 0.04f * i), -H * (0.25f + 0.05f * (i % 3)));
            l.Position = from.Lerp(final, e);
            l.Rotation = side * 1.1f * (1f - e);
            float s = Mathf.Lerp(2.6f, 1f, e);
            l.Scale = new Vector2(s, s);
            l.Modulate = new Color(1, 1, 1, a);
            x += adv[i];
        }
        if (!_burstDone && t >= landAt - 0.1f && fade == 0f)
        {
            _burstDone = true;
            _burst.Position = new Vector2(W * 0.5f, y);
            _burst.EmissionRectExtents = new Vector2(total * 0.5f, fs * 0.3f);
            _burst.Restart();
        }
        _textMat.SetShaderParameter("band_w", fs * 0.9f);
        _textMat.SetShaderParameter("sweep_x", Mathf.Lerp(W * 0.5f - total * 0.9f, W * 0.5f + total * 1.1f, Clamp01(((Backdrop ? (cyc < 0.5f ? 99f : cyc + 0.9f) : t) - 1.45f) / 0.65f)));
        float bp = EaseOut((t - 1.25f) / 0.45f);
        _bar.Size = new Vector2(total * bp, Mathf.Max(3f, fs * 0.05f));
        _bar.Position = new Vector2(W * 0.5f - _bar.Size.X * 0.5f, y + fs * 0.62f);
        _sub.LabelSettings.FontSize = Mathf.Max(12, (int)(fs * 0.24f));
        _sub.Size = new Vector2(W, _sub.GetMinimumSize().Y);
        _sub.Position = new Vector2(0, y + fs * 0.74f + 6f * (1f - EaseOut((t - 1.4f) / 0.5f)));
        _sub.Modulate = new Color(1, 1, 1, EaseOut((t - 1.4f) / 0.5f) * 0.9f);
    }
}
