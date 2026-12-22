using Godot;
using AssetStudio;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ASM = AssetStudio.Mesh;
using ASMMat = AssetStudio.Material;
using ASMTEX = AssetStudio.Texture;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GAABB = Godot.Aabb;
using Vector4 = Godot.Vector4;

namespace RustBuild;

// Unity ParticleSystem effects (mountainfog, fumes, fires, steam, monument fx) drawn with GPUParticles3D.
// Recurse only records a marker per ParticleSystem GameObject (FxCollect, no parsing at map load). FxTick builds the
// particles lazily for markers near the camera and shows them FROZEN (prewarmed, SpeedScale 0: no simulation cost);
// the selected prefab's systems play in a loop (and its sounds play, FxSound.cs). The ParticleSystem is read from its
// TypeTree (start lifetime/speed/size/rotation/colour, shape, emission rate + bursts, gravity, size/colour/velocity/
// rotation over lifetime, force, limit velocity, noise, texture-sheet animation, scaling + simulation space) and run
// by our own particle shader with Unity semantics; the renderer side (billboard / stretched / horizontal / vertical /
// mesh, max screen size, soft particles, blend from _SrcBlend/_DstBlend, lit = _DIRECTIONALLIGHT_ON) by a spatial one.
public partial class Main
{
    sealed class FxMarker
    {
        public Node3D Node; public bool IsRoot; public AssetStudio.Object Ps, Psr;
        public FxSpec Spec; public GpuParticles3D Gp; public bool Playing; public Vector3 BuiltScale;
        public FxShot Shot; public bool ShotBuilt;   // FxShot.cs: played as a one-shot effect (selected effect prefab / Effects Tester)
        public Ferrite.Content.PinnedBlob FBlob; public int FPSIdx = -1, FPSRIdx = -1;   // FerriteParticles.cs: cooked sources (Ps == null -> ferrite)
    }
    readonly List<FxMarker> _fxMarkers = new();
    readonly Dictionary<(SerializedFile, long), FxSpec> _fxSpecs = new();
    readonly System.Diagnostics.Stopwatch _fxParseSw = new();
    bool _fxEnabled = true;
    bool _fxPref = true;   // chosen in the menu / preferences (the camera paths switch _fxEnabled for a while)
    void SetEffectsPref(bool on) { _fxPref = on; SetEffectsEnabled(on); SavePrefs(); }
    int _fxScan;
    const float FxViewDist = 450f;    // frozen snapshots are built within this distance (+ the effect's own radius)
    const int FxBuildPerFrame = 6;

