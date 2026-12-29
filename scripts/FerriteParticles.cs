using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System.Collections;
using System.Globalization;
using System.Text;

namespace RustBuild;

// Ferrite particle bridge: cooked ParticleSystem (classId 198) / ParticleSystemRenderer (199)
// components are Unity-serialized — the modules are nested maps, MinMaxCurve/MinMaxGradient/
// AnimationCurve/Gradient keep their Unity shapes — so the whole FxSpec parser (ParticleFx.cs)
// is reused through a cooked-field -> IDictionary projection. Only the resolution seams differ:
// materials parse from cooked .mat objects (FerriteMatFx), meshes/textures go through the ferrite
// bridge, the blend fix uses the SOURCE texture format for the no-alpha signal (ferrite decodes to
// RGBA8, losing the DXT1 detection) instead of Unity texture-pixel border analysis, and the heat-
// shimmer distortion material is not ported (shimmer sprites draw as plain sprites).
public partial class Main
{
    readonly Dictionary<(PinnedBlob, int), FxSpec> _fxSpecsF = new();
    readonly Dictionary<string, FerriteMatFx> _fxMatCache = new();

    sealed class FerriteMatFx
    {
        public string Name = "";
        public readonly Dictionary<string, float> Floats = new(System.StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, Color> Colors = new(System.StringComparer.OrdinalIgnoreCase);
        public AssetGuid TexGuid;
        public bool HasTex, EmisOnly;
        public AssetGuid EmisTex;   // _EmissionMap, also when there is a _MainTex
        public Vector2 TexScale = Vector2.One, TexOffset = Vector2.Zero;
        public int CustomQueue;
        public readonly List<string> Keywords = new();
    }

    // ---- projection (cooked fields -> AssetStudio ToType()-shaped dictionaries) ----

    // A component's field block is a map: project it directly (the top-level entry of FerriteDictValue).
    static unsafe IDictionary FerriteBlockDict(CookedAsset ca, CookedBlock block, int depth)
    {
        if (depth > 8) return null;
        var d = new Dictionary<string, object>();
        for (int i = 0; i < block.Count; i++)
            d[Encoding.UTF8.GetString(block.KeyAt(i).ToArray())] = FerriteDictValue(ca, block[i], depth + 1);
        return d;
    }

    // Maps -> IDictionary, lists -> IList, numbers boxed by form (Int32/UInt32/Single/... -> double,
    // numeric-form strings parsed), other strings raw, refs -> null (the resolution seams read the raw
    // fields instead). Vector forms whose block has no x/y/z keys get positional component names.
    static unsafe object FerriteDictValue(CookedAsset ca, CookedValueRef v, int depth)
    {
        if (depth > 8) return null;
        switch (v.Kind)
        {
            case CookedValueKind.Map:
                if (!v.TryGetBlock(out var mb)) return null;
                var d = new Dictionary<string, object>();
                for (int i = 0; i < mb.Count; i++)
                    d[Encoding.UTF8.GetString(mb.KeyAt(i).ToArray())] = FerriteDictValue(ca, mb[i], depth + 1);
                if (d.Count == 0 && v.Form is CookedValueForm.Vector2 or CookedValueForm.Vector3 or CookedValueForm.Vector4 or CookedValueForm.Color
                    && v.TryGetBlock(out var vb))
                {
                    string[] names = v.Form == CookedValueForm.Vector2 ? new[] { "x", "y" }
                        : v.Form == CookedValueForm.Color ? new[] { "r", "g", "b", "a" }
                        : v.Form == CookedValueForm.Vector4 ? new[] { "x", "y", "z", "w" }
                        : new[] { "x", "y", "z" };
                    for (int i = 0; i < names.Length && i < vb.Count; i++) d[names[i]] = FerriteNumObject(ca, vb[i]);
                }
                return d;
            case CookedValueKind.List:
                if (!v.TryGetBlock(out var lb)) return null;
                var l = new List<object>(lb.Count);
                for (int i = 0; i < lb.Count; i++) l.Add(FerriteDictValue(ca, lb[i], depth + 1));
                return l;
            case CookedValueKind.String:
                return FerriteStringObject(ca, v);
            default:
                return FerriteNumObject(ca, v);
        }
    }

