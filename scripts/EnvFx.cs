using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Specialized;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;
using GTransform = Godot.Transform3D;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Environment volumes + underwater, seen from the camera like the game's MainCamera:
//  • EnvironmentVolume components (Type flags read from the bundles; EnvironmentVolumeTrigger / TerrainCollisionTrigger /
//    WaterVisibilityTrigger without one get the Underground volume their Awake adds) darken the ambient light with the
//    multipliers of the client's EnvironmentVolumePropertiesCollection "Environment Properties" (content.bundle, referenced
//    by MainCamera: Underground 0.03, Building 0.5, Submarine 0.4, BuildingDark 0.35, BuildingVeryDark 0.15, lowest wins;
//    Underground is 0.25 here: the monuments' own lamps, which light tunnels and labs in the game, are not lit in the editor);
//    NoSunlight / TrainTunnels switch the sun off (EnvironmentVolume.CacheVolumeProperties). Type 0 / Outdoor
//    (terrain_trigger_noenv, water_trigger_noenv) change nothing. Fades at TransitionSpeed 0.4/s in play mode.
//  • Under the drawn water (ocean topology at y = 0, flattened lakes, river meshes, prefab WaterBody pools) the camera gets
//    the underwater look: OceanOverrides lighting/colour curves by depth, dense blue-green fog, a tint/wiggle overlay
//    and muffled sound. Inside a WaterVisibilityTrigger / WaterCullingVolume (water_trigger, underwater labs, …) — camera
//    or, in play mode, the player's body — there is no underwater effect.
// View ▸ Overlays ▸ Environment Volume Effects / Underwater Effect (prefs [view]).
public partial class Main
{
    static readonly (int type, float mul)[] EnvAmbientMul = { (1, 0.25f), (2, 0.5f), (16, 1f), (128, 0.4f), (256, 0.35f), (512, 0.15f) };
    static readonly (int type, float mul)[] EnvReflectMul = { (1, 0.5f), (128, 0.25f) };   // ReflectionMultipliers (others 1)
    const int EnvNoSun = 0x400 | 0x20;   // NoSunlight | TrainTunnels
    const int EnvDryMask = 0x1 | 0x20 | 0x40;   // Underground | TrainTunnels | UnderwaterLab: no underwater effect inside
    const float EnvTransitionSpeed = 0.4f;
    static readonly Color OceanLightColor = new(0.0288f, 0.3665f, 0.5765f);   // OceanOverrides.LightColor
    const float UnderwaterFogDensity = 0.075f;

    sealed class EnvGo { public int Type; public bool HasEnv, Water, Sphere; public Vector3 C, S; }
    sealed class EnvVol { public Node3D Host; public GTransform Local = GTransform.Identity; public EnvGo G; public Vector3 WC; public float WR; public GTransform Inv; public bool Live, Dead, UnderWorld; public int Checks; }
    readonly Dictionary<(SerializedFile, long), EnvGo> _envGoCache = new();
    readonly List<EnvVol> _envVols = new(), _envNear = new();
    readonly HashSet<Node3D> _envHosts = new();
    readonly Dictionary<Godot.Mesh, TriangleMesh> _envTri = new();
    bool _envVolFx = true, _underwaterFx = true;
    int _envSlice, _envInstCount = -1, _envFlags;
    double _envNearT;
    bool _envSnap, _envWaterTrig;
    float _efAmb = 1f, _efSun = 1f, _efRefl = 1f, _efUw, _efDepth;
    Godot.Environment.ReflectionSource _envBaseRefl = Godot.Environment.ReflectionSource.Bg;
    float _envBaseSkyAmb = 1f;
    string _efWaterKind;
    float[] _envInlandSurf;   // WaterFixes hook: inland water surface per topology texel (before the +0.25 m offset)
    bool _envBaseOk; float _envBaseSunE, _envBaseAmbE, _envBaseFogD, _envBaseSky; Color _envBaseSunC, _envBaseFogC;
    (float, float, float, float, float, float, Color, Color) _envApplied;
    CanvasLayer _uwLayer; ColorRect _uwRect; ShaderMaterial _uwMat;
    int _uwLowPass = -1;