    // Hook (Recurse): remember GameObjects that carry a ParticleSystem + renderer (and sound emitters, FxSound.cs).
    void FxCollect(GameObject go, Node3D node, bool isRoot)
    {
        if (node == null || go.m_Components == null) return;
        AssetStudio.Object ps = null, psr = null;
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c)) continue;
            if (c.type == ClassIDType.ParticleSystem) ps = c;
            else if (c.type == ClassIDType.ParticleSystemRenderer) psr = c;
            else if (c is MonoBehaviour mb) { FxSoundCollect(mb, node); if (_fxBuildEffect) FxExtraCollect(c, node); }
            else if (c.type == ClassIDType.Light && _fxBuildEffect) FxExtraCollect(c, node);   // FxShot.cs: lights / decals / shakes of effect prefabs
        }
        if (ps != null && psr != null) _fxMarkers.Add(new FxMarker { Node = node, IsRoot = isRoot, Ps = ps, Psr = psr });
    }

    // ------------------------------------------------------------------ spec (ParticleSystem TypeTree → plain data)
    sealed class FxSpec
    {
        public bool Ok; public string Why = "";
        public float LifeMin = 5, LifeMax = 5, SpeedMin, SpeedMax, SizeMin = 1, SizeMax = 1, SizeY = 1, RotMin, RotMax, AngMin, AngMax, GravMod, Duration = 5;
        public int Amount, MaxParticles; public bool Burst; public int SimSpace, ScalingMode;
        public Image StartColor, LifeColor, LifeTex, LifeVel; public bool UseLifeVel, VelWorld; public Vector3 Force; public bool ForceWorld;
        public float SpeedLimit = -1, Dampen, NoiseStr, NoiseFreq = 0.5f, NoiseScroll;
        public int Shape = -1; public Basis ShapeBasis = Basis.Identity; public Vector3 ShapePos; public float Radius = 1, RadiusThick = 1, Angle, ConeLen = 5, Arc = Mathf.Tau, DonutR = 0.2f, RandDir, SphDir, RandPos;
        public Image MeshPts; public int MeshPtCount;
        public bool SheetOn; public Vector2 Sheet = Vector2.One; public float Cycles = 1, StartFrameMin, StartFrameMax; public int SheetRow = -1; public Vector2 Flip;
        public int RenderMode, Align; public float MaxScreen, MinScreen, LengthScale = 2, VelScale; public Vector2 Pivot;
        public ShaderMaterial DrawMat; public Godot.Mesh DrawMesh; public float Radius0;   // visual radius at scale 1
        public bool Rot3D; public float RotXMin, RotXMax, RotYMin, RotYMax;
        public ShaderMaterial ProcTemplate; public string BlendUsed = "", MatName = ""; public bool TexFallback;
        public bool Looping = true, ScriptEmit, Distort; public float StartDelay, RateAmount; public int BurstCount;   // FxShot.cs one-shot playback
    }

    static IDictionary FxD(object o, string k) => o is IDictionary d && d.Contains(k) ? d[k] as IDictionary : null;
    static float FxF(object o, string k, float def = 0f)
    {
        if (o is not IDictionary d || !d.Contains(k) || d[k] == null) return def;
        try { float v = System.Convert.ToSingle(d[k], System.Globalization.CultureInfo.InvariantCulture); return float.IsFinite(v) ? v : def; } catch { return def; }
    }
    static int FxI(object o, string k, int def = 0) { if (o is not IDictionary d || !d.Contains(k) || d[k] == null) return def; try { return System.Convert.ToInt32(d[k]); } catch { return def; } }
    static bool FxB(object o, string k) { if (o is not IDictionary d || !d.Contains(k) || d[k] == null) return false; try { return System.Convert.ToBoolean(d[k]); } catch { return false; } }
    static Vector3 FxV3(object o, string k, Vector3 def = default) { var v = FxD(o, k); return v == null ? def : new Vector3(FxF(v, "x"), FxF(v, "y"), FxF(v, "z")); }

    // Unity AnimationCurve (Hermite keys, clamped outside the key range). Empty curve -> 1.
    static float FxCurve(IDictionary curve, float t)
    {
        if (curve == null || !curve.Contains("m_Curve") || curve["m_Curve"] is not IList keys || keys.Count == 0) return 1f;   // ferrite: cooked maps may omit empty collections
        var k0 = keys[0] as IDictionary;
        if (keys.Count == 1 || t <= FxF(k0, "time")) return FxF(k0, "value");
        for (int i = 0; i + 1 < keys.Count; i++)
        {
            var a = keys[i] as IDictionary; var b = keys[i + 1] as IDictionary;
            float t0 = FxF(a, "time"), t1 = FxF(b, "time");
            if (t > t1 && i + 2 < keys.Count) continue;
            if (t >= t1) return FxF(b, "value");
            float dt = t1 - t0; if (dt <= 1e-6f) return FxF(b, "value");
            float s = (t - t0) / dt, v0 = FxF(a, "value"), v1 = FxF(b, "value");
            float o0 = FxF(a, "outSlope", float.NaN), i1 = FxF(b, "inSlope", float.NaN);
            if (!float.IsFinite(o0) || !float.IsFinite(i1)) return v0;   // stepped key
            float s2 = s * s, s3 = s2 * s;
            return (2 * s3 - 3 * s2 + 1) * v0 + (s3 - 2 * s2 + s) * o0 * dt + (-2 * s3 + 3 * s2) * v1 + (s3 - s2) * i1 * dt;
        }
        return FxF(keys[keys.Count - 1] as IDictionary, "value");
    }

    // MinMaxCurve at t -> (min, max); mode 0 constant, 1 curve, 2 two curves, 3 two constants.
    static (float lo, float hi) FxMinMax(IDictionary mm, float t, float def = 0f)
    {
        if (mm == null) return (def, def);
        int st = FxI(mm, "minMaxState"); float sc = FxF(mm, "scalar", def);
        switch (st)
        {
            case 1: { float v = sc * FxCurve(FxD(mm, "maxCurve"), t); return (v, v); }
            case 2: { float a = sc * FxCurve(FxD(mm, "minCurve"), t), b = sc * FxCurve(FxD(mm, "maxCurve"), t); return (System.Math.Min(a, b), System.Math.Max(a, b)); }
            case 3: { float a = FxF(mm, "minScalar"); return (System.Math.Min(a, sc), System.Math.Max(a, sc)); }
            default: return (sc, sc);
        }
    }
    // start-of-life values: curve modes averaged over the system duration
    static (float lo, float hi) FxStart(IDictionary mm, float def = 0f)
    {
        int st = FxI(mm, "minMaxState");
        if (st != 1 && st != 2) return FxMinMax(mm, 0f, def);
        float lo = 0, hi = 0;
        for (int i = 0; i < 16; i++) { var (a, b) = FxMinMax(mm, (i + 0.5f) / 16f, def); lo += a; hi += b; }
        return (lo / 16f, hi / 16f);
    }
    static float FxAvg(IDictionary mm, float def = 0f) { var (a, b) = FxStart(mm, def); return (a + b) * 0.5f; }

    static Color FxColor(IDictionary c, Color def) => c == null ? def : new Color(FxF(c, "r", def.R), FxF(c, "g", def.G), FxF(c, "b", def.B), FxF(c, "a", def.A));

    static Color FxGradient(IDictionary g, float t)
    {
        if (g == null) return Colors.White;
        int nc = System.Math.Clamp(FxI(g, "m_NumColorKeys", 2), 1, 8), na = System.Math.Clamp(FxI(g, "m_NumAlphaKeys", 2), 1, 8);
        bool fixedMode = FxI(g, "m_Mode") == 1;
        Color Key(int i) => FxColor(FxD(g, "key" + i), Colors.White);
        float Ct(int i) => FxF(g, "ctime" + i) / 65535f;
        float At(int i) => FxF(g, "atime" + i) / 65535f;
        Color rgb = Key(0); float alpha = Key(0).A;
        if (t > Ct(0))
        {
            rgb = Key(nc - 1);
            for (int i = 0; i + 1 < nc; i++)
                if (t <= Ct(i + 1)) { float d = Ct(i + 1) - Ct(i); rgb = fixedMode ? Key(i + 1) : Key(i).Lerp(Key(i + 1), d > 1e-6f ? (t - Ct(i)) / d : 1f); break; }
        }
        if (t > At(0))
        {
            alpha = Key(na - 1).A;
            for (int i = 0; i + 1 < na; i++)
                if (t <= At(i + 1)) { float d = At(i + 1) - At(i); alpha = fixedMode ? Key(i + 1).A : Mathf.Lerp(Key(i).A, Key(i + 1).A, d > 1e-6f ? (t - At(i)) / d : 1f); break; }
        }
        return new Color(rgb.R, rgb.G, rgb.B, alpha);
    }

    // MinMaxGradient sampled into a 64x1 image. random=true: x is the per-particle random pick (start colour).
    static Image FxGradientImage(IDictionary mg, bool random)
    {
        const int N = 64;
        var img = Image.CreateEmpty(N, 1, false, Image.Format.Rgba8);
        int st = mg == null ? -1 : FxI(mg, "minMaxState");
        for (int i = 0; i < N; i++)
        {
            float x = i / (float)(N - 1);
            Color c = st switch
            {
                0 => FxColor(FxD(mg, "maxColor"), Colors.White),
                1 => FxGradient(FxD(mg, "maxGradient"), random ? 0.5f : x),
                2 => FxColor(FxD(mg, "minColor"), Colors.White).Lerp(FxColor(FxD(mg, "maxColor"), Colors.White), x),
                3 => random ? FxGradient(FxD(mg, "minGradient"), 0.5f).Lerp(FxGradient(FxD(mg, "maxGradient"), 0.5f), x)
                            : FxGradient(FxD(mg, "minGradient"), x).Lerp(FxGradient(FxD(mg, "maxGradient"), x), 0.5f),
                4 => FxGradient(FxD(mg, "maxGradient"), x),
                _ => Colors.White,
            };
            img.SetPixel(i, 0, c.Clamp());
        }
        return img;
    }

    static Image FxFloatImage(System.Func<float, Color> f)
    {
        const int N = 64;
        var img = Image.CreateEmpty(N, 1, false, Image.Format.Rgbaf);
        for (int i = 0; i < N; i++) img.SetPixel(i, 0, f(i / (float)(N - 1)));
        return img;
    }

    FxSpec FxSpecFor(FxMarker m)
    {
        if (m.FBlob != null) return FxSpecForFerrite(m);   // FerriteParticles.cs: cooked-graph spec
        var key = (m.Ps.assetsFile, m.Ps.m_PathID);
        if (_fxSpecs.TryGetValue(key, out var s)) return s;
        s = new FxSpec();
        _fxParseSw.Start();
        try { FxParse(s, m.Ps, m.Psr); }
        catch (System.Exception ex) { s.Ok = false; s.Why = "parse: " + ex.Message; }
        finally { _fxParseSw.Stop(); }
        _fxSpecs[key] = s;
        return s;
    }

    // 3D start rotation: the swamp and Bandit Camp fog are upright quads that each start at a random angle around Y. Without it
    // they all lay in one plane and the fog was a thin line from the side.
    static void FxRot3D(FxSpec s, IDictionary init)
    {
        if (!FxB(init, "rotation3D")) return;
        s.Rot3D = true;
        (s.RotXMin, s.RotXMax) = FxStart(FxD(init, "startRotationX"));
        (s.RotYMin, s.RotYMax) = FxStart(FxD(init, "startRotationY"));
    }

    void FxParse(FxSpec s, AssetStudio.Object psObj, AssetStudio.Object psrObj)
    {
        var ps = psObj.ToType(); var r = psrObj.ToType();
        if (ps == null || r == null) { s.Why = "no typetree"; return; }
        if (FxI(r, "m_Enabled", 1) == 0) { s.Why = "renderer disabled"; return; }
        s.RenderMode = FxI(r, "m_RenderMode");
        if (s.RenderMode == 5) { s.Why = "render mode none"; return; }
        var init = FxD(ps, "InitialModule");
        s.Duration = System.Math.Max(0.05f, FxF(ps, "lengthInSec", 5f));
        s.Looping = FxB(ps, "looping");
        s.StartDelay = System.Math.Clamp(FxAvg(FxD(ps, "startDelay")), 0f, 10f);
        s.SimSpace = FxI(ps, "moveWithTransform");
        s.ScalingMode = FxI(ps, "scalingMode");
        (s.LifeMin, s.LifeMax) = FxStart(FxD(init, "startLifetime"), 5f);
        s.LifeMin = System.Math.Max(0.02f, s.LifeMin); s.LifeMax = System.Math.Max(s.LifeMin, s.LifeMax);
        (s.SpeedMin, s.SpeedMax) = FxStart(FxD(init, "startSpeed"), 5f);
        (s.SizeMin, s.SizeMax) = FxStart(FxD(init, "startSize"), 1f);
        if (FxB(init, "size3D")) { float sx = FxAvg(FxD(init, "startSize"), 1f), sy = FxAvg(FxD(init, "startSizeY"), 1f); s.SizeY = sx > 1e-4f ? sy / sx : 1f; }
        (s.RotMin, s.RotMax) = FxStart(FxD(init, "startRotation"));
        FxRot3D(s, init);
        if (FxB(init, "randomizeRotationDirection") || FxF(init, "randomizeRotationDirection") > 0.5f) { float m = System.Math.Max(System.Math.Abs(s.RotMin), System.Math.Abs(s.RotMax)); s.RotMin = -m; s.RotMax = m; }
        s.GravMod = FxAvg(FxD(init, "gravityModifier"));
        s.MaxParticles = System.Math.Max(1, FxI(init, "maxNumParticles", 1000));
        s.StartColor = FxGradientImage(FxD(init, "startColor"), true);

        // emission
        var em = FxD(ps, "EmissionModule");
        float rate = FxB(em, "enabled") ? FxAvg(FxD(em, "rateOverTime")) : 0f;
        int burst = 0;
        if (FxB(em, "enabled") && FxD(em, "m_Bursts") == null && em != null && em.Contains("m_Bursts") && em["m_Bursts"] is IList bl)
            foreach (var bo in bl)
            {
                if (bo is not IDictionary b) continue;
                int cyc = FxI(b, "cycleCount", 1); float rep = System.Math.Max(0.01f, FxF(b, "repeatInterval", 1f));
                int n = cyc <= 0 ? (int)System.Math.Ceiling(s.Duration / rep) : cyc;
                burst += (int)System.Math.Round(FxAvg(FxD(b, "countCurve"), 30f) * System.Math.Max(1, n) * System.Math.Clamp(FxF(b, "probability", 1f), 0f, 1f));
            }
        float cycle = s.LifeMax;
        if (rate * s.LifeMax >= 1f) s.Amount = (int)System.Math.Ceiling(rate * s.LifeMax) + burst;
        else if (burst > 0) { s.Amount = burst; s.Burst = true; }
        s.Amount = System.Math.Min(s.Amount, System.Math.Min(s.MaxParticles, 4000));
        s.RateAmount = rate * s.Duration; s.BurstCount = burst;
        // Systems the game fills from code (ParticleSystem.Emit: gibs, smoke puffs on impact, sub-emitter targets): no rate,
        // no bursts. A one-shot burst stands in for them, so these effects show something when they are played.
        if (s.Amount <= 0 && FxB(em, "enabled") && !s.Looping && s.MaxParticles > 0)
        {
            s.Amount = System.Math.Clamp(s.MaxParticles, 1, 24); s.Burst = true; s.ScriptEmit = true;
        }
        if (s.Amount <= 0) { s.Why = "emits nothing"; return; }
        _ = cycle;

        // shape (Unity canonical space; the shader negates z, then applies ShapeBasis/ShapePos which are Godot space)
        var sh = FxD(ps, "ShapeModule");
        Vector3 shapeScale = Vector3.One;
        if (FxB(sh, "enabled"))
        {
            s.Shape = FxI(sh, "type");
            s.Angle = Mathf.DegToRad(System.Math.Clamp(FxF(sh, "angle"), 0f, 89.4f));
            s.ConeLen = FxF(sh, "length", 5f);
            s.RadiusThick = System.Math.Clamp(FxF(sh, "radiusThickness", 1f), 0f, 1f);
            s.DonutR = FxF(sh, "donutRadius", 0.2f);
            s.Radius = FxF(FxD(sh, "radius"), "value", FxF(sh, "radius", 1f));
            s.Arc = Mathf.DegToRad(FxF(FxD(sh, "arc"), "value", 360f));
            s.RandDir = FxF(sh, "randomDirectionAmount"); s.SphDir = FxF(sh, "sphericalDirectionAmount"); s.RandPos = FxF(sh, "randomPositionAmount");
            var pos = FxV3(sh, "m_Position"); var rot = FxV3(sh, "m_Rotation"); shapeScale = FxV3(sh, "m_Scale", Vector3.One);
            s.ShapePos = new Vector3(pos.X, pos.Y, -pos.Z);
            s.ShapeBasis = new Basis(UnityEulerToGodot(rot.X, rot.Y, rot.Z)).ScaledLocal(shapeScale);
            if (s.Shape is 6 or 13 or 14) FxMeshPoints(s, sh, psObj);
            if (s.Shape is 19 or 20 || (s.Shape is 6 or 13 or 14 && s.MeshPtCount == 0)) s.Shape = 0;   // sprite / unreadable mesh -> sphere
        }

        // over-lifetime modules
        var sz = FxD(ps, "SizeModule"); bool szOn = FxB(sz, "enabled");
        var uv = FxD(ps, "UVModule"); s.SheetOn = FxB(uv, "enabled") && FxI(uv, "mode") == 0;
        if (s.SheetOn)
        {
            s.Sheet = new Vector2(System.Math.Max(1, FxI(uv, "tilesX", 1)), System.Math.Max(1, FxI(uv, "tilesY", 1)));
            s.Cycles = System.Math.Max(0.01f, FxF(uv, "cycles", 1f));
            (s.StartFrameMin, s.StartFrameMax) = FxStart(FxD(uv, "startFrame"));
            if (FxI(uv, "animationType") == 1) s.SheetRow = FxI(uv, "rowMode", 1) == 1 ? -2 : System.Math.Clamp(FxI(uv, "rowIndex"), 0, (int)s.Sheet.Y - 1);
            s.Flip = new Vector2(FxF(uv, "flipU"), FxF(uv, "flipV"));
        }
        s.LifeTex = FxFloatImage(t =>
        {
            var (a, b) = szOn ? FxMinMax(FxD(sz, "curve"), t, 1f) : (1f, 1f);
            float f = s.SheetOn ? FxMinMax(FxD(uv, "frameOverTime"), t, t).hi : 0f;
            return new Color(a, b, f, 0f);
        });
        var col = FxD(ps, "ColorModule");
        s.LifeColor = FxB(col, "enabled") ? FxGradientImage(FxD(col, "gradient"), false) : null;
        var vel = FxD(ps, "VelocityModule");
        if (FxB(vel, "enabled"))
        {
            s.UseLifeVel = true; s.VelWorld = FxB(vel, "inWorldSpace");
            s.LifeVel = FxFloatImage(t =>
            {
                float Avg(string k) { var (a, b) = FxMinMax(FxD(vel, k), t); return (a + b) * 0.5f; }
                return new Color(Avg("x"), Avg("y"), -Avg("z"), 0f);
            });
        }
        var rotm = FxD(ps, "RotationModule");
        if (FxB(rotm, "enabled")) (s.AngMin, s.AngMax) = FxStart(FxD(rotm, "curve"));
        var force = FxD(ps, "ForceModule");
        if (FxB(force, "enabled")) { s.Force = new Vector3(FxAvg(FxD(force, "x")), FxAvg(FxD(force, "y")), -FxAvg(FxD(force, "z"))); s.ForceWorld = FxB(force, "inWorldSpace"); }
        var clamp = FxD(ps, "ClampVelocityModule");
        if (FxB(clamp, "enabled") && !FxB(clamp, "separateAxis")) { s.SpeedLimit = System.Math.Max(0f, FxAvg(FxD(clamp, "magnitude"), 1f)); s.Dampen = System.Math.Clamp(FxF(clamp, "dampen", 1f), 0f, 1f); }
        var noise = FxD(ps, "NoiseModule");
        if (FxB(noise, "enabled")) { s.NoiseStr = FxAvg(FxD(noise, "strength"), 1f) * FxAvg(FxD(noise, "positionAmount"), 1f); s.NoiseFreq = FxF(noise, "frequency", 0.5f); s.NoiseScroll = FxAvg(FxD(noise, "scrollSpeed")); }

        // renderer
        int align = FxI(r, "m_RenderAlignment");
        s.Align = s.RenderMode switch { 1 => 4, 2 => 2, 3 => 3, 4 => 6, _ => align is 1 or 2 ? 5 : 0 };
        s.MaxScreen = FxF(r, "m_MaxParticleSize", 0.5f); s.MinScreen = FxF(r, "m_MinParticleSize");
        s.LengthScale = FxF(r, "m_LengthScale", 2f); s.VelScale = FxF(r, "m_VelocityScale");
        var piv = FxV3(r, "m_Pivot"); s.Pivot = new Vector2(piv.X, piv.Y);
        var fl = FxV3(r, "m_Flip"); s.Flip = new Vector2(System.Math.Max(s.Flip.X, fl.X), System.Math.Max(s.Flip.Y, fl.Y));
        ASMMat mat = null;
        if (r["m_Materials"] is IList mats)
            foreach (var mo in mats)
            {
                if (mo is not IDictionary mp) continue;
                long pid = System.Convert.ToInt64(mp["m_PathID"]);
                if (pid != 0 && new PPtr<ASMMat>(FxI(mp, "m_FileID"), pid, psrObj.assetsFile).TryGet(out mat) && mat != null) break;
                mat = null;
            }
        if (mat == null) { s.Why = "no material"; return; }
        s.Distort = FxIsDistortion(mat);   // FxDistortion.cs: heat shimmer / refraction bends the picture behind it (was skipped)
        if (s.Align == 6)
        {
            var mm = FxD(r, "m_Mesh");
            if (mm != null && System.Convert.ToInt64(mm["m_PathID"]) != 0)
            {
                var mpp = new PPtr<ASM>(FxI(mm, "m_FileID"), System.Convert.ToInt64(mm["m_PathID"]), psrObj.assetsFile);
                s.DrawMesh = mpp.TryGet(out var mesh) && mesh != null ? GetArrayMesh(mesh) : BuiltinMesh(mpp, psrObj.assetsFile);   // (fog walls draw Unity's own quad)
            }
            if (s.DrawMesh == null || s.DrawMesh.GetSurfaceCount() == 0) { s.Align = 0; s.DrawMesh = null; }
        }
        s.DrawMat = s.Distort ? FxDistortMaterial(s, mat) : FxDrawMaterial(s, mat);
        if (s.Distort && s.DrawMat == null) { s.Why = "distortion"; return; }
        if (s.DrawMat == null) { s.Why = "material"; return; }

        // visual radius (unit system scale) for culling + visibility AABB
        float shapeExt = s.Shape < 0 ? 0f : System.Math.Max(System.Math.Max(System.Math.Abs(shapeScale.X), System.Math.Abs(shapeScale.Y)), System.Math.Abs(shapeScale.Z))
                         * (s.Shape is 5 or 15 or 16 or 18 ? 0.87f : System.Math.Max(s.Radius + (s.Shape == 17 ? s.DonutR : 0f), 0.1f) + (s.Shape is 8 or 9 ? s.ConeLen : 0f));
        float L = s.LifeMax, g = System.Math.Abs(s.GravMod) * 9.81f;
        float maxSize = s.SizeMax * (s.SheetOn || szOn ? 1.5f : 1f) * System.Math.Max(1f, s.SizeY);
        float lv = 0f; if (s.UseLifeVel) for (int i = 0; i < 64; i++) { var c = s.LifeVel.GetPixel(i, 0); lv = System.Math.Max(lv, new Vector3(c.R, c.G, c.B).Length()); }
        float travel = System.Math.Max(System.Math.Abs(s.SpeedMin), System.Math.Abs(s.SpeedMax)) * L + 0.5f * (g + s.Force.Length()) * L * L + lv * L + s.NoiseStr * L;
        if (s.SpeedLimit >= 0f) travel = System.Math.Min(travel, s.SpeedLimit * L + 0.5f * (g + s.Force.Length()) * L * L * (1f - s.Dampen) + lv * L);
        s.Radius0 = System.Math.Min(shapeExt + s.ShapePos.Length() + travel + maxSize, 6000f);
        s.ProcTemplate = FxProcessTemplate(s);
        s.Ok = true;
    }

    // Mesh / MeshRenderer shapes: vertices of the emitting mesh (Unity space, relative to the particle system).
    void FxMeshPoints(FxSpec s, IDictionary sh, AssetStudio.Object psObj)
    {
        ASM mesh = null;
        var mp = FxD(sh, "m_Mesh");
        if (mp != null && System.Convert.ToInt64(mp["m_PathID"]) != 0) new PPtr<ASM>(FxI(mp, "m_FileID"), System.Convert.ToInt64(mp["m_PathID"]), psObj.assetsFile).TryGet(out mesh);
        if (mesh == null)
        {
            var rp = FxD(sh, "m_MeshRenderer");
            if (rp != null && System.Convert.ToInt64(rp["m_PathID"]) != 0 && new PPtr<AssetStudio.Object>(FxI(rp, "m_FileID"), System.Convert.ToInt64(rp["m_PathID"]), psObj.assetsFile).TryGet(out var ro)
                && ro is MeshRenderer mr && mr.m_GameObject.TryGet(out var rgo)) { rgo.EnsureLinks(); rgo.m_MeshFilter?.m_Mesh.TryGet(out mesh); }
        }
        if (mesh?.m_Vertices == null || mesh.m_VertexCount <= 0) return;
        int n = System.Math.Min(mesh.m_VertexCount, 4096), w = System.Math.Min(n, 1024), h = (n + w - 1) / w;
        var img = Image.CreateEmpty(w, h, false, Image.Format.Rgbf);
        for (int i = 0; i < n; i++)
        {
            int vi = (int)((long)i * mesh.m_VertexCount / n) * 3;
            img.SetPixel(i % w, i / w, new Color(mesh.m_Vertices[vi], mesh.m_Vertices[vi + 1], mesh.m_Vertices[vi + 2]));
        }
        s.MeshPts = img; s.MeshPtCount = n;
    }

    // ------------------------------------------------------------------ shaders
    static Godot.Shader _fxProcShader;
    static readonly Dictionary<string, Godot.Shader> _fxDrawShaders = new();
    static QuadMesh _fxQuad;

    ShaderMaterial FxProcessTemplate(FxSpec s)
    {
        _fxProcShader ??= new Godot.Shader { Code = FxProcessCode };
        var m = new ShaderMaterial { Shader = _fxProcShader };
        m.SetShaderParameter("life_range", new Vector2(s.LifeMin, s.LifeMax));
        m.SetShaderParameter("speed_range", new Vector2(s.SpeedMin, s.SpeedMax));
        m.SetShaderParameter("size_y", s.SizeY);
        m.SetShaderParameter("rot_range", new Vector2(s.RotMin, s.RotMax));
        m.SetShaderParameter("angvel_range", new Vector2(s.AngMin, s.AngMax));
        m.SetShaderParameter("start_color", ImageTexture.CreateFromImage(s.StartColor));
        m.SetShaderParameter("life_color", ImageTexture.CreateFromImage(s.LifeColor ?? FxGradientImage(null, false)));
        m.SetShaderParameter("life_tex", ImageTexture.CreateFromImage(s.LifeTex));
        if (s.UseLifeVel) { m.SetShaderParameter("life_vel", ImageTexture.CreateFromImage(s.LifeVel)); m.SetShaderParameter("use_life_vel", true); }
        m.SetShaderParameter("speed_limit", s.SpeedLimit);
        m.SetShaderParameter("dampen", s.Dampen);
        m.SetShaderParameter("noise_str", s.NoiseStr); m.SetShaderParameter("noise_freq", s.NoiseFreq); m.SetShaderParameter("noise_scroll", s.NoiseScroll);
        m.SetShaderParameter("shape", s.Shape);
        m.SetShaderParameter("radius", s.Radius); m.SetShaderParameter("radius_thick", s.RadiusThick); m.SetShaderParameter("angle", s.Angle);
        m.SetShaderParameter("cone_len", s.ConeLen); m.SetShaderParameter("arc", s.Arc); m.SetShaderParameter("donut_r", s.DonutR);
        m.SetShaderParameter("rand_dir", s.RandDir); m.SetShaderParameter("sph_dir", s.SphDir); m.SetShaderParameter("rand_pos", s.RandPos);
        if (s.MeshPts != null) { m.SetShaderParameter("mesh_pts", ImageTexture.CreateFromImage(s.MeshPts)); m.SetShaderParameter("mesh_pt_count", s.MeshPtCount); }
        m.SetShaderParameter("sheet", s.Sheet); m.SetShaderParameter("sheet_on", s.SheetOn); m.SetShaderParameter("sheet_cycles", s.Cycles);
        m.SetShaderParameter("sheet_start", new Vector2(s.StartFrameMin, s.StartFrameMax)); m.SetShaderParameter("sheet_row", s.SheetRow);
        m.SetShaderParameter("flip", s.Flip);
        m.SetShaderParameter("stretch", s.Align == 4); m.SetShaderParameter("stretch_len", s.LengthScale); m.SetShaderParameter("stretch_vel", s.VelScale);
        m.SetShaderParameter("mesh_mode", s.Align == 6);
        m.SetShaderParameter("rot3d", s.Rot3D && s.Align is 5 or 6);
        m.SetShaderParameter("rotx_range", new Vector2(s.RotXMin, s.RotXMax)); m.SetShaderParameter("roty_range", new Vector2(s.RotYMin, s.RotYMax));
        return m;
    }

    ShaderMaterial FxDrawMaterial(FxSpec s, ASMMat um)
    {
        float src = MatFloat(um, "_SrcBlend", 5f), dst = MatFloat(um, "_DstBlend", 10f);
        bool zwrite = MatFloat(um, "_ZWrite", 0f) > 0.5f;
        bool hasTint = MatColor(um, "_TintColor", out var tint);
        string blend = "blend_mix";
        if (src == 1f && dst == 1f || src == 5f && dst == 1f) blend = "blend_add";
        else if (src == 1f && dst == 10f) blend = hasTint && !zwrite ? "blend_add" : "blend_premul_alpha";
        else if (src == 2f && dst == 0f || src == 0f && dst == 3f) blend = "blend_mul";
        var kw = um.m_ValidKeywords ?? System.Array.Empty<string>();
        bool Kw(string k) => System.Array.Exists(kw, x => x.Equals(k, System.StringComparison.OrdinalIgnoreCase));
        Godot.Texture2D tex = null; Vector4 st = new(1, 1, 0, 0);
        var envs = um.m_SavedProperties?.m_TexEnvs;
        bool emisOnly = false;
        if (envs != null)
        {
            foreach (var kv in envs)
                if ((kv.Key == "_MainTex" || kv.Key == "_BaseMap" || kv.Key == "_BaseColorMap") && kv.Value.m_Texture.m_PathID != 0)
                {
                    tex = GetGodotTexture(kv.Value.m_Texture, out _);
                    st = new Vector4(kv.Value.m_Scale.X, kv.Value.m_Scale.Y, kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
                    if (tex != null) break;
                }
            // Rust's fire particle shader (flame_floating, flame_lick_*: _EmissionMap flipbook + _MotionVectorMap, no _MainTex)
            // is emissive only; without it the sprite was a solid tinted quad (hobo barrel "orange square").
            if (tex == null)
                foreach (var kv in envs)
                    if (kv.Key == "_EmissionMap" && kv.Value.m_Texture.m_PathID != 0 && (tex = GetGodotTexture(kv.Value.m_Texture, out _)) != null)
                    { st = new Vector4(kv.Value.m_Scale.X, kv.Value.m_Scale.Y, kv.Value.m_Offset.X, kv.Value.m_Offset.Y); emisOnly = true; break; }
        }
        // A sprite without an alpha channel (DXT1: lightning, sparks, fire flipbooks) is drawn additively by Rust's particle
        // shaders whatever Standard-shader leftovers (_SrcBlend 1 / _DstBlend 0) the material still carries; alpha-blended or
        // opaque it was a black box (tesla coil bolts).
        var tfmt = (tex as ImageTexture)?.GetFormat() ?? Image.Format.Rgba8;
        bool noAlpha = tfmt is Image.Format.Dxt1 or Image.Format.Rgb8 or Image.Format.Etc or Image.Format.Etc2Rgb8 or Image.Format.BptcRgbf or Image.Format.BptcRgbfu;
        if ((emisOnly || noAlpha) && blend != "blend_mul") blend = "blend_add";
        if (!emisOnly) blend = FxBlendFix(blend, s, um, noAlpha);   // DistortionParticles.cs: black-background sprites additive, mesh debris opaque
        s.BlendUsed = blend;
        bool lit = Kw("_DIRECTIONALLIGHT_ON") && blend != "blend_add";
        bool mesh = s.Align == 6;
        string key = blend + (lit ? "_lit" : "_unlit") + (mesh ? "_mesh" : "");
        if (!_fxDrawShaders.TryGetValue(key, out var shader))
            _fxDrawShaders[key] = shader = new Godot.Shader { Code = FxDrawCode(blend, lit, mesh) };
        var m = new ShaderMaterial { Shader = shader };
        s.MatName = um.m_Name ?? ""; s.TexFallback = tex == null;
        if (tex == null) { var w = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8); w.Fill(Colors.White); tex = ImageTexture.CreateFromImage(w); }
        m.SetShaderParameter("tex", tex);
        m.SetShaderParameter("tex_st", st);
        if (!emisOnly && !lit && envs != null && Kw("_USEEMISSIONSCALESTREAM_ON"))   // explosions: soot in _MainTex, the fire is its own flipbook
            foreach (var kv in envs)
                if (kv.Key == "_EmissionMap" && kv.Value.m_Texture.m_PathID != 0 && GetGodotTexture(kv.Value.m_Texture, out _) is { } emTex)
                { m.SetShaderParameter("emap", emTex); m.SetShaderParameter("emap_scale", MatFloat(um, "_EmissionScale", 1f)); break; }
        MatColorUsed(um, "_Color", out var basec);
        hasTint = MatColorUsed(um, "_TintColor", out tint);   // MaterialTint.cs: blend chosen above from any _TintColor, colour only from one the shader reads
        // legacy particle shaders (default _TintColor 0.5 grey) double the tint; Rust's own particle shaders don't
        float tk = hasTint && System.Math.Max(tint.R, System.Math.Max(tint.G, tint.B)) <= 0.51f ? 2f : 1f, ta = hasTint && tint.A <= 0.51f ? 2f : 1f;
        var tc = hasTint ? new Color(tint.R * tk, tint.G * tk, tint.B * tk, tint.A * ta) : Colors.White;
        m.SetShaderParameter("tint", new Color(basec.R * tc.R, basec.G * tc.G, basec.B * tc.B, basec.A * tc.A));
        float mult = MatFloat(um, "_ColorMultiplier", 1f);
        MatColor(um, "_EmisColor", out var emis); if (!MatColor(um, "_EmisColor", out _)) emis = Colors.Black;
        float emisMax = System.Math.Max(emis.R, System.Math.Max(emis.G, emis.B)) * mult;
        if (lit) m.SetShaderParameter("emis", new Vector3(emis.R, emis.G, emis.B));
        else
        {
            // unlit fire/glow shaders multiply by an HDR _EmissionColor (fire: 8, 4.1, 2.9); otherwise _EmisColor x _ColorMultiplier
            MatColor(um, "_EmissionColor", out var ec); if (!MatColor(um, "_EmissionColor", out _)) ec = Colors.Black;
            float ecMax = System.Math.Max(ec.R, System.Math.Max(ec.G, ec.B));
            var b3 = ecMax > 1f ? new Vector3(ec.R, ec.G, ec.B) : Vector3.One * System.Math.Max(1f, emisMax);
            m.SetShaderParameter("bright", new Vector3(System.Math.Clamp(b3.X, 0.05f, 8f), System.Math.Clamp(b3.Y, 0.05f, 8f), System.Math.Clamp(b3.Z, 0.05f, 8f)));
        }
        // single-channel (BC4/R8) sprite sheets: Unity samples (r,0,0,1); Rust's particle shaders use r as the mask
        var tf = (tex as ImageTexture)?.GetFormat() ?? Image.Format.Rgba8;
        m.SetShaderParameter("mono", tf is Image.Format.RgtcR or Image.Format.R8 or Image.Format.L8);
        // soft particles: Unity's saturate(_InvFade * depth gap) hides ground fog seen from above (InvFade 0.01-0.05 = 20-100 m
        // fade), so the editor fades over at most 2 m — still no hard terrain intersections
        m.SetShaderParameter("inv_fade", Kw("_ALLOWSOFTPARTICLES_ON") || MatFloat(um, "_AllowSoftParticles", 0f) > 0.5f ? System.Math.Max(MatFloat(um, "_InvFade", 1f), mesh && Kw("_REVFRESNELOPACITY_ON") ? 0f : 0.5f) : 0f);   // (fog walls: many sheets over each other, solid white with the short fade)
        m.SetShaderParameter("sheet", s.Sheet);
        if (mesh)
        {
            // fog walls: each sheet fades out as it is seen from its edge, and close to the camera
            m.SetShaderParameter("rim_fade", Kw("_REVFRESNELOPACITY_ON") ? System.Math.Clamp(MatFloat(um, "_RevFresnelOpacityPower", 1f), 0.1f, 16f) : 0f);
            m.SetShaderParameter("cam_fade", Kw("_FADETOCAMERA_ON") ? MatFloat(um, "_CameraInvFade", 0f) : 0f);
        }
        m.SetShaderParameter("max_screen", s.MaxScreen);
        m.SetShaderParameter("min_screen", s.MinScreen);
        m.SetShaderParameter("align", s.Align);
        m.SetShaderParameter("pivot", s.Pivot);
        // one above the water (0): the ocean is one huge mesh that sorts as nearer than a far smoke column or fog bank and, drawn
        // after it without the smoke in its screen copy, wiped it out wherever water was behind it
        int prio = System.Math.Clamp((um.m_CustomRenderQueue > 0 ? um.m_CustomRenderQueue - 3000 : 0) / 10, -100, 99);
        m.RenderPriority = prio >= 0 ? prio + 1 : prio;
        return m;
    }

    const string FxProcessCode = @"