    static unsafe object FerriteNumObject(CookedAsset ca, CookedValueRef v)
    {
        if (CookedNumbers.IsNumber(v.Form)) return (double)CookedNumbers.Single(in v.Record);
        if (v.Kind == CookedValueKind.String)
        {
            var t = v.Text;
            if (t.IsEmpty) return 0d;
            string s = Encoding.UTF8.GetString(t.ToArray());
            if (v.Form is CookedValueForm.Int32 or CookedValueForm.UInt32 or CookedValueForm.Single or CookedValueForm.ExactSingle
                && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) return dv;
            return s;
        }
        return null;
    }

    static unsafe object FerriteStringObject(CookedAsset ca, CookedValueRef v)
    {
        var t = v.Text;
        if (t.IsEmpty) return "";
        string s = Encoding.UTF8.GetString(t.ToArray());
        if (v.Form is CookedValueForm.Int32 or CookedValueForm.UInt32 or CookedValueForm.Single or CookedValueForm.ExactSingle
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) return dv;
        return s;
    }

    // ---- material (cooked .mat -> the fields FxDrawMaterial reads) ----

    unsafe FerriteMatFx ParseFerriteMatFx(AssetGuid guid)
    {
        if (guid.IsEmpty) return null;
        string key = guid.ToString();
        if (_fxMatCache.TryGetValue(key, out var cached)) return cached;
        FerriteMatFx mat = null;
        var blob = FerriteBlobByGuid(guid);
        if (blob != null && CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca))
            for (int o = 0; o < ca.ObjectCount; o++)
            {
                if (ca.Object(o).ClassId != 21) continue;   // Unity Material
                mat = ParseFerriteMatFxObj(ca, o);
                break;
            }
        _fxMatCache[key] = mat;
        return mat;
    }

    unsafe FerriteMatFx ParseFerriteMatFxObj(CookedAsset ca, int matObj)
    {
        var mat = new FerriteMatFx();
        var fields = ca.FieldsOf(matObj);
        mat.Name = FerriteText(ca, fields, "m_Name"u8);
        if (fields.TryGet("m_CustomRenderQueue"u8, out var cq) && FerriteInt(cq, out int q)) mat.CustomQueue = q;
        if (fields.TryGet("m_ValidKeywords"u8, out var kwV) && kwV.Kind == CookedValueKind.List && kwV.TryGetBlock(out var kws))
            for (int i = 0; i < kws.Count; i++)
            {
                var kv = kws[i];
                if (kv.Kind == CookedValueKind.String && kv.StringIndex >= 0)
                    mat.Keywords.Add(Encoding.UTF8.GetString(ca.String(kv.StringIndex).ToArray()));
            }
        if (!fields.TryGet("m_SavedProperties"u8, out var sv) || !sv.TryGetBlock(out var sp)) return mat;
        if (sp.TryGet("m_Floats"u8, out var floatsV) && floatsV.TryGetBlock(out var floats))
            for (int i = 0; i < floats.Count; i++)
            {
                if (!floats[i].TryGetBlock(out var em) || em.Count == 0) continue;
                string fk = Encoding.UTF8.GetString(em.KeyAt(0).ToArray());
                if (FerriteSingle(em[0], out float fv)) mat.Floats[fk] = fv;
            }
        if (sp.TryGet("m_Colors"u8, out var colsV) && colsV.TryGetBlock(out var cols))
            for (int i = 0; i < cols.Count; i++)
            {
                if (!cols[i].TryGetBlock(out var em) || em.Count == 0) continue;
                string ck = Encoding.UTF8.GetString(em.KeyAt(0).ToArray());
                if (FerriteVec4(em[0], out float r, out float g, out float b, out float a)) mat.Colors[ck] = new Color(r, g, b, a > 0f ? a : 1f);
            }
        // texture slots by GetMaterial's albedo ranks; _EmissionMap only when no albedo slot has a texture (emisOnly)
        if (sp.TryGet("m_TexEnvs"u8, out var texsV) && texsV.TryGetBlock(out var texEnvs))
        {
            float bestRank = -1f;
            for (int i = 0; i < texEnvs.Count; i++)
            {
                if (!texEnvs[i].TryGetBlock(out var em) || em.Count == 0) continue;
                string k = Encoding.UTF8.GetString(em.KeyAt(0).ToArray()).ToLowerInvariant();
                float rank = k switch { "_maintex" => 3f, "_basemap" => 2.5f, "_basecolormap" => 2f, "_emissionmap" => 1f, _ => -1f };
                if (rank <= bestRank && rank != 1f) continue;
                var env = em[0];
                if (!env.TryGetBlock(out var envMap)) continue;
                if (!envMap.TryGet("m_Texture"u8, out var tv) || tv.Kind != CookedValueKind.Ref
                    || !tv.TryGetReference(out _, out var tg, out _) || tg.IsEmpty) continue;
                if (rank == 1f) mat.EmisTex = tg;
                if (rank <= bestRank) continue;
                bestRank = rank;
                mat.TexGuid = tg; mat.HasTex = true; mat.EmisOnly = k == "_emissionmap";
                if (envMap.TryGet("m_Scale"u8, out var scv)) FerriteVec2(scv, out mat.TexScale);
                if (envMap.TryGet("m_Offset"u8, out var ovv)) FerriteVec2(ovv, out mat.TexOffset);
            }
        }
        return mat;
    }