    void LoadPrefsEnvFx(ConfigFile cf)
    {
        _envVolFx = (bool)cf.GetValue("view", "envVolumes", true);
        _underwaterFx = (bool)cf.GetValue("view", "underwater", true);
        _gizmosShown = (bool)cf.GetValue("view", "showGizmos", true);
        LoadPrefsView(cf);   // HideTriggers.cs
        LoadPrefsStamp(cf);   // MeshStamp.cs
    }
    void SavePrefsEnvFx(ConfigFile cf)
    {
        cf.SetValue("view", "envVolumes", _envVolFx);
        cf.SetValue("view", "underwater", _underwaterFx);
        cf.SetValue("view", "showGizmos", _gizmosShown);
        SavePrefsView(cf);   // HideTriggers.cs
        SavePrefsStamp(cf);   // MeshStamp.cs
    }

    public void SetEnvVolumeFx(bool on) { _envVolFx = on; _envSnap = true; SavePrefs(); GD.Print($"[envfx] environment volumes {(on ? "ON" : "OFF")}"); }
    public void SetUnderwaterFx(bool on) { _underwaterFx = on; _envSnap = true; SavePrefs(); GD.Print($"[envfx] underwater {(on ? "ON" : "OFF")}"); }

    // PlayTagGo hook (every built GameObject)
    void EnvTagGo(GameObject go, Node3D host)
    {
        if (host == null || go?.m_Components == null) return;
        var g = EnvGoOf(go);
        if (g == null) return;
        _envVols.Add(new EnvVol { Host = host, G = g });
        _envHosts.Add(host);
    }