shader_type particles;
render_mode disable_velocity, disable_force;
uniform vec2 life_range = vec2(5.0);
uniform vec2 speed_range = vec2(5.0);
uniform vec2 size_range = vec2(1.0);
uniform float size_y = 1.0;
uniform vec2 rot_range = vec2(0.0);
uniform vec2 angvel_range = vec2(0.0);
uniform sampler2D start_color : source_color, repeat_disable, filter_linear;
uniform sampler2D life_color : source_color, repeat_disable, filter_linear;
uniform sampler2D life_tex : repeat_disable, filter_linear;
uniform sampler2D life_vel : repeat_disable, filter_linear;
uniform bool use_life_vel = false;
uniform mat3 vel_basis = mat3(1.0);
uniform float vel_mul = 1.0;
uniform vec3 accel = vec3(0.0);
uniform float speed_limit = -1.0;
uniform float dampen = 0.0;
uniform float noise_str = 0.0;
uniform float noise_freq = 0.5;
uniform float noise_scroll = 0.0;
uniform int shape = -1;
uniform mat3 shape_basis = mat3(1.0);
uniform vec3 shape_pos = vec3(0.0);
uniform float radius = 1.0;
uniform float radius_thick = 1.0;
uniform float angle = 0.0;
uniform float cone_len = 5.0;
uniform float arc = 6.2831853;
uniform float donut_r = 0.2;
uniform float rand_dir = 0.0;
uniform float sph_dir = 0.0;
uniform float rand_pos = 0.0;
uniform sampler2D mesh_pts : repeat_disable, filter_nearest;
uniform int mesh_pt_count = 0;
uniform vec2 sheet = vec2(1.0);
uniform bool sheet_on = false;
uniform float sheet_cycles = 1.0;
uniform vec2 sheet_start = vec2(0.0);
uniform int sheet_row = -1;
uniform vec2 flip = vec2(0.0);
uniform bool stretch = false;
uniform float stretch_len = 2.0;
uniform float stretch_vel = 0.0;
uniform bool mesh_mode = false;
uniform bool rot3d = false;
uniform vec2 rotx_range = vec2(0.0);
uniform vec2 roty_range = vec2(0.0);

