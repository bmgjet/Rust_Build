using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Linq;
using ASMMat = AssetStudio.Material;
using ASMTEX = AssetStudio.Texture;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Native water (Preferences ▸ Graphics ▸ Native water, GfxSettings.NativeWater): the ocean, inland water and river
// meshes drawn with Rust's own water look (shaders/water_native.gdshader) instead of the editor water.
//  • The game's Ocean / River / Lake materials (Assets/Content/Nature/Water/Materials) are read from the Ferrite packs
//    (by content path) or the Unity bundles (by material name): their fallback normal maps, foam, foam noise and
//    caustics textures, scroll vectors, UV scales, colours, extinction and scattering go straight into the shader.
//    The ocean's colours come from the game's ocean spectrum settings (beaufort_5: "mainland" water near the coast,
//    "deep sea" water offshore), which WaterSystem copies over Ocean.mat at runtime.
//  • The ocean becomes a camera-following grid (fine near the camera, coarse to the horizon, one tensor grid so it
//    never cracks) displaced by swell and shore waves. A baked sea mask (sea-floor depth + the final ocean texels of
//    BuildWaterMesh, water-cull volumes included) cuts it to the map's ocean; beyond the map edge it is open sea.
//    The topology-built ocean mesh and the open-sea skirt stay in the scene (minimap, exports, underwater checks)
//    but are not drawn (render layers 0) while the grid is on; View ▸ Water still hides everything (grid = child).
//    Like the game's sea plane at 0 m, the mask is also wet wherever the ground dips below sea level; rivers and the
//    topology lake sheet are not drawn where the sea is (the ocean is on top at a river mouth).
//  • Topology lakes use the game's Lake material; rivers the River material, scrolling downstream; prefab WaterBody
//    surfaces (bandit town, swamps, oasis, quarries …) native water from their own game material, else Lake.
//  • Off (the default on Very Low … Medium): the editor water exactly as before.
public partial class Main
{
    const string NwShaderPath = "res://shaders/water_native.gdshader";
    const float NwGridStep = 1.5f;          // grid spacing near the camera (m)
    const float NwGridNear = 96f;            // uniform spacing out to this distance
    const float NwGridGrow = 1.06f;          // then each step this much longer
    const float NwGridFar = 60000f;
    const float NwDepthRange = 60f;
    const float NwSeaSpreadM = 200f;      // how far the sea fills low ground beyond the ocean topology

    sealed class NwGame { public ASMMat Ocean, River, Lake; public string Src = "none"; }
    NwGame _nwGame; string _nwGameKey;
    ShaderMaterial _nwOceanMat, _nwInlandMat, _nwRiverMat;
    MeshInstance3D _nwGrid;
    ArrayMesh _nwGridMesh;
    ImageTexture _nwMask;
    MeshInstance3D _nwWaterOf, _nwInlandOf;   // the water nodes the native materials were put on
    Godot.Material _nwInlandClassic;
    uint _nwWaterLayers = 1, _nwSeaLayers = 1;
    readonly Dictionary<ASMMat, ShaderMaterial> _nwBodyMats = new();   // prefab water bodies (lakes, oasis, bandit town …): per game material
    ShaderMaterial _nwBodyDefault;
    int _nwBodySeen = -1, _nwBodyFrame;
    (Vector3, Vector3, int, ShaderMaterial, ShaderMaterial) _nwSunSig;
    bool _nwActive;
    static int _nwGridTris;

    // Hook (ApplyGraphics; after the water nodes of a map are made): match the scene to the setting.
    void NativeWaterApply()
    {
        bool have = _waterNode != null && GodotObject.IsInstanceValid(_waterNode) && _waterNode.IsInsideTree();
        bool want = _gfx.NativeWater && have;
        if (_nwActive && (!want || _nwWaterOf != _waterNode || !GodotObject.IsInstanceValid(_nwGrid))) NwDeactivate();
        if (want && !_nwActive) NwActivate();
        if (!_gfx.NativeWater && _nwGridMesh != null) NwRelease();
    }