    static float MatFloatF(FerriteMatFx mat, string key, float def)
        => mat != null && mat.Floats.TryGetValue(key, out float f) ? f : def;

    static bool MatColorF(FerriteMatFx mat, string key, out Color c)
    {
        c = Colors.White;
        return mat != null && mat.Colors.TryGetValue(key, out c);
    }

    // ---- spec (FxParse parity with ferrite resolution seams) ----

    // Markers read their prefab's file now and then (main thread). Once the load has let the files go, only the last few read
    // again are kept (one prefab's effects are read one after the other).
    readonly Queue<PinnedBlob> _fMarkerBlobs = new();
    void FerriteMarkerBlobDone(PinnedBlob b)
    {
        if (b == null || !b.Released || _fMarkerBlobs.Contains(b)) return;
        _fMarkerBlobs.Enqueue(b);
        while (_fMarkerBlobs.Count > 8) _fMarkerBlobs.Dequeue().Dispose();
    }

    unsafe FxSpec FxSpecForFerrite(FxMarker m)
    {
        var key = (m.FBlob, m.FPSIdx);
        if (_fxSpecsF.TryGetValue(key, out var s)) return s;
        s = new FxSpec();
        try
        {
            if (!CookedAsset.TryOpen(m.FBlob.Pointer, m.FBlob.Length, out CookedAsset ca)) { s.Why = "no cooked asset"; return _fxSpecsF[key] = s; }
            FxParseFerrite(s, ca, m);
        }
        catch (System.Exception ex) { s.Ok = false; s.Why = "parse: " + ex.Message; }
        FerriteMarkerBlobDone(m.FBlob);
        return _fxSpecsF[key] = s;
    }