uint fx_hash(uint x) { x ^= x >> 16u; x *= 0x7feb352du; x ^= x >> 15u; x *= 0x846ca68bu; x ^= x >> 16u; return x; }
float fx_rnd(inout uint s) { s = fx_hash(s + 0x9e3779b9u); return float(s) / 4294967295.0; }
vec3 fx_sphere(inout uint s) { float z = fx_rnd(s) * 2.0 - 1.0; float a = fx_rnd(s) * 6.2831853; float r = sqrt(max(0.0, 1.0 - z * z)); return vec3(r * cos(a), r * sin(a), z); }
float fx_h3(vec3 p) { return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453); }
float fx_vnoise(vec3 p) {
	vec3 i = floor(p); vec3 f = fract(p); f = f * f * (3.0 - 2.0 * f);
	return mix(mix(mix(fx_h3(i), fx_h3(i + vec3(1,0,0)), f.x), mix(fx_h3(i + vec3(0,1,0)), fx_h3(i + vec3(1,1,0)), f.x), f.y),
	           mix(mix(fx_h3(i + vec3(0,0,1)), fx_h3(i + vec3(1,0,1)), f.x), mix(fx_h3(i + vec3(0,1,1)), fx_h3(i + vec3(1,1,1)), f.x), f.y), f.z);
}
vec3 fx_noise3(vec3 p) { return vec3(fx_vnoise(p), fx_vnoise(p + vec3(31.4, 17.2, 9.1)), fx_vnoise(p + vec3(-12.7, 45.3, 27.9))) * 2.0 - 1.0; }