    void NwActivate()
    {
        var sh = GD.Load<Godot.Shader>(NwShaderPath);
        if (sh == null) { GD.PrintErr("[nwater] shader missing: " + NwShaderPath); return; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        NwLoadGame();
        _nwOceanMat ??= NwMakeMat(sh, 0);
        _nwInlandMat ??= NwMakeMat(sh, 1);
        _nwRiverMat ??= NwMakeMat(sh, 2);
        foreach (var m in new[] { _nwOceanMat, _nwInlandMat, _nwRiverMat })
        {
            m.SetShaderParameter("map_half", _heightSize * 0.5f);
            m.SetShaderParameter("map_size", (float)_heightSize);
        }
        _nwMask = NwBakeMask();
        _nwOceanMat.SetShaderParameter("mask_tex", _nwMask);
        _nwRiverMat.SetShaderParameter("sea_tex", _nwMask);   // hide_under_sea
        _nwInlandMat.SetShaderParameter("sea_tex", _nwMask);
        _nwInlandMat.SetShaderParameter("mask_tex", (Godot.Texture2D)_inlandShoreTex ?? BlackTex());
        TropicWater(_nwOceanMat);

        _nwGridMesh ??= NwBuildGrid();
        _nwGrid = new MeshInstance3D
        {
            Name = "NativeOcean", Mesh = _nwGridMesh, MaterialOverride = _nwOceanMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            SortingOffset = -100000f,   // drawn before other see-through things (it is centred on the camera)
            CustomAabb = new Aabb(new Vector3(-NwGridFar, -20f, -NwGridFar), new Vector3(NwGridFar * 2f, 40f, NwGridFar * 2f)),
        };
        _nwGrid.SetMeta(PickIgnoreMeta, true);
        _waterNode.AddChild(_nwGrid);
        _nwWaterOf = _waterNode;
        _nwWaterLayers = _waterNode.Layers; _waterNode.Layers = 0;
        if (_waterNode.GetNodeOrNull<MeshInstance3D>("OpenSea") is MeshInstance3D sea) { _nwSeaLayers = sea.Layers; sea.Layers = 0; }
        if (_inlandWaterNode != null && GodotObject.IsInstanceValid(_inlandWaterNode))
        {
            _nwInlandOf = _inlandWaterNode;
            _nwInlandClassic = _inlandWaterNode.MaterialOverride;
            _inlandWaterNode.MaterialOverride = _nwInlandMat;
        }
        int rivers = NwSwapRivers(true);
        _nwActive = true;
        _nwBodySeen = -1;
        int bodies = NwSwapBodies(true);
        NativeWaterTick();
        GD.Print($"[nwater] on: game materials {_nwGame.Src} (ocean {(_nwGame.Ocean != null ? "yes" : "no")}, river {(_nwGame.River != null ? "yes" : "no")}, lake {(_nwGame.Lake != null ? "yes" : "no")}), grid {_nwGridTris:N0} tris, mask {_nwMask?.GetWidth() ?? 0}², rivers {rivers}, water bodies {bodies} ({sw.ElapsedMilliseconds} ms)");
    }

    // Switched off in Preferences: its grid, mask and game textures are let go (read again when it is switched on).
    void NwRelease()
    {
        _nwOceanMat = _nwInlandMat = _nwRiverMat = _nwBodyDefault = null; _nwBodyMats.Clear();
        _nwGridMesh = null; _nwMask = null; _nwGame = null; _nwSunSig = default;
        _ = System.Threading.Tasks.Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); });
    }

    void NwDeactivate()
    {
        _nwActive = false;
        if (GodotObject.IsInstanceValid(_nwGrid)) { _nwGrid.GetParent()?.RemoveChild(_nwGrid); _nwGrid.QueueFree(); }
        _nwGrid = null;
        if (GodotObject.IsInstanceValid(_nwWaterOf))
        {
            _nwWaterOf.Layers = _nwWaterLayers;
            if (_nwWaterOf.GetNodeOrNull<MeshInstance3D>("OpenSea") is MeshInstance3D sea) sea.Layers = _nwSeaLayers;
        }
        if (GodotObject.IsInstanceValid(_nwInlandOf) && _nwInlandOf.MaterialOverride == _nwInlandMat) _nwInlandOf.MaterialOverride = _nwInlandClassic;
        _nwWaterOf = _nwInlandOf = null; _nwInlandClassic = null;
        NwSwapRivers(false);
        NwSwapBodies(false);
        GD.Print("[nwater] off");
    }

    // River path meshes: the shared river material ↔ the native one (PathMeshMaterial hands out whichever is current).
    int NwSwapRivers(bool on)
    {
        if (_nwRiverMat == null) return 0;
        var from = on ? _riverMat : _nwRiverMat;
        var to = on ? (Godot.Material)_nwRiverMat : PathMeshMaterial(3);   // off: _nwActive is already false → the editor river material
        if (from == null || to == null) return 0;
        int n = 0;
        foreach (var pv in _pathVizes)
            if (pv.Mesh != null && GodotObject.IsInstanceValid(pv.Mesh) && pv.Mesh.MaterialOverride != null && pv.Mesh.MaterialOverride == from) { pv.Mesh.MaterialOverride = to; n++; }
        return n;
    }

    // Prefab WaterBody surfaces (ConvertWaterBody: lakes, oasis, bandit town, quarries …): the editor body water ↔ native
    // water made from the body's own game material (Unity: the renderer's material; else the game's Lake material).
    // The editor material waits in a meta for the way back.
    int NwSwapBodies(bool on)
    {
        _waterBodies.RemoveAll(b => !GodotObject.IsInstanceValid(b));
        int n = 0;
        foreach (var b in _waterBodies)
        {
            if (on)
            {
                if (b.MaterialOverride is not ShaderMaterial cm || cm.Shader?.ResourcePath != "res://shaders/water.gdshader") continue;
                var nm = NwBodyMat(cm);
                if (nm == null) continue;
                b.SetMeta("nw_classic", cm);
                b.MaterialOverride = nm;
                n++;
            }
            else if (b.HasMeta("nw_classic") && b.GetMeta("nw_classic").AsGodotObject() is Godot.Material cm)
            {
                b.MaterialOverride = cm;
                b.RemoveMeta("nw_classic");
                n++;
            }
        }
        _nwBodySeen = on ? _waterBodies.Count : -1;
        if (n > 0) GD.Print($"[nwater] water bodies {(on ? "native" : "editor")}: {n} of {_waterBodies.Count}");
        return n;
    }

    ShaderMaterial NwBodyMat(ShaderMaterial classic)
    {
        var sh = GD.Load<Godot.Shader>(NwShaderPath);
        if (sh == null) return null;
        if (_bodyMatSrc.TryGetValue(classic, out var um) && um != null && MatColor(um, "_WaterColor", out _))
        {
            if (!_nwBodyMats.TryGetValue(um, out var m)) { _nwBodyMats[um] = m = NwMakeMat(sh, 1, um); GD.Print($"[nwater] water body material: {um.m_Name}"); }
            return m;
        }
        return _nwBodyDefault ??= NwMakeMat(sh, 1, _nwGame?.Lake ?? _nwGame?.River);
    }

    // Hook (end of BuildWaterMesh): the sea mask and inland shore follow every water rebuild.
    void NativeWaterRebuilt(byte[] mask = null, int maskRes = 0)
    {
        if (!_nwActive) return;
        if (_nwWaterOf != _waterNode) { NativeWaterApply(); return; }
        _nwMask = mask != null ? WtTex(_nwMask, maskRes, Image.Format.Rgh, mask) : NwBakeMask();
        _nwOceanMat?.SetShaderParameter("mask_tex", _nwMask);
        _nwRiverMat?.SetShaderParameter("sea_tex", _nwMask);
        _nwInlandMat?.SetShaderParameter("sea_tex", _nwMask);
        _nwInlandMat?.SetShaderParameter("mask_tex", (Godot.Texture2D)_inlandShoreTex ?? BlackTex());
        foreach (var m in new[] { _nwOceanMat, _nwInlandMat, _nwRiverMat })
        {
            m?.SetShaderParameter("map_half", _heightSize * 0.5f);
            m?.SetShaderParameter("map_size", (float)_heightSize);
        }
    }

    // Per frame: the grid follows the camera in whole grid steps (vertices stay on the same world lattice near the
    // camera, so the waves do not swim), and the shader gets the sun for the subsurface light and caustics.
    void NativeWaterTick()
    {
        if (!_nwActive) return;
        if (!GodotObject.IsInstanceValid(_nwGrid) || _nwWaterOf != _waterNode) { NativeWaterApply(); return; }
        var cam = GetViewport()?.GetCamera3D() ?? _cam;
        if (cam != null)
        {
            var p = cam.GlobalPosition;
            _nwGrid.GlobalPosition = new Vector3(Mathf.Round(p.X / NwGridStep) * NwGridStep, 0f, Mathf.Round(p.Z / NwGridStep) * NwGridStep);
        }
        // prefab water bodies built since (map load, placing a lake prefab, undo …)
        if (_waterBodies.Count != _nwBodySeen || ++_nwBodyFrame % 120 == 0) NwSwapBodies(true);
        if (_sun != null && GodotObject.IsInstanceValid(_sun))
        {
            var toSun = _sun.GlobalTransform.Basis.Z.Normalized();
            var c = _sun.LightColor * (_sun.Visible ? _sun.LightEnergy : 0f);
            var lc = new Vector3(c.R, c.G, c.B);
            var sig = (toSun, lc, _nwBodyMats.Count, _nwOceanMat, _nwBodyDefault);   // written only when it changed, not every frame
            if (sig.Equals(_nwSunSig)) return;
            _nwSunSig = sig;
            foreach (var m in new[] { _nwOceanMat, _nwInlandMat, _nwRiverMat, _nwBodyDefault }.Concat(_nwBodyMats.Values))
            {
                if (m == null) continue;
                m.SetShaderParameter("sun_dir", toSun);
                m.SetShaderParameter("sun_light", lc);
            }
        }
    }

    // ---------------------------------------------------------------- the game's water materials
    void NwLoadGame()
    {
        string key = (FerriteReady ? "ferrite:" : "unity:") + (ClientRoot ?? "");
        if (_nwGame != null && _nwGameKey == key) return;
        _nwGame = new NwGame(); _nwGameKey = key;
        _nwOceanMat = _nwInlandMat = _nwRiverMat = _nwBodyDefault = null;   // remade from this client's materials
        _nwBodyMats.Clear();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (FerriteReady)
            {
                ASMMat F(string n) => _ferrite.TryFindPath($"Assets/Content/Nature/Water/Materials/{n}.mat", out var p, out int e) ? GetFerriteMatRaw(p.Entries[e].Id.Guid) : null;
                _nwGame.Ocean = F("Ocean"); _nwGame.River = F("River"); _nwGame.Lake = F("Lake");
                if (_nwGame.Ocean != null || _nwGame.River != null) _nwGame.Src = "ferrite";
            }
            if (bundles != null && (_nwGame.Ocean == null || _nwGame.River == null || _nwGame.Lake == null))
            {
                var found = bundles.FindByName(ClassIDType.Material, new HashSet<string>(new[] { "Ocean", "River", "Lake" }, StringComparer.OrdinalIgnoreCase));
                ASMMat U(string n) => found.TryGetValue(n, out var f) ? bundles.Manager.LoadObjectByPathID(f.sf, f.pathID) as ASMMat : null;
                _nwGame.Ocean ??= U("Ocean"); _nwGame.River ??= U("River"); _nwGame.Lake ??= U("Lake");
                if (_nwGame.Src == "none" && (_nwGame.Ocean != null || _nwGame.River != null)) _nwGame.Src = "unity";
            }
        }
        catch (Exception ex) { GD.PrintErr("[nwater] game water materials: " + ex.Message); }
        GD.Print($"[nwater] game water materials from {_nwGame.Src}: ocean {_nwGame.Ocean?.m_Name ?? "-"}, river {_nwGame.River?.m_Name ?? "-"}, lake {_nwGame.Lake?.m_Name ?? "-"} ({sw.ElapsedMilliseconds} ms)");
    }

    static PPtr<ASMTEX> NwTexPtr(ASMMat um, string slot)
    {
        var te = um?.m_SavedProperties?.m_TexEnvs;
        if (te != null) foreach (var kv in te) if (kv.Key.Equals(slot, StringComparison.OrdinalIgnoreCase) && kv.Value.m_Texture != null && kv.Value.m_Texture.m_PathID != 0) return kv.Value.m_Texture;
        return null;
    }

    Godot.Texture2D NwTex(ASMMat um, params string[] slots)
    {
        foreach (var s in slots) if (NwTexPtr(um, s) is PPtr<ASMTEX> p && GetGodotTexture(p) is Godot.Texture2D t) return t;
        return null;
    }

    Godot.Texture2D NwNormal(ASMMat um, string slot)
    {
        var p = NwTexPtr(um, slot);
        if (p == null) return null;
        bool keep = _gfx.NormalMaps;
        _gfx.NormalMaps = true;   // the water needs its normal maps even when prefab normal maps are off
        try { return GetNormalTexture(p); }
        finally { _gfx.NormalMaps = keep; }
    }

    static float NwF(ASMMat um, string k, float def) => um == null ? def : MatFloat(um, k, def);
    static Color NwC(ASMMat um, string k, Color def) => um != null && MatColor(um, k, out var c) ? c : def;
    static Vector2 NwV2(ASMMat um, string k, Vector2 def, bool xz = false) { if (um == null || !MatColor(um, k, out var c)) return def; return xz ? new Vector2(c.R, c.B) : new Vector2(c.R, c.G); }
    static Vector3 NwV3(Color c) => new(c.R, c.G, c.B);

    // src: the game material to read (prefab water bodies); default Ocean / Lake (inland lakes) / River.
    ShaderMaterial NwMakeMat(Godot.Shader sh, int mode, ASMMat src = null)
    {
        var m = new ShaderMaterial { Shader = sh, ResourceName = mode == 0 ? "native_ocean" : mode == 1 ? "native_inland" : "native_river" };
        m.SetShaderParameter("water_mode", mode);
        m.SetShaderParameter("depth_range", NwDepthRange);
        m.SetShaderParameter("open_sea_depth", NwDepthRange);
        var ocean = _nwGame?.Ocean;
        var um = src ?? (mode == 0 ? ocean : mode == 1 ? _nwGame?.Lake ?? _nwGame?.River : _nwGame?.River ?? _nwGame?.Lake);
        // textures: the material's own, else the ocean's (same game textures)
        Godot.Texture2D T(params string[] s) => NwTex(um, s) ?? NwTex(ocean, s);
        if ((NwNormal(um, "_FallbackNormals1") ?? NwNormal(ocean, "_FallbackNormals1")) is Godot.Texture2D n1) m.SetShaderParameter("normal1", n1);
        if ((NwNormal(um, "_FallbackNormals2") ?? NwNormal(ocean, "_FallbackNormals2")) is Godot.Texture2D n2) m.SetShaderParameter("normal2", n2);
        // foam: the ocean's RGB foam composite (_FoamTex, linked in both clients' Ocean.mat), else the single-channel
        // default foam + foam noise (Ferrite's materials also link those; Unity's do not)
        if ((NwTex(ocean, "_FoamTex") ?? NwTex(um, "_FoamTex")) is Godot.Texture2D fc) { m.SetShaderParameter("foam_tex", fc); m.SetShaderParameter("foam_mode", 1); }
        else
        {
            if (T("_ShoreFoamTexture", "_FoamTexture1", "_FoamTexture2") is Godot.Texture2D ft) m.SetShaderParameter("foam_tex", ft);
            if (T("_FoamNoiseTexture") is Godot.Texture2D fn) m.SetShaderParameter("foam_noise", fn);
        }
        if ((NwTex(ocean, "_CausticsTex") ?? NwTex(um, "_CausticsTex")) is Godot.Texture2D ct) m.SetShaderParameter("caustics_tex", ct);

        m.SetShaderParameter("normal_uv_scale", NwF(um, "_FallbackWorldUVScale", 0.1f));
        m.SetShaderParameter("normal_anim1", NwV2(um, "_FallbackAnimVector1", new Vector2(0.437f, 0.437f), true));
        m.SetShaderParameter("normal_anim2", NwV2(um, "_FallbackAnimVector2", new Vector2(0.5f, -0.5f), true));
        m.SetShaderParameter("normal_strength1", NwF(um, "_FallbackNormalStrength1", 0.25f));
        m.SetShaderParameter("normal_strength2", NwF(um, "_FallbackNormalStrength2", 0.25f));
        m.SetShaderParameter("river_uv_scale", NwV2(um, "_FallbackRiverUVScale", new Vector2(-2f, -1f)));
        m.SetShaderParameter("river_scroll", NwF(um, "_FallbackScrollSpeed", 3.2f));
        m.SetShaderParameter("refraction_scale", NwF(um, "_RefractionScale", mode == 0 ? 0.85f : 0.3f));
        m.SetShaderParameter("smoothness", Mathf.Clamp(NwF(um, "_Smoothness", 0.97f), 0.5f, 0.995f));
        m.SetShaderParameter("foam_noise_uv", NwF(um, "_FoamNoiseUVScale", 0.12f));
        m.SetShaderParameter("foam_noise_anim", NwV2(um, "_FoamNoiseAnimVector", new Vector2(0.5f, 0.5f), true));
        m.SetShaderParameter("foam_anim1", NwV2(um, "_ShoreFoamAnimVector1", new Vector2(0.25f, 0.25f), true));
        m.SetShaderParameter("foam_anim2", NwV2(um, "_ShoreFoamAnimVector2", new Vector2(0.1f, 0.1f), true));
        m.SetShaderParameter("caustics_uv", NwF(ocean, "_CausticsWorldUVScale", 0.7f) * NwF(ocean, "_CausticsScale", 0.3f));
        m.SetShaderParameter("caustics_speed", NwF(ocean, "_CausticsSpeed", 3f));
        m.SetShaderParameter("caustics_distance", NwF(ocean, "_CausticsDistance", 50f));
        m.SetShaderParameter("caustics_depth", NwF(ocean, "_CausticsDepth", 2f));
        m.SetShaderParameter("caustics_tint", NwC(um, "_CausticsTint", NwC(ocean, "_CausticsTint", new Color(1f, 0.98f, 0.88f))));
        m.SetShaderParameter("caustics_strength", Mathf.Clamp(NwF(um, "_CausticsStrengthShallow", 1f), 0f, 2f));

        if (mode == 0)
        {
            // Ocean.mat's colours are replaced at runtime by the ocean spectrum settings (beaufort_5 here):
            // mainland water near the coast, deep-sea water offshore.
            m.SetShaderParameter("shallow_water", new Color(0.0819f, 0.1327f, 0.1990f));
            m.SetShaderParameter("deep_water", new Color(0.0231f, 0.0289f, 0.0400f));
            m.SetShaderParameter("shallow_ext", new Vector3(0.144f, 0.0828f, 0.0140f));
            m.SetShaderParameter("deep_ext", new Vector3(0.54f, 0.3032f, 0.0568f));
            m.SetShaderParameter("shallow_scatter", 0.6f);
            m.SetShaderParameter("deep_scatter", 1.0f);
            m.SetShaderParameter("shallow_sss", new Color(0.1372f, 0.2842f, 0.4540f));
            m.SetShaderParameter("deep_sss", new Color(0.0535f, 0.1365f, 0.2610f));
            m.SetShaderParameter("shallow_sss_base_sun", new Vector2(0.15f, 0.05f));
            m.SetShaderParameter("deep_sss_base_sun", new Vector2(0.2f, 1.0f));
            m.SetShaderParameter("sss_amount", 0.05f);
            m.SetShaderParameter("foam_color", new Color(0.66f, 0.66f, 0.66f, 0.56f));
            m.SetShaderParameter("smoothness", 0.98f);
            m.SetShaderParameter("shore_foam_depth", NwF(um, "_ShoreFoamDepth", 0.95f));
            m.SetShaderParameter("shore_foam_strength", NwF(um, "_ShoreFoamStrengh", 1.5f));
            m.SetShaderParameter("foam_uv1", NwF(um, "_FoamUVScale1", 0.25f));
            m.SetShaderParameter("shore_wave_length", NwF(um, "_ShoreWaveLength", 12f));
            m.SetShaderParameter("shore_wave_speed", NwF(um, "_ShoreWaveSpeed", 5.41f));
            m.SetShaderParameter("shore_wave_amp", NwF(um, "_ShoreWaveAmpltude", 0.39f));
            m.SetShaderParameter("shore_wave_steep", NwF(um, "_ShoreWaveSteepness", 2.25f));
            m.SetShaderParameter("shore_wave_dist", NwF(um, "_ShoreWaveDistanceAtten", 75f));
            m.SetShaderParameter("max_foam_dist", NwF(um, "_MaxFoamDist", 350f));
        }
        else
        {
            // River (inland water and river meshes): its own colour, extinction, scattering and subsurface light
            var wc = NwC(um, "_WaterColor", new Color(0.2035f, 0.2294f, 0.2448f));
            var ext = NwC(um, "_ColorExtinction", new Color(0.15f, 0.1f, 0.25f));
            var sss = NwC(um, "_SubSurfaceColour", new Color(0.137f, 0.284f, 0.454f));
            m.SetShaderParameter("shallow_water", wc);
            m.SetShaderParameter("deep_water", wc);
            m.SetShaderParameter("shallow_ext", NwV3(ext));
            m.SetShaderParameter("deep_ext", NwV3(ext));
            float sc = NwF(um, "_ScatterCoefficient", 1.71f);
            m.SetShaderParameter("shallow_scatter", sc);
            m.SetShaderParameter("deep_scatter", sc);
            m.SetShaderParameter("shallow_sss", sss);
            m.SetShaderParameter("deep_sss", sss);
            var bs = new Vector2(NwF(um, "_SubSurfaceBase", 0.15f), NwF(um, "_SubSurfaceSun", 0.05f));
            m.SetShaderParameter("shallow_sss_base_sun", bs);
            m.SetShaderParameter("deep_sss_base_sun", bs);
            m.SetShaderParameter("sss_amount", NwF(um, "_SubSurfaceAmount", 0.01f));
            m.SetShaderParameter("foam_color", new Color(0.66f, 0.66f, 0.66f, 0.4f));
            m.SetShaderParameter("shore_foam_depth", 0.25f);
            m.SetShaderParameter("shore_foam_strength", Mathf.Clamp(NwF(um, "_ShoreFoamFactor1", 0.4f), 0f, 1.5f));
            m.SetShaderParameter("foam_uv1", NwF(um, "_FoamUVScale1", 0.25f));
            m.SetShaderParameter("foam_amount", 0f);
            m.SetShaderParameter("wave_height", 0f);
            m.SetShaderParameter("fallback_depth", mode == 2 ? 2f : 3f);
            if (mode == 1 && src == null) m.SetShaderParameter("shore_fade", 1f);   // topology lakes: the inland shore ramp
            if (src != null)
            {
                m.SetShaderParameter("map_half", 1e6f); m.SetShaderParameter("map_size", 2e6f);
                m.SetShaderParameter("shore_fade", 0f);
                m.SetShaderParameter("min_thick", 1.5f);   // swamp / pool water a few cm over its bed still reads as murky water
            }
            if (mode == 2 || (mode == 1 && src == null)) m.SetShaderParameter("hide_under_sea", true);
        }
        return m;
    }

    // ---------------------------------------------------------------- sea mask + grid
    // RG half floats at up to 1024²: R = sea-floor depth below 0 (m), G = 1 on the final ocean texels (the mask the
    // topology ocean mesh is built from, water-cull volumes cut out). Row = world z, column = world x (shader: (xz + half) / size).
    ImageTexture NwBakeMask()
    {
        if (_heightSize <= 0) return null;
        var data = NwMaskData(_oceanFinal, _topoRes, out int res);
        return WtTex(_nwMask, res, Image.Format.Rgh, data);
    }

    // Any thread (WaterBuild.cs).
    byte[] NwMaskData(bool[] ocean, int tr, out int side)
    {
        bool haveMask = ocean != null && tr >= 2 && ocean.Length == tr * tr;
        int res = side = haveMask ? Math.Min(tr, 1024) : 256;
        float half = _heightSize * 0.5f, mps = (float)_heightSize / Math.Max(tr, 1), pxm = _heightSize / (float)res;
        int n = res * res;
        // per pixel: the ocean topology mask, low ground (any corner below ~sea level), water-cull volumes
        var sea = new bool[n]; var low = new bool[n]; var cull = new bool[n]; var depth = new float[n];
        System.Threading.Tasks.Parallel.For(0, res, py =>
        {
            float wz = -half + (py + 0.5f) * pxm, hp = Math.Max(pxm, 1f) * 0.5f;
            int row = haveMask ? Math.Clamp((int)((wz + half) / _heightSize * tr), 0, tr - 1) : 0;
            for (int px = 0; px < res; px++)
            {
                float wx = -half + (px + 0.5f) * pxm;
                int i = py * res + px;
                float h = SampleTerrain(wx, wz);
                float lo = Math.Min(h, Math.Min(Math.Min(SampleTerrain(wx - hp, wz - hp), SampleTerrain(wx + hp, wz - hp)), Math.Min(SampleTerrain(wx - hp, wz + hp), SampleTerrain(wx + hp, wz + hp))));
                low[i] = lo < 0.25f;
                depth[i] = Math.Clamp(-h, 0f, NwDepthRange);
                int col = Math.Clamp((int)((wx + half) / _heightSize * tr), 0, tr - 1);
                if (haveMask) { sea[i] = ocean[row * tr + col]; cull[i] = InsideCull((col + 0.5f) * mps - half, 0f, (row + 0.5f) * mps - half); }
                else sea[i] = px == 0 || py == 0 || px == res - 1 || py == res - 1 ? low[i] : false;   // no topology: low ground reached from the map edge
            }
        });
        // The sea also fills low ground next to it (river mouths, estuaries, beaches the topology misses), spreading from
        // the ocean through connected low pixels at most NwSeaSpreadM: enclosed dips below sea level (NZ5K's canyons) stay dry.
        int maxSteps = Math.Max(1, (int)(NwSeaSpreadM / pxm));
        var dist = new int[n]; Array.Fill(dist, -1);
        var q = new Queue<int>();
        for (int i = 0; i < n; i++) if (sea[i] && !cull[i]) { dist[i] = 0; q.Enqueue(i); }
        while (q.Count > 0)
        {
            int i = q.Dequeue(), d = dist[i];
            if (d >= maxSteps) continue;
            int x = i % res, y = i / res;
            void Try(int j) { if (dist[j] < 0 && low[j] && !cull[j]) { dist[j] = d + 1; q.Enqueue(j); } }
            if (x > 0) Try(i - 1);
            if (x < res - 1) Try(i + 1);
            if (y > 0) Try(i - res);
            if (y < res - 1) Try(i + res);
        }
        var data = new byte[n * 4];
        for (int i = 0; i < n; i++)
        {
            BitConverter.TryWriteBytes(new Span<byte>(data, i * 4, 2), (System.Half)depth[i]);
            BitConverter.TryWriteBytes(new Span<byte>(data, i * 4 + 2, 2), (System.Half)(dist[i] >= 0 ? 1f : 0f));
        }
        return data;
    }

    // One tensor grid: the same 1-D coordinate list on both axes (uniform near 0, geometric to the horizon), so
    // there are no LOD seams. ~400² vertices.
    static ArrayMesh NwBuildGrid()
    {
        var pos = new List<float> { 0f };
        float x = 0f, s = NwGridStep;
        while (x < NwGridFar)
        {
            if (x >= NwGridNear) s *= NwGridGrow;
            x += s;
            pos.Add(Math.Min(x, NwGridFar));
        }
        var axis = new List<float>();
        for (int i = pos.Count - 1; i > 0; i--) axis.Add(-pos[i]);
        axis.AddRange(pos);
        int n = axis.Count;
        var verts = new Vector3[n * n];
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                verts[j * n + i] = new Vector3(axis[i], 0f, axis[j]);
        var idx = new int[(n - 1) * (n - 1) * 6];
        _nwGridTris = (n - 1) * (n - 1) * 2;
        int k = 0;
        for (int j = 0; j < n - 1; j++)
            for (int i = 0; i < n - 1; i++)
            {
                int a = j * n + i, b = a + 1, c = a + n, d = c + 1;
                idx[k++] = a; idx[k++] = b; idx[k++] = d;
                idx[k++] = a; idx[k++] = d; idx[k++] = c;
            }
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts;
        arr[(int)Mesh.ArrayType.Normal] = Enumerable.Repeat(Vector3.Up, verts.Length).ToArray();
        arr[(int)Mesh.ArrayType.Index] = idx;
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return am;
    }
}