    unsafe void FxParseFerrite(FxSpec s, CookedAsset ca, FxMarker m)
    {
        var psf = ca.FieldsOf(m.FPSIdx);
        var rf = ca.FieldsOf(m.FPSRIdx);
        var ps = FerriteBlockDict(ca, psf, 0);
        var r = FerriteBlockDict(ca, rf, 0);
        if (ps == null || r == null) { s.Why = "no fields"; return; }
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
        if (FxB(init, "randomizeRotationDirection") || FxF(init, "randomizeRotationDirection") > 0.5f) { float mx = System.Math.Max(System.Math.Abs(s.RotMin), System.Math.Abs(s.RotMax)); s.RotMin = -mx; s.RotMax = mx; }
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
        if (rate * s.LifeMax >= 1f) s.Amount = (int)System.Math.Ceiling(rate * s.LifeMax) + burst;
        else if (burst > 0) { s.Amount = burst; s.Burst = true; }
        s.Amount = System.Math.Min(s.Amount, System.Math.Min(s.MaxParticles, 4000));
        s.RateAmount = rate * s.Duration; s.BurstCount = burst;
        if (s.Amount <= 0 && FxB(em, "enabled") && !s.Looping && s.MaxParticles > 0)
        {
            s.Amount = System.Math.Clamp(s.MaxParticles, 1, 24); s.Burst = true; s.ScriptEmit = true;
        }
        if (s.Amount <= 0) { s.Why = "emits nothing"; return; }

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
            if (s.Shape is 6 or 13 or 14) FxMeshPointsFerrite(s, ca, m.FPSIdx);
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

        // material (raw m_Materials refs -> cooked .mat)
        FerriteMatFx mat = null;
        if (rf.TryGet("m_Materials"u8, out var matsV) && matsV.TryGetBlock(out var mats))
            for (int i = 0; i < mats.Count; i++)
            {
                if (!FerriteTryRef(mats[i], out var guid, out _)) continue;
                mat = ParseFerriteMatFx(guid);
                if (mat != null) break;
            }
        if (mat == null) { s.Why = "no material"; return; }
        s.Distort = false;   // heat-shimmer distortion material not ported for ferrite
        // mesh draw (Align 6): raw m_Mesh ref -> ferrite mesh
        if (s.Align == 6)
        {
            if (rf.TryGet("m_Mesh"u8, out var mv) && FerriteTryRef(mv, out var mguid, out var mfid))
            {
                s.DrawMesh = GetFerriteMesh(mguid, mfid);
            }
            if (s.DrawMesh == null || s.DrawMesh.GetSurfaceCount() == 0) { s.Align = 0; s.DrawMesh = null; }
        }
        bool noAlpha = mat.HasTex && FerriteTexSourceNoAlpha(mat.TexGuid);
        s.DrawMat = FxDrawMaterialF(s, mat, noAlpha);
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

    // Mesh shapes: vertices of the emitting mesh (UNITY space — the ferrite mesh raw is z-flipped to
    // Godot space, so z is negated back), relative to the particle system.
    unsafe void FxMeshPointsFerrite(FxSpec s, CookedAsset ca, int psIdx)
    {
        var psf = ca.FieldsOf(psIdx);
        if (!psf.TryGet("ShapeModule"u8, out var shV) || shV.Kind != CookedValueKind.Map || !shV.TryGetBlock(out var shB)) return;
        if (!shB.TryGet("m_Mesh"u8, out var mv) || !FerriteTryRef(mv, out var mguid, out var mfid)) return;
        var raw = GetFerriteMeshRaw(mguid, mfid);
        if (raw?.Pos == null || raw.Pos.Length == 0) return;
        var pts = raw.Pos;
        int n = System.Math.Min(pts.Length, 4096), w = System.Math.Min(n, 1024), h = (n + w - 1) / w;
        var img = Image.CreateEmpty(w, h, false, Image.Format.Rgbf);
        for (int i = 0; i < n; i++)
        {
            var p = pts[(int)((long)i * pts.Length / n)];
            img.SetPixel(i % w, i / w, new Color(p.X, p.Y, -p.Z));   // Godot -> Unity space
        }
        s.MeshPts = img; s.MeshPtCount = n;
    }

    // ---- draw material (FxDrawMaterial parity over FerriteMatFx) ----

    ShaderMaterial FxDrawMaterialF(FxSpec s, FerriteMatFx um, bool noAlpha)
    {
        float src = MatFloatF(um, "_SrcBlend", 5f), dst = MatFloatF(um, "_DstBlend", 10f);
        bool zwrite = MatFloatF(um, "_ZWrite", 0f) > 0.5f;
        bool hasTint = MatColorF(um, "_TintColor", out var tint);
        string blend = "blend_mix";
        if (src == 1f && dst == 1f || src == 5f && dst == 1f) blend = "blend_add";
        else if (src == 1f && dst == 10f) blend = hasTint && !zwrite ? "blend_add" : "blend_premul_alpha";
        else if (src == 2f && dst == 0f || src == 0f && dst == 3f) blend = "blend_mul";
        bool Kw(string k) => um.Keywords.Exists(x => x.Equals(k, System.StringComparison.OrdinalIgnoreCase));
        Godot.Texture2D tex = um.HasTex ? GetFerriteTexture(um.TexGuid, false) : null;
        Vector4 st = new(um.TexScale.X, um.TexScale.Y, um.TexOffset.X, um.TexOffset.Y);
        bool emisOnly = um.EmisOnly;
        if ((emisOnly || noAlpha) && blend != "blend_mul") blend = "blend_add";
        if (!emisOnly) blend = FxBlendFixF(blend, s, um, noAlpha);   // DistortionParticles.cs: black-background sprites additive, mesh debris opaque
        s.BlendUsed = blend;
        bool lit = Kw("_DIRECTIONALLIGHT_ON") && blend != "blend_add";
        bool mesh = s.Align == 6;
        string key = blend + (lit ? "_lit" : "_unlit") + (mesh ? "_mesh" : "");
        if (!_fxDrawShaders.TryGetValue(key, out var shader))
            _fxDrawShaders[key] = shader = new Godot.Shader { Code = FxDrawCode(blend, lit, mesh) };
        var m = new ShaderMaterial { Shader = shader };
        s.MatName = um.Name ?? ""; s.TexFallback = tex == null;
        if (tex == null) { var w = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8); w.Fill(Colors.White); tex = ImageTexture.CreateFromImage(w); }
        m.SetShaderParameter("tex", tex);
        m.SetShaderParameter("tex_st", st);
        if (!emisOnly && !lit && !um.EmisTex.IsEmpty && Kw("_USEEMISSIONSCALESTREAM_ON") && GetFerriteTexture(um.EmisTex, false) is { } emTex)   // explosions, as in FxDrawMaterial
        { m.SetShaderParameter("emap", emTex); m.SetShaderParameter("emap_scale", MatFloatF(um, "_EmissionScale", 1f)); }
        MatColorF(um, "_Color", out var basec);
        hasTint = MatColorF(um, "_TintColor", out tint);
        // legacy particle shaders (default _TintColor 0.5 grey) double the tint; Rust's own particle shaders don't
        float tk = hasTint && System.Math.Max(tint.R, System.Math.Max(tint.G, tint.B)) <= 0.51f ? 2f : 1f, ta = hasTint && tint.A <= 0.51f ? 2f : 1f;
        var tc = hasTint ? new Color(tint.R * tk, tint.G * tk, tint.B * tk, tint.A * ta) : Colors.White;
        m.SetShaderParameter("tint", new Color(basec.R * tc.R, basec.G * tc.G, basec.B * tc.B, basec.A * tc.A));
        float mult = MatFloatF(um, "_ColorMultiplier", 1f);
        MatColorF(um, "_EmisColor", out var emis); if (!MatColorF(um, "_EmisColor", out _)) emis = Colors.Black;
        float emisMax = System.Math.Max(emis.R, System.Math.Max(emis.G, emis.B)) * mult;
        if (lit) m.SetShaderParameter("emis", new Vector3(emis.R, emis.G, emis.B));
        else
        {
            // unlit fire/glow shaders multiply by an HDR _EmissionColor (fire: 8, 4.1, 2.9); otherwise _EmisColor x _ColorMultiplier
            MatColorF(um, "_EmissionColor", out var ec); if (!MatColorF(um, "_EmissionColor", out _)) ec = Colors.Black;
            var ecMax = System.Math.Max(ec.R, System.Math.Max(ec.G, ec.B));
            var b3 = ecMax > 1f ? new Vector3(ec.R, ec.G, ec.B) : Vector3.One * System.Math.Max(1f, emisMax);
            m.SetShaderParameter("bright", new Vector3(System.Math.Clamp(b3.X, 0.05f, 8f), System.Math.Clamp(b3.Y, 0.05f, 8f), System.Math.Clamp(b3.Z, 0.05f, 8f)));
        }
        m.SetShaderParameter("mono", false);   // ferrite gpu-textures decode to RGBA8 (no single-channel formats)
        // soft particles: Unity's saturate(_InvFade * depth gap) hides ground fog seen from above (InvFade 0.01-0.05 = 20-100 m
        // fade), so the editor fades over at most 2 m — still no hard terrain intersections
        m.SetShaderParameter("inv_fade", Kw("_ALLOWSOFTPARTICLES_ON") || MatFloatF(um, "_AllowSoftParticles", 0f) > 0.5f ? System.Math.Max(MatFloatF(um, "_InvFade", 1f), mesh && Kw("_REVFRESNELOPACITY_ON") ? 0f : 0.5f) : 0f);   // (fog walls: many sheets over each other, solid white with the short fade)
        m.SetShaderParameter("sheet", s.Sheet);
        if (mesh)
        {
            // fog walls: each sheet fades out as it is seen from its edge, and close to the camera
            m.SetShaderParameter("rim_fade", Kw("_REVFRESNELOPACITY_ON") ? System.Math.Clamp(MatFloatF(um, "_RevFresnelOpacityPower", 1f), 0.1f, 16f) : 0f);
            m.SetShaderParameter("cam_fade", Kw("_FADETOCAMERA_ON") ? MatFloatF(um, "_CameraInvFade", 0f) : 0f);
        }
        m.SetShaderParameter("max_screen", s.MaxScreen);
        m.SetShaderParameter("min_screen", s.MinScreen);
        m.SetShaderParameter("align", s.Align);
        m.SetShaderParameter("pivot", s.Pivot);
        // one above the water (0): the ocean is one huge mesh that sorts as nearer than a far smoke column or fog bank and, drawn
        // after it without the smoke in its screen copy, wiped it out wherever water was behind it
        int prio = System.Math.Clamp((um.CustomQueue > 0 ? um.CustomQueue - 3000 : 0) / 10, -100, 99);
        m.RenderPriority = prio >= 0 ? prio + 1 : prio;
        return m;
    }