void fx_emit(inout uint s, out vec3 p, out vec3 d) {
	p = vec3(0.0); d = vec3(0.0, 0.0, 1.0);
	float th = radius_thick;
	if (shape >= 0 && shape <= 3) {
		vec3 u = fx_sphere(s);
		if (shape >= 2) u.z = abs(u.z);
		float t = (shape == 1 || shape == 3) ? 0.0 : th;
		p = u * radius * pow(mix(pow(1.0 - t, 3.0), 1.0, fx_rnd(s)), 1.0 / 3.0); d = u;
	} else if (shape == 4 || (shape >= 7 && shape <= 9)) {
		float a = fx_rnd(s) * arc;
		bool shell = (shape == 7 || shape == 9);
		float rr = shell ? 1.0 : sqrt(mix(pow(1.0 - th, 2.0), 1.0, fx_rnd(s)));
		vec2 c = vec2(cos(a), sin(a)) * rr;
		d = normalize(vec3(c * tan(angle), 1.0));
		p = vec3(c * radius, 0.0);
		if (shape >= 8) p += d * fx_rnd(s) * cone_len;
	} else if (shape == 5 || shape == 15 || shape == 16) {
		vec3 q = vec3(fx_rnd(s), fx_rnd(s), fx_rnd(s)) - 0.5;
		if (shape >= 15) {
			int ax = min(int(fx_rnd(s) * 3.0), 2);
			q[ax] = fx_rnd(s) < 0.5 ? -0.5 : 0.5;
			if (shape == 16) { int ax2 = (ax + 1) % 3; q[ax2] = fx_rnd(s) < 0.5 ? -0.5 : 0.5; }
		}
		p = q;
	} else if (shape == 10 || shape == 11) {
		float a = fx_rnd(s) * arc;
		float rr = shape == 11 ? 1.0 : sqrt(mix(pow(1.0 - th, 2.0), 1.0, fx_rnd(s)));
		vec2 c = vec2(cos(a), sin(a));
		p = vec3(c * rr * radius, 0.0); d = vec3(c, 0.0);
	} else if (shape == 12) {
		p = vec3((fx_rnd(s) * 2.0 - 1.0) * radius, 0.0, 0.0); d = vec3(0.0, 1.0, 0.0);
	} else if (shape == 17) {
		float a = fx_rnd(s) * arc; float b = fx_rnd(s) * 6.2831853;
		vec3 rad = vec3(cos(a), sin(a), 0.0);
		vec3 off = (rad * cos(b) + vec3(0.0, 0.0, 1.0) * sin(b)) * donut_r * sqrt(mix(pow(1.0 - th, 2.0), 1.0, fx_rnd(s)));
		p = rad * radius + off; d = normalize(off + rad * 1e-4);
	} else if (shape == 18) {
		p = vec3(fx_rnd(s) - 0.5, fx_rnd(s) - 0.5, 0.0);
	} else if (mesh_pt_count > 0) {
		int idx = min(int(fx_rnd(s) * float(mesh_pt_count)), mesh_pt_count - 1);
		int w = textureSize(mesh_pts, 0).x;
		p = texelFetch(mesh_pts, ivec2(idx % w, idx / w), 0).xyz;
		d = length(p) > 1e-4 ? normalize(p) : vec3(0.0, 1.0, 0.0);
	}
	if (sph_dir > 0.0) d = normalize(mix(d, normalize(p + vec3(0.0, 1e-5, 0.0)), sph_dir));
	if (rand_dir > 0.0) d = normalize(mix(d, fx_sphere(s), rand_dir) + vec3(0.0, 1e-5, 0.0));
	if (rand_pos > 0.0) p += fx_sphere(s) * rand_pos * fx_rnd(s);
}

void start() {
	uint s = fx_hash(NUMBER * 747796405u + RANDOM_SEED * 2891336453u + 17u);
	vec3 p; vec3 d;
	fx_emit(s, p, d);
	p.z = -p.z; d.z = -d.z;
	p = shape_basis * p + shape_pos;
	vec3 dd = shape_basis * d;
	d = length(dd) > 1e-6 ? normalize(dd) : d;
	vec3 v = d * mix(speed_range.x, speed_range.y, fx_rnd(s)) * vel_mul;
	float life = max(mix(life_range.x, life_range.y, fx_rnd(s)), 0.02);
	float sz = mix(size_range.x, size_range.y, fx_rnd(s));
	float rot = mix(rot_range.x, rot_range.y, fx_rnd(s));
	float av = mix(angvel_range.x, angvel_range.y, fx_rnd(s));
	vec4 sc = texture(start_color, vec2(fx_rnd(s), 0.5));
	float srand = fx_rnd(s);
	float f0 = mix(sheet_start.x, sheet_start.y, fx_rnd(s));
	float row = sheet_row == -2 ? floor(fx_rnd(s) * sheet.y * 0.9999) : float(max(sheet_row, 0));
	float fl = (fx_rnd(s) < flip.x ? 1.0 : 0.0) + (fx_rnd(s) < flip.y ? 2.0 : 0.0);
	TRANSFORM = EMISSION_TRANSFORM * mat4(vec4(sz, 0.0, 0.0, 0.0), vec4(0.0, sz * size_y, 0.0, 0.0), vec4(0.0, 0.0, sz, 0.0), vec4(p, 1.0));
	VELOCITY = mat3(EMISSION_TRANSFORM) * v;
	CUSTOM = vec4(rot, 0.0, fl * 0.25, life);
	USERDATA1 = vec4(sz, av, srand, f0);
	USERDATA2 = sc;
	USERDATA3 = vec4(row, fl, 0.0, 0.0);
	if (rot3d) { USERDATA3.z = mix(rotx_range.x, rotx_range.y, fx_rnd(s)); USERDATA3.w = mix(roty_range.x, roty_range.y, fx_rnd(s)); }
	COLOR = sc * texture(life_color, vec2(0.0, 0.5));
}

void process() {
	CUSTOM.y += DELTA / max(CUSTOM.w, 0.02);
	if (CUSTOM.y >= 1.0) { ACTIVE = false; }
	float t = clamp(CUSTOM.y, 0.0, 1.0);
	vec3 vel = VELOCITY + accel * DELTA;
	if (speed_limit >= 0.0) { float m = length(vel); if (m > speed_limit) vel = mix(vel, vel / m * speed_limit, dampen); }
	VELOCITY = vel;
	vec3 extra = use_life_vel ? vel_basis * texture(life_vel, vec2(t, 0.5)).xyz * vel_mul : vec3(0.0);
	vec3 pos = TRANSFORM[3].xyz + (vel + extra) * DELTA;
	if (noise_str > 0.0) pos += fx_noise3(pos * noise_freq + vec3(TIME * noise_scroll)) * noise_str * DELTA;
	CUSTOM.x += USERDATA1.y * DELTA;
	vec4 lt = texture(life_tex, vec2(t, 0.5));
	float sz = USERDATA1.x * mix(lt.r, lt.g, USERDATA1.z);
	COLOR = USERDATA2 * texture(life_color, vec2(t, 0.5));
	float frame = 0.0;
	if (sheet_on) {
		float frames = sheet_row != -1 ? sheet.x : sheet.x * sheet.y;
		frame = floor(fract(USERDATA1.w + lt.b * sheet_cycles) * frames);
		if (sheet_row != -1) frame += USERDATA3.x * sheet.x;
	}
	CUSTOM.z = frame + USERDATA3.y * 0.25;
	vec3 ax = vec3(sz, 0.0, 0.0); vec3 ay = vec3(0.0, sz * size_y, 0.0); vec3 az = vec3(0.0, 0.0, sz);
	if (stretch) { vec3 vv = vel + extra; float m = length(vv); vec3 dir = m > 1e-4 ? vv / m : vec3(0.0, 1.0, 0.0); ay = dir * (sz * stretch_len + m * stretch_vel); }
	if (rot3d) {
		// Unity turns Z, then X, then Y; X and Y change sign with the mirrored z axis. (A sprite's own Z turn is in its draw shader.)
		float rx = -USERDATA3.z, ry = -USERDATA3.w, rz = mesh_mode ? CUSTOM.x : 0.0;
		mat3 mz = mat3(vec3(cos(rz), sin(rz), 0.0), vec3(-sin(rz), cos(rz), 0.0), vec3(0.0, 0.0, 1.0));
		mat3 mx = mat3(vec3(1.0, 0.0, 0.0), vec3(0.0, cos(rx), sin(rx)), vec3(0.0, -sin(rx), cos(rx)));
		mat3 my = mat3(vec3(cos(ry), 0.0, -sin(ry)), vec3(0.0, 1.0, 0.0), vec3(sin(ry), 0.0, cos(ry)));
		mat3 r = my * mx * mz;
		ax = r[0] * sz; ay = r[1] * sz * size_y; az = r[2] * sz;
	}
	else if (mesh_mode) { float c = cos(CUSTOM.x), sn = sin(CUSTOM.x); ax = vec3(c, 0.0, -sn) * sz; az = vec3(sn, 0.0, c) * sz; }
	TRANSFORM = mat4(vec4(ax, 0.0), vec4(ay, 0.0), vec4(az, 0.0), vec4(pos, 1.0));
}
";

    static string FxDrawCode(string blend, bool lit, bool mesh, bool distort = false)
    {
        string frag = distort ? FxDistortFrag : $@"void fragment() {{
	vec4 t = texture(tex, v_uv);
	if (mono) t = vec4(t.r);
	vec4 c = t * COLOR * tint;
	c.rgb *= bright;
	c.rgb += texture(emap, v_uv).rgb * emap_scale * COLOR.rgb;
	if (inv_fade > 0.0) {{
		float d = texture(depth_tex, SCREEN_UV).r;
#if CURRENT_RENDERER == RENDERER_COMPATIBILITY
		vec4 vpos = INV_PROJECTION_MATRIX * vec4(vec3(SCREEN_UV, d) * 2.0 - 1.0, 1.0);   // OpenGL: NDC depth in [-1, 1]
#else
		vec4 vpos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, d, 1.0);
#endif
		float scene_z = -vpos.z / vpos.w;
		c.a *= clamp(inv_fade * (scene_z + VERTEX.z), 0.0, 1.0);
	}}
	if (rim_fade > 0.0) c.a *= pow(clamp(abs(dot(normalize(NORMAL), VIEW)), 0.0, 1.0), rim_fade);
	if (cam_fade > 0.0) c.a *= clamp(cam_fade * length(VERTEX), 0.0, 1.0);
	ALBEDO = c.rgb;
	ALPHA = clamp(c.a, 0.0, 1.0);
	{(lit ? "EMISSION = c.rgb * emis;" : "")}
}}";
        if (distort) { blend = "blend_mix"; lit = false; }
        string modes = $"{blend}, depth_draw_never, cull_disabled, shadows_disabled, {(lit ? "diffuse_lambert_wrap, specular_disabled" : "unshaded")}{(mesh ? "" : ", skip_vertex_transform")}";
        string vtx = mesh ? @"
	vec2 uv = UV;
	float frame = floor(INSTANCE_CUSTOM.z);
	float col = mod(frame, sheet.x), row = floor(frame / sheet.x);
	v_uv = ((uv + vec2(col, sheet.y - 1.0 - row)) / sheet) * tex_st.xy + tex_st.zw;