    EnvGo EnvGoOf(GameObject go)
    {
        var key = (go.assetsFile, go.m_PathID);
        if (_envGoCache.TryGetValue(key, out var g)) return g;
        g = null;
        OrderedDictionary ev = null, trig = null; bool hasTrig = false, water = false, cull = false;
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
            if (mb.m_Enabled == 0) continue;   // disabled volume: its trigger is off
            switch (ms.m_ClassName)
            {
                case "EnvironmentVolume": try { ev = mb.ToType(); } catch { } break;
                case "TerrainCollisionTrigger": case "EnvironmentVolumeTrigger": hasTrig = true; if (trig == null) try { trig = mb.ToType(); } catch { } break;
                case "WaterVisibilityTrigger": hasTrig = water = true; try { trig = mb.ToType(); } catch { } break;
                case "WaterCullingVolume": cull = true; break;
            }
        }
        if (ev != null || hasTrig || cull)
        {
            g = new EnvGo { Water = water || cull };
            if (ev != null) { g.HasEnv = true; g.Type = ev.Contains("Type") ? Convert.ToInt32(ev["Type"]) : 1; }
            else if (hasTrig) { g.HasEnv = true; g.Type = 1; }   // EnvironmentVolumeTrigger.Awake: AddComponent<EnvironmentVolume>() → Type = Underground
            var src = ev ?? trig;
            g.C = src != null && src.Contains("Center") ? VolVec3(src["Center"]) : Vector3.Zero; g.C.Z = -g.C.Z;
            g.S = src != null && src.Contains("Size") ? VolVec3(src["Size"]).Abs() : Vector3.One;
            // EnvironmentVolume.UpdateTrigger: the GameObject's first collider is the trigger (a box gets Center/Size)
            var key2 = (go.assetsFile, go.m_PathID);
            if (!_colTemplates.TryGetValue(key2, out var cols)) _colTemplates[key2] = cols = ReadColliderTemplates(go);
            if (cols.Count > 0 && cols[0].Kind == 1) { g.Sphere = true; g.C = cols[0].Center; g.S = cols[0].Size; }
            if (g.S.X <= 0f || g.S.Y <= 0f || g.S.Z <= 0f) g.S = Vector3.One;
        }
        return _envGoCache[key] = g;
    }

    static float EnvAmbientOf(int flags)
    {
        float m = 1f;
        foreach (var (t, v) in EnvAmbientMul) if ((flags & t) != 0) m = Mathf.Min(m, v);
        return m;
    }

    // Modding volume prefabs placed without a prefab build (PlaceVolume: bare unit cube) get their volumes from the prefab.
    void EnvRegisterVolumePrefabs()
    {
        if (bundles == null) return;
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node) || _envHosts.Contains(ins.Node)) continue;
            string path = PathOf(ins);
            if (!IsTriggerVolume(path)) continue;
            _envHosts.Add(ins.Node);
            GameObject root = null;
            try { root = ResolveDataGo(path); } catch { }
            if (root == null) continue;
            void Walk(GameObject g, GTransform acc, int depth)
            {
                g.EnsureLinks();   // shim GameObjects (Ferrite) fill their transform / children here
                var e = EnvGoOf(g);
                if (e != null) _envVols.Add(new EnvVol { Host = ins.Node, Local = acc, G = e });
                if (depth > 6 || g.m_Transform?.m_Children == null) return;
                foreach (var cr in g.m_Transform.m_Children)
                    if (cr.TryGet(out Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && cg.m_IsActive)
                        Walk(cg, acc * LocalTransform(ct), depth + 1);
            }
            Walk(root, GTransform.Identity, 0);
        }
    }

    void EnvVolWorld(EnvVol v)
    {
        if (!GodotObject.IsInstanceValid(v.Host)) { v.Dead = true; v.Live = false; return; }
        if (!v.Host.IsInsideTree()) { v.Live = false; return; }
        if (!v.UnderWorld)
        {
            if (world == null || !world.IsAncestorOf(v.Host)) { v.Live = false; if (++v.Checks > 3) v.Dead = true; return; }   // previews / ghosts
            v.UnderWorld = true;
        }
        v.Live = v.Host.IsInsideTree() && v.Host.IsVisibleInTree();   // deleted prefabs leave the tree (kept for undo)
        if (!v.Live) return;
        var xf = v.Host.GlobalTransform * v.Local;
        v.WC = xf * v.G.C;
        v.WR = (v.G.S * xf.Basis.Scale.Abs()).Length() * 0.5f;
    }

    void EnvVolRefresh(Vector3 p, float dt, bool full)
    {
        if (instances.Count != _envInstCount) { _envInstCount = instances.Count; EnvRegisterVolumePrefabs(); }
        int n = _envVols.Count;
        int steps = full ? n : SweepCount(n, dt, 1.5, 20, 250);   // BackgroundSaver.cs
        for (int k = 0; k < steps; k++) { _envSlice = (_envSlice + 1) % n; EnvVolWorld(_envVols[_envSlice]); }
        _envNearT -= dt;
        if (_envNearT > 0 && !full) return;
        _envNearT = 0.25;
        if (_envVols.RemoveAll(v => v.Dead) > 0) { _envSlice = 0; _envHosts.RemoveWhere(h => !GodotObject.IsInstanceValid(h)); }
        _envNear.Clear();
        foreach (var v in _envVols)
        {
            if (!v.Live || v.WC.DistanceTo(p) > v.WR + 8f) continue;
            if (!GodotObject.IsInstanceValid(v.Host) || !v.Host.IsInsideTree() || !v.Host.IsVisibleInTree()) continue;
            v.Inv = (v.Host.GlobalTransform * v.Local).AffineInverse();
            _envNear.Add(v);
        }
    }

    static bool EnvInside(EnvVol v, Vector3 p)
    {
        var l = v.Inv * p - v.G.C;
        var h = v.G.S * 0.5f;
        if (v.G.Sphere) return (l / h).LengthSquared() <= 1f;
        return Mathf.Abs(l.X) <= h.X && Mathf.Abs(l.Y) <= h.Y && Mathf.Abs(l.Z) <= h.Z;
    }

    // Depth below the drawn water surface at p (0 = not under water).
    float EnvWaterDepth(Vector3 p, out string kind)
    {
        kind = null;
        if (_waterNode == null || !GodotObject.IsInstanceValid(_waterNode) || !_waterNode.Visible) return 0f;   // View ▸ Water off
        int tr = _topoRes;
        if (tr >= 2 && _heightSize > 0)
        {
            float mps = (float)_heightSize / tr, half = _heightSize * 0.5f;
            if (Mathf.Abs(p.X) <= half && Mathf.Abs(p.Z) <= half)
            {
                int i = Math.Clamp((int)((p.Z + half) / mps), 0, tr - 1) * tr + Math.Clamp((int)((p.X + half) / mps), 0, tr - 1);
                if (p.Y < 0f && _oceanFinal != null && _oceanFinal.Length == tr * tr && _oceanFinal[i]) { kind = "ocean"; return -p.Y; }
                if (_inlandFinal != null && _envInlandSurf != null && _inlandFinal.Length == tr * tr && _envInlandSurf.Length == tr * tr && _inlandFinal[i]
                    && GodotObject.IsInstanceValid(_inlandWaterNode) && _inlandWaterNode.Visible)
                {
                    float s = _envInlandSurf[i] + 0.25f;
                    if (p.Y < s && p.Y > SampleTerrain(p.X, p.Z) - 1f) { kind = (_topo[i] & LakeBit) != 0 ? "lake" : "river"; return s - p.Y; }
                }
            }
        }
        // river meshes and water bodies (several engine calls each): the answer of the last call stands while the point,
        // the undo state and the instance / path counts are the same, for a quarter of a second at most (view toggles)
        ulong pf2Now = Time.GetTicksMsec();
        if (_pf2WdOk && p == _pf2WdP && _undoTop == _pf2WdUndo && _undoStack.Count == _pf2WdUndoN && instances.Count == _pf2WdInst
            && _pathVizes.Count == _pf2WdPaths && pf2Now - _pf2WdMs < 250) { kind = _pf2WdKind; return _pf2WdDepth; }
        float pf2Depth = Pf2WaterDepthMeshes(p, out kind);
        _pf2WdOk = true; _pf2WdP = p; _pf2WdUndo = _undoTop; _pf2WdUndoN = _undoStack.Count; _pf2WdInst = instances.Count;
        _pf2WdPaths = _pathVizes.Count; _pf2WdMs = pf2Now; _pf2WdKind = kind; _pf2WdDepth = pf2Depth;
        return pf2Depth;
    }

    bool _pf2WdOk; Vector3 _pf2WdP; int _pf2WdUndo, _pf2WdUndoN, _pf2WdInst, _pf2WdPaths; ulong _pf2WdMs; string _pf2WdKind; float _pf2WdDepth;
    float Pf2WaterDepthMeshes(Vector3 p, out string kind)
    {
        kind = null;
        foreach (var pv in _pathVizes)   // river meshes (Rust's river_mesh template) are the river's water
        {
            if (pv.Data?.name == null || !pv.Data.name.StartsWith("River", StringComparison.Ordinal) || pv.Mesh == null || !GodotObject.IsInstanceValid(pv.Mesh) || pv.Mesh.Mesh == null || !pv.Mesh.IsVisibleInTree()) continue;
            var xf = pv.Mesh.GlobalTransform;
            var b = XfAabb(xf, pv.Mesh.Mesh.GetAabb());
            if (p.X < b.Position.X || p.X > b.End.X || p.Z < b.Position.Z || p.Z > b.End.Z || p.Y > b.End.Y || p.Y < b.Position.Y - 20f) continue;
            if (!_envTri.TryGetValue(pv.Mesh.Mesh, out var tm)) { if (_envTri.Count > 64) _envTri.Clear(); _envTri[pv.Mesh.Mesh] = tm = pv.Mesh.Mesh.GenerateTriangleMesh(); }
            if (tm == null) continue;
            var inv = xf.AffineInverse();
            var r = tm.IntersectRay(inv * p, (inv.Basis * Vector3.Up).Normalized());
            if (r.Count == 0) continue;
            var hp = xf * r["position"].AsVector3();
            if (hp.Y > p.Y && hp.Y - p.Y < 20f && p.Y > SampleTerrain(p.X, p.Z) - 1f) { kind = "river"; return hp.Y - p.Y; }
        }
        _waterBodies.RemoveAll(b => !GodotObject.IsInstanceValid(b));
        foreach (var wb in _waterBodies)   // prefab WaterBody pools: the original cylinder / cube volume under their top surface
        {
            if (wb.Mesh == null || !wb.IsInsideTree() || !wb.IsVisibleInTree()) continue;
            var xf = wb.GlobalTransform;
            if (xf.Origin.DistanceSquaredTo(p) > 250000f) continue;
            var lp = xf.AffineInverse() * p;
            string shape = (string)wb.GetMeta("water_body", "");
            bool inside; float top;
            if (shape == "Cylinder") { inside = lp.X * lp.X + lp.Z * lp.Z <= 0.25f && lp.Y <= 1f && lp.Y >= -1f; top = 1f; }
            else if (shape == "Cube") { inside = Mathf.Abs(lp.X) <= 0.5f && Mathf.Abs(lp.Z) <= 0.5f && lp.Y <= 0.5f && lp.Y >= -0.5f; top = 0.5f; }
            else
            {
                var a = wb.Mesh.GetAabb();
                inside = lp.X >= a.Position.X && lp.X <= a.End.X && lp.Z >= a.Position.Z && lp.Z <= a.End.Z && lp.Y <= a.End.Y && lp.Y >= a.End.Y - Mathf.Max(a.Size.Y, 3f);
                top = a.End.Y;
            }
            if (!inside) continue;
            var tp = xf * new Vector3(lp.X, top, lp.Z);
            kind = "waterbody"; return Mathf.Max(0.01f, tp.Y - p.Y);
        }
        return 0f;
    }

    // ApplyTimeOfDay hook: the freshly computed sun / ambient / fog are the base the effects multiply.
    void EnvFxBase()
    {
        if (_env == null || _sun == null) return;
        _envBaseSunE = _sun.LightEnergy; _envBaseSunC = _sun.LightColor; _envBaseAmbE = _env.AmbientLightEnergy;
        _envBaseFogD = _env.FogDensity; _envBaseFogC = _env.FogLightColor;
        if (!_envBaseOk) { _envBaseSky = _env.FogSkyAffect; _envBaseRefl = _env.ReflectedLightSource; _envBaseSkyAmb = _env.AmbientLightSkyContribution; }   // never written by ApplyTimeOfDay (would read our underwater value)
        _envBaseOk = true;
        _envApplied = default;
        EnvFxApply();
    }

    // _Process hook
    void EnvFxTick(float dt)
    {
        if (_cam == null || _env == null || _sun == null) return;
        FxGizmoTick(); PtkSub("env.FxGizmo");   // FxHandles.cs
        if (!_envBaseOk) EnvFxBase();
        var p = _cam.GlobalPosition;
        bool snap = _envSnap; _envSnap = false;
        EnvVolRefresh(p, dt, snap); PtkSub("env.VolRefresh");
        int flags = 0; bool waterTrig = false;
        var up = Vector3.Up;
        foreach (var v in _envNear)
        {
            if (EnvInside(v, p)) { if (v.G.HasEnv) flags |= v.G.Type; if (v.G.Water) waterTrig = true; }
            else if (v.G.Water && _playMode && _player != null && GodotObject.IsInstanceValid(_player))
            {
                var f = _player.GlobalPosition;
                if (EnvInside(v, f + up * 0.2f) || EnvInside(v, f + up * 0.9f) || EnvInside(v, f + up * 1.7f)) waterTrig = true;
            }
        }
        _envFlags = flags; _envWaterTrig = waterTrig;
        float amb = 1f, sun = 1f, refl = 1f;
        if (_envVolFx && flags != 0)
        {
            amb = EnvAmbientOf(flags);
            foreach (var (t, m) in EnvReflectMul) if ((flags & t) != 0) refl = Mathf.Min(refl, m);
            if ((flags & EnvNoSun) != 0) sun = 0f;
        }
        PtkSub("env.inside"); string kind = null;
        // inside the game's underground volumes (rail tunnels and stations, underground sections, underwater labs) it is dry:
        // the tunnels under the sea drew the whole underwater look (blue fog) while the camera was below sea level
        bool dry = (flags & EnvDryMask) != 0;
        float depth = _underwaterFx && !waterTrig && !dry ? EnvWaterDepth(p, out kind) : 0f; PtkSub("env.WaterDepth");
        _efWaterKind = kind;
        float rate = (_playMode ? EnvTransitionSpeed : 1.5f) * dt;
        if (snap) { _efAmb = amb; _efSun = sun; _efRefl = refl; _efUw = depth > 0f ? 1f : 0f; }
        else
        {
            _efAmb = Mathf.MoveToward(_efAmb, amb, rate);
            _efSun = Mathf.MoveToward(_efSun, sun, rate * 2f);
            _efRefl = Mathf.MoveToward(_efRefl, refl, rate);
            _efUw = Mathf.MoveToward(_efUw, depth > 0f ? 1f : 0f, 8f * dt);
        }
        if (depth > 0f) _efDepth = depth;
        EnvFxApply(); PtkSub("env.Apply");
        EnvUnderwaterOverlay(); PtkSub("env.Overlay");
    }

    void EnvFxApply()
    {
        if (!_envBaseOk || _env == null || _sun == null) return;
        float uw = _efUw, d = _efDepth;
        float tl = 0.98f * Mathf.Clamp(d / 50f, 0f, 1f);                  // OceanOverrides.TransitionCurveLighting (0→0, 50 m→0.98)
        float tc = 0.6f * Mathf.SmoothStep(0f, 40f, d);                   // OceanOverrides.TransitionCurve (0→0, 40 m→0.6)
        float sunE = _envBaseSunE * _efSun * Mathf.Lerp(1f, Mathf.Lerp(1f, 0f, tl), uw);    // DirectionalLightMultiplier 0
        float ambK = _efAmb * Mathf.Lerp(1f, Mathf.Lerp(1f, 0.75f, tl), uw);                 // AmbientLightMultiplier 0.75
        float ambE = _envBaseAmbE * ambK;
        // ambient comes from the sky (AmbientLightEnergy only weights the black ambient colour): scale the sky's share
        float skyAmb = _envBaseSkyAmb * ambK;
        var sunC = _envBaseSunC.Lerp(OceanLightColor, tc * uw);
        float dayK = Mathf.Clamp(_envBaseAmbE / 0.5f, 0.12f, 1f);
        var uwFog = OceanLightColor * (0.85f * dayK * Mathf.Lerp(1f, 0.3f, Mathf.Clamp(d / 60f, 0f, 1f)));
        var fogC = (_envBaseFogC * Mathf.Max(_efAmb, 0.2f)).Lerp(uwFog, uw); fogC.A = 1f;
        float fogD = Mathf.Lerp(_envBaseFogD, UnderwaterFogDensity, uw);
        float sky = Mathf.Lerp(_envBaseSky, 1f, uw);
        // the sky is the only reflection source here (no local probes): underground it lit tunnels as if outdoors
        float rs = _efRefl < 0.75f ? 1f : 0f;
        var now = (sunE, ambE, skyAmb, fogD, sky, rs, sunC, fogC);
        if (now == _envApplied) return;
        _envApplied = now;
        _sun.LightEnergy = sunE; _sun.LightColor = sunC;
        _env.AmbientLightEnergy = ambE; _env.AmbientLightSkyContribution = skyAmb;
        _env.FogDensity = fogD; _env.FogLightColor = fogC; _env.FogSkyAffect = sky;
        _env.ReflectedLightSource = rs > 0f ? Godot.Environment.ReflectionSource.Disabled : _envBaseRefl;
    }

    const string UnderwaterShader = @"shader_type canvas_item;
uniform sampler2D screen_tex : hint_screen_texture, filter_linear_mipmap;
uniform vec4 tint : source_color = vec4(0.06, 0.40, 0.52, 1.0);
uniform float strength = 0.35;
uniform float wiggle = 0.0035;
void fragment() {
    vec2 uv = SCREEN_UV;
    uv += vec2(sin(uv.y * 38.0 + TIME * 4.2), cos(uv.x * 31.0 + TIME * 3.5)) * wiggle;
    vec3 c = textureLod(screen_tex, uv, 0.0).rgb;
    c = mix(c, c * tint.rgb * 2.2, strength);
    float vig = smoothstep(0.95, 0.3, distance(SCREEN_UV, vec2(0.5)));
    COLOR = vec4(c * mix(0.6, 1.0, vig), 1.0);
}";

    void EnvUnderwaterOverlay()
    {
        bool want = _efUw > 0.01f;
        if (want && _uwLayer == null)
        {
            _uwLayer = new CanvasLayer { Name = "UnderwaterOverlay", Layer = -1 };
            _uwMat = new ShaderMaterial { Shader = new Godot.Shader { Code = UnderwaterShader } };
            _uwRect = new ColorRect { Name = "Tint", Material = _uwMat, MouseFilter = Control.MouseFilterEnum.Ignore };
            _uwRect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _uwLayer.AddChild(_uwRect);
            AddChild(_uwLayer);
        }
        if (_uwLayer != null)
        {
            if (_uwLayer.Visible != want) _uwLayer.Visible = want;
            if (want) _uwMat.SetShaderParameter("strength", 0.35f * _efUw);
        }
        // muffled sound under water (low-pass on the Master bus)
        if (want && _uwLowPass < 0)
        {
            AudioServer.AddBusEffect(0, new AudioEffectLowPassFilter { CutoffHz = 900f, Resonance = 0.5f });
            _uwLowPass = AudioServer.GetBusEffectCount(0) - 1;
        }
        if (_uwLowPass >= 0 && _uwLowPass < AudioServer.GetBusEffectCount(0) && AudioServer.IsBusEffectEnabled(0, _uwLowPass) != want)
            AudioServer.SetBusEffectEnabled(0, _uwLowPass, want);
    }

    // ---- verifiers ----
    string EnvFxStatus()
    {
        var p = _cam?.GlobalPosition ?? Vector3.Zero;
        int env = _envVols.Count(v => v.G.HasEnv), water = _envVols.Count(v => v.G.Water), live = _envVols.Count(v => v.Live);
        return $"cam=({p.X:F1},{p.Y:F1},{p.Z:F1}) vols={_envVols.Count} live={live} env={env} water={water} near={_envNear.Count} flags={_envFlags}({(EnvironmentTypeNames(_envFlags))}) waterTrig={_envWaterTrig} " +
               $"amb×{_efAmb:F3} sun×{_efSun:F2} refl×{_efRefl:F2} ({_env?.ReflectedLightSource}) underwater={_efUw:F2} kind={_efWaterKind ?? "-"} depth={_efDepth:F1} | sun={_sun?.LightEnergy:F3} (base {_envBaseSunE:F3}) ambient={_env?.AmbientLightEnergy:F4} (base {_envBaseAmbE:F3}) skyAmb={_env?.AmbientLightSkyContribution:F3} fog={_env?.FogDensity:F4} overlay={(_uwLayer?.Visible ?? false)} fx={_envVolFx}/{_underwaterFx}";
    }

    static string EnvironmentTypeNames(int f)
    {
        if (f == 0) return "none";
        string[] n = { "Underground", "Building", "Outdoor", "Elevator", "PlayerConstruction", "TrainTunnels", "UnderwaterLab", "Submarine", "BuildingDark", "BuildingVeryDark", "NoSunlight", "SpatiallyAware", "Entrance" };
        return string.Join("|", Enumerable.Range(0, n.Length).Where(i => (f & (1 << i)) != 0).Select(i => n[i]));
    }



}