    static bool FxIsDistortionF(FerriteMatFx mat)
    {
        if (mat == null || !DistortionParticlesFxOn) return false;
        string n = mat.Name ?? "";
        return DistortNames.Any(k => n.Contains(k, System.StringComparison.OrdinalIgnoreCase));
    }

    // FxBlendFix parity: the mesh-albedo name rule, then the black-border analysis on a small CPU decode of the sprite
    // (FerriteSmallImage: same swizzled colour as the GPU texture). Opaque black borders = a sprite made for additive
    // drawing, whatever the material's blend floats say; 1-bit / channel-only source formats count as no-alpha too.
    readonly System.Collections.Generic.Dictionary<AssetGuid, (float a, float rgb)> _fxBorderF = new();
    string FxBlendFixF(string blend, FxSpec s, FerriteMatFx um, bool noAlpha)
    {
        if (!um.HasTex || !DistortionParticlesFxOn) return blend;
        string texName = FerriteAssetBaseName(um.TexGuid) ?? "";
        bool meshAlbedo = s.Align == 6 && texName.EndsWith("_bc", System.StringComparison.OrdinalIgnoreCase);
        if (meshAlbedo) return blend == "blend_add" && noAlpha ? "blend_mix" : blend;
        if (blend is not ("blend_mix" or "blend_premul_alpha")) return blend;
        if (noAlpha) return "blend_add";
        if (!_fxBorderF.TryGetValue(um.TexGuid, out var b)) _fxBorderF[um.TexGuid] = b = FerriteSpriteBorder(um.TexGuid);
        return b.a > 0.9f && b.rgb >= 0f && b.rgb < 0.35f ? "blend_add" : blend;
    }