" : @"
	vec3 c = MODEL_MATRIX[3].xyz;
	vec3 axX = MODEL_MATRIX[0].xyz; vec3 axY = MODEL_MATRIX[1].xyz;
	float sx = length(axX), sy = length(axY);
	vec4 cv = VIEW_MATRIX * vec4(c, 1.0);
	float dist = max(-cv.z, 0.05);
	float frac = max(sx, sy) * PROJECTION_MATRIX[1][1] * 0.5 / dist;
	float k = 1.0;
	if (max_screen > 0.0 && frac > max_screen) k = max_screen / frac;
	if (min_screen > 0.0 && frac > 0.0 && frac < min_screen) k = min_screen / frac;
	float fz = INSTANCE_CUSTOM.z;
	float frame = floor(fz + 0.01);
	float fl = floor(fract(fz + 0.01) * 4.0);
	vec2 q = VERTEX.xy + pivot;
	vec2 uv = vec2(UV.x, 1.0 - UV.y);
	if (mod(fl, 2.0) > 0.5) uv.x = 1.0 - uv.x;
	if (fl > 1.5) uv.y = 1.0 - uv.y;
	float a = -INSTANCE_CUSTOM.x;
	vec2 r = vec2(q.x * cos(a) - q.y * sin(a), q.x * sin(a) + q.y * cos(a));
	vec3 vp;
	if (align == 0) vp = cv.xyz + vec3(r.x * sx, r.y * sy, 0.0) * k;
	else if (align == 2) vp = (VIEW_MATRIX * vec4(c + vec3(r.x * sx, 0.0, -r.y * sy) * k, 1.0)).xyz;
	else if (align == 3) { vec3 rt = vec3(INV_VIEW_MATRIX[0].x, 0.0, INV_VIEW_MATRIX[0].z); rt = length(rt) > 1e-4 ? normalize(rt) : vec3(1.0, 0.0, 0.0); vp = (VIEW_MATRIX * vec4(c + (rt * r.x * sx + vec3(0.0, r.y * sy, 0.0)) * k, 1.0)).xyz; }
	else if (align == 4) { vec3 av = (VIEW_MATRIX * vec4(axY, 0.0)).xyz; vec3 side = cross(av, normalize(cv.xyz)); side = length(side) > 1e-5 ? normalize(side) : vec3(1.0, 0.0, 0.0); vp = cv.xyz + side * q.x * sx * k + av * q.y; }
	else vp = (VIEW_MATRIX * vec4(c + (axX / max(sx, 1e-5) * r.x * sx + axY / max(sy, 1e-5) * r.y * sy) * k, 1.0)).xyz;
	VERTEX = vp;
	NORMAL = vec3(0.0, 0.0, 1.0);
	TANGENT = vec3(1.0, 0.0, 0.0);
	BINORMAL = vec3(0.0, 1.0, 0.0);
	float col = mod(frame, sheet.x), row = floor(frame / sheet.x);
	v_uv = ((uv + vec2(col, sheet.y - 1.0 - row)) / sheet) * tex_st.xy + tex_st.zw;
";
        return $@"
shader_type spatial;
render_mode {modes};
uniform sampler2D tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D emap : source_color, hint_default_black, filter_linear_mipmap, repeat_enable;
uniform float emap_scale = 0.0;
uniform vec4 tex_st = vec4(1.0, 1.0, 0.0, 0.0);
uniform vec4 tint : source_color = vec4(1.0);
uniform vec3 bright = vec3(1.0);
uniform bool mono = false;
uniform vec3 emis = vec3(0.0);
uniform vec2 sheet = vec2(1.0);
uniform float max_screen = 0.0;
uniform float min_screen = 0.0;
uniform int align = 0;
uniform vec2 pivot = vec2(0.0);
uniform float inv_fade = 0.0;
uniform float rim_fade = 0.0;
uniform float cam_fade = 0.0;
uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;
varying vec2 v_uv;
void vertex() {{{vtx}}}
{frag}
";
    }

    // ------------------------------------------------------------------ instances
    static Vector3 FxColScale(Basis b) => new(b.X.Length(), b.Y.Length(), b.Z.Length());

    Vector3 FxSysScale(FxMarker m)
    {
        if (m.Spec.ScalingMode == 1)   // Local: only the system's own transform (map scale for a prefab root)
        {
            var n = m.IsRoot && m.Node is MeshInstance3D && m.Node.GetParent() is Node3D p ? p : m.Node;
            return FxColScale(n.Transform.Basis);
        }
        return FxColScale(m.Node.GlobalTransform.Basis);
    }

    bool FxBuild(FxMarker m, bool play) => FxBuild(m, play, false);
    // shot: one-shot playback (FxShot.cs) — non-looping systems emit once per Restart(), over their duration like Unity
    bool FxBuild(FxMarker m, bool play, bool shot)
    {
        m.Spec ??= FxSpecFor(m);
        var s = m.Spec;
        if (!s.Ok || !GodotObject.IsInstanceValid(m.Node) || !m.Node.IsInsideTree()) return false;
        var gx = m.Node.GlobalTransform;
        var basis = gx.Basis.Orthonormalized();
        var sys = FxSysScale(m);
        float uni = (sys.X + sys.Y + sys.Z) / 3f;
        float sizeMul = s.ScalingMode == 2 ? 1f : uni;
        bool local = s.SimSpace == 0;
        var pm = (ShaderMaterial)s.ProcTemplate.Duplicate();
        pm.SetShaderParameter("shape_basis", Basis.Identity.Scaled(sys) * s.ShapeBasis);
        pm.SetShaderParameter("shape_pos", s.ShapePos * sys);
        pm.SetShaderParameter("size_range", new Vector2(s.SizeMin, s.SizeMax) * sizeMul);
        pm.SetShaderParameter("vel_mul", local && s.ScalingMode != 2 ? uni : 1f);
        var grav = new Vector3(0f, -9.81f * s.GravMod, 0f);
        var force = s.ForceWorld ? s.Force : basis * s.Force;   // world space
        var acc = grav + force;
        pm.SetShaderParameter("accel", local ? basis.Transposed() * acc : acc);
        pm.SetShaderParameter("vel_basis", local == s.VelWorld ? (local ? basis.Transposed() : basis) : Basis.Identity);
        float rad = s.Radius0 * System.Math.Max(System.Math.Max(sys.X, sys.Y), System.Math.Max(sys.Z, 1e-3f));
        _fxQuad ??= new QuadMesh { Size = Vector2.One };
        float lifetime = s.Burst ? System.Math.Max(s.LifeMax, s.Duration) : s.LifeMax;
        bool once = shot && !s.Looping;
        int amount = s.Amount; float explo = s.Burst ? 1f : 0f;
        if (once)
        {
            lifetime = System.Math.Max(s.LifeMax, s.Duration);
            if (!s.Burst) { amount = System.Math.Clamp((int)System.Math.Ceiling(s.RateAmount) + s.BurstCount, 1, System.Math.Min(s.MaxParticles, 4000)); explo = s.BurstCount > s.RateAmount ? 1f : System.Math.Clamp(1f - s.Duration / lifetime, 0f, 1f); }
        }
        var gp = new GpuParticles3D
        {
            Name = "FxParticles",
            Amount = System.Math.Max(1, amount),
            Lifetime = lifetime,
            Explosiveness = explo,
            OneShot = once,
            LocalCoords = local,
            ProcessMaterial = pm,
            DrawPass1 = s.DrawMesh ?? _fxQuad,
            MaterialOverride = s.DrawMat,
            Preprocess = once ? 0 : lifetime,
            FixedFps = 30,
            Interpolate = true,
            SpeedScale = play ? 1f : 0f,
            VisibilityAabb = new GAABB(new Vector3(-rad, -rad, -rad), new Vector3(rad, rad, rad) * 2f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            DrawOrder = GpuParticles3D.DrawOrderEnum.ViewDepth,
            Emitting = !once,
        };
        m.Node.AddChild(gp);
        m.ShotBuilt = shot;
        gp.GlobalTransform = new Transform3D(basis, gx.Origin);
        m.Gp = gp; m.BuiltScale = FxColScale(gx.Basis);
        FxSetPlay(m, play);
        if (!play) FxFreezeLater(gp);
        return true;
    }

    // Preprocessing runs on the particles' first update; keep a frozen system running for two frames first.
    readonly List<(GpuParticles3D gp, ulong frame)> _fxFreeze = new();
    void FxFreezeLater(GpuParticles3D gp) { gp.SpeedScale = 1f; _fxFreeze.Add((gp, Engine.GetProcessFrames() + 3)); }

    void FxFree(FxMarker m)
    {
        if (m.Gp != null && GodotObject.IsInstanceValid(m.Gp)) m.Gp.QueueFree();
        m.Gp = null;
        if (m.Playing) { m.Playing = false; _fxPlaying.Remove(m); }
    }

    readonly List<Node3D> _fxSelRoots = new();

    bool FxUnderSelection(Node3D n)
    {
        if (_fxSelRoots.Count > 8) return FxUnderSelSet(n);   // PerfEdit.cs: parent walk + set (was roots × IsAncestorOf)
        foreach (var r in _fxSelRoots) if (GodotObject.IsInstanceValid(r) && (r == n || r.IsAncestorOf(n))) return true;
        return false;
    }

    // Cinematic Mode (CinemaPlay.cs "Animate effects" / "Sound effects"): effects and looping sounds near the camera play
    // as if selected; the nearest FzFxMaxPlay effects / MaxFxSounds sounds, re-picked as the camera moves (BigSelections.cs).
    bool _fxLive, _fxLiveSound, _fxForce;
    const float FxLiveDist = 350f, FxLiveSoundDist = 120f;
    void FxLiveSet(bool fx, bool sound)
    {
        if (fx == _fxLive && sound == _fxLiveSound) return;
        _fxLive = fx; _fxLiveSound = sound; _fxForce = true;
        GD.Print($"[fx] live effects {fx}, sounds {sound}");
    }
    // preview paused (Space): playing effects and sounds hold where they are
    void FxLivePause(bool paused)
    {
        foreach (var m in _fxPlaying) if (m.Gp != null && GodotObject.IsInstanceValid(m.Gp)) m.Gp.SpeedScale = paused ? 0f : 1f;
        foreach (var s in _fxSounds) if (s.Players != null) foreach (var p in s.Players) if (GodotObject.IsInstanceValid(p)) p.StreamPaused = paused;
    }
    bool FxLiveNear(Node3D n, float reach) => _cam != null && n.GlobalPosition.DistanceSquaredTo(_cam.GlobalPosition) < reach * reach;

    // Hook (_Process): lazy frozen snapshots near the camera, playback + sound for the selection.
    void FxTick(float dt)
    {
        LayoutRowTick(); PtkSub("fx.LayoutRow");   // MonumentLayouts.cs
        FzFxRecheck(); PtkSub("fx.FzRecheck");
        for (int i = _fxFreeze.Count - 1; i >= 0; i--)
        {
            var (gp, f) = _fxFreeze[i];
            if (!GodotObject.IsInstanceValid(gp)) { _fxFreeze.RemoveAt(i); continue; }
            if (Engine.GetProcessFrames() < f) continue;
            if (!gp.HasMeta("fx_play")) gp.SpeedScale = 0f;
            _fxFreeze.RemoveAt(i);
        }
        // selection change -> play / freeze
        if (FxSelChanged() || _fxForce)   // PerfEdit.cs: compared in place, no per-frame list
        {
            _fxForce = false;
            FxSelRebuild(); FzFxPlan();   // BigSelections.cs: big selections play only the nearest effects
            FxShotSync();   // FxShot.cs: selected effect prefabs play as one-shot effects
            foreach (var m in _fxMarkers)
            {
                if (!GodotObject.IsInstanceValid(m.Node) || m.Shot != null) continue;
                bool want = _fxEnabled && (_fxSelRoots.Count > 0 || _fxLive) && FzFxWant(m);
                if (want == m.Playing) continue;
                if (want && (m.Gp == null || !GodotObject.IsInstanceValid(m.Gp))) FxBuild(m, true);
                else FxSetPlay(m, want);
            }
            FxSoundSelectionChanged();
        }
        PtkSub("fx.selection");
        // playing systems follow scale edits
        foreach (var m in _fxPlaying.ToArray())
            if (m.Playing && m.Shot == null && m.Gp != null && GodotObject.IsInstanceValid(m.Gp) && GodotObject.IsInstanceValid(m.Node) && m.Node.IsInsideTree()
                && (FxColScale(m.Node.GlobalTransform.Basis) - m.BuiltScale).LengthSquared() > 1e-4f)
            { FxFree(m); FxBuild(m, true); }
        PtkSub("fx.playing"); FxSoundTick(); PtkSub("fx.Sound");
        FxShotTick(dt); PtkSub("fx.Shot");   // FxShot.cs
        if (_cam == null || _fxMarkers.Count == 0) return;
        // round-robin distance scan: build frozen snapshots nearby, free far ones
        var cp = _cam.GlobalPosition;
        double parse0 = _fxParseSw.Elapsed.TotalMilliseconds;
        int budget = FxBuildPerFrame, n2 = SweepCount(_fxMarkers.Count, dt, 1.0, 40, 300);   // BackgroundSaver.cs: a pass a second, whatever the frame rate
        for (int k = 0; k < n2; k++)
        {
            if (_fxScan >= _fxMarkers.Count) _fxScan = 0;
            var m = _fxMarkers[_fxScan];
            if (!GodotObject.IsInstanceValid(m.Node)) { FxFree(m); _fxMarkers[_fxScan] = _fxMarkers[^1]; _fxMarkers.RemoveAt(_fxMarkers.Count - 1); continue; }
            _fxScan++;
            if (m.Playing || m.Shot != null) continue;
            bool inTree = m.Node.IsInsideTree() && m.Node.IsVisibleInTree() && m.Node.GetViewport() == GetViewport();
            if (!_fxEnabled || !inTree) { if (m.Gp != null) FxFree(m); continue; }
            float d = m.Node.GlobalPosition.DistanceTo(cp);
            if (d > FxViewDist + 6000f) { if (m.Gp != null) FxFree(m); continue; }
            if (m.Spec == null)
            {
                if (d > FxViewDist + 2500f) continue;
                bool specCached = m.FBlob != null ? _fxSpecsF.ContainsKey((m.FBlob, m.FPSIdx)) : _fxSpecs.ContainsKey((m.Ps.assetsFile, m.Ps.m_PathID));
                if (!specCached)
                {
                    if (_fxParseSw.Elapsed.TotalMilliseconds - parse0 > 3.0) continue;   // ~3 ms of ParticleSystem parsing per frame
                }
                m.Spec = FxSpecFor(m);
            }
            if (!m.Spec.Ok) continue;
            float reach = FxViewDist + m.Spec.Radius0 * FxColScale(m.Node.GlobalTransform.Basis).Length() * 0.58f;
            if (m.Gp == null && d < reach && budget > 0) { budget--; FxBuild(m, false); }
            else if (m.Gp != null && d > reach * 1.25f) FxFree(m);
        }
    }

    readonly List<FxMarker> _fxPlaying = new();
    void FxSetPlay(FxMarker m, bool play)
    {
        if (play && !m.Playing) _fxPlaying.Add(m); else if (!play && m.Playing) _fxPlaying.Remove(m);
        m.Playing = play;
        if (m.Gp == null || !GodotObject.IsInstanceValid(m.Gp)) return;
        m.Gp.SpeedScale = play ? 1f : 0f;
        if (play) m.Gp.SetMeta("fx_play", true); else if (m.Gp.HasMeta("fx_play")) m.Gp.RemoveMeta("fx_play");
    }

    // View ▸ Overlays ▸ Effects (particles + sounds) toggle (Menus.cs).
    public void SetEffectsEnabled(bool on)
    {
        _fxEnabled = on;
        if (!on) foreach (var m in _fxMarkers) FxFree(m);
        _fxSelRoots.Clear();   // re-evaluate playback next frame
        FxSoundStopAll();
        GD.Print($"[fx] effects {(on ? "on" : "off")}");
    }




    // Place a prefab as a new (undoable) instance at Godot (x,z) on the terrain, optionally scaled, and select it.
    public string DebugFxPlace(string path, float x, float z, float scale = 1f, bool select = true)
    {
        var go = ResolveDataGo(path);
        if (go == null) return "[fx] unresolved " + path;
        var xf = new Transform3D(Basis.Identity.Scaled(Vector3.One * scale), new Vector3(x, SampleTerrain(x, z), z));
        var node = PlacePrefabXf(go, path, xf);
        if (node == null) return "[fx] build failed";
        world.AddChild(node);
        uint id = pool.TryGetId(path) ?? 0u;
        var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(ins); _newPlacements.Add(path);
        Push(new PlaceOp(this, ins, world));
        if (select) Select(ins); else Select(null);
        return $"[fx] placed {System.IO.Path.GetFileName(path)} at ({x:F0},{node.GlobalPosition.Y:F0},{z:F0}) scale={scale}";
    }
}