    static (float a, float rgb) FerriteSpriteBorder(AssetGuid g)
    {
        try
        {
            var img = FerriteSmallImage(g, 64);   // FerriteAssets.cs
            if (img == null) return (-1, -1);
            int w = img.GetWidth(), h = img.GetHeight();
            double a = 0, c = 0; int n = 0;
            for (int x = 0; x < w; x++) foreach (int y in new[] { 0, h - 1 }) { var p = img.GetPixel(x, y); a += p.A; c += System.Math.Max(p.R, System.Math.Max(p.G, p.B)); n++; }
            for (int y = 1; y < h - 1; y++) foreach (int x in new[] { 0, w - 1 }) { var p = img.GetPixel(x, y); a += p.A; c += System.Math.Max(p.R, System.Math.Max(p.G, p.B)); n++; }
            return n == 0 ? (-1, -1) : ((float)(a / n), (float)(c / n));
        }
        catch { return (-1, -1); }
    }

    // 1-bit / channel-only source formats have no meaningful alpha (the Unity noAlpha list).
    unsafe bool FerriteTexSourceNoAlpha(AssetGuid guid)
    {
        var blob = FerriteBlobByGuid(guid);
        if (blob == null) return false;
        if (!CookedGpuTexture.TryOpen(blob.Pointer, blob.Length, out CookedGpuTexture t)) return false;
        return t.Format is GpuPixelFormat.Bc1Rgb or GpuPixelFormat.Bc4 or GpuPixelFormat.Bc5 || t.Header.SwizzleA == GpuSwizzle.One;   // opaque-cooked (Unity RGB24 / DXT1 without alpha)
    }

    string FerriteAssetBaseName(AssetGuid guid)
    {
        string p = FerritePathByGuid(guid);
        return string.IsNullOrEmpty(p) ? null : System.IO.Path.GetFileNameWithoutExtension(p);
    }
}