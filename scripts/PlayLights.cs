using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Play mode torch flame and flashlight beam from the game's own prefabs. Torch: the entity prefab's lit effects (flames,
// embers, smoke — what EntityFlag_Toggle switches on while the torch burns) and its point light, mapped onto the held world
// model. Flashlight: the view model's LightEffect_1P lights (spot + bounce) with the game's range / cone / colour, mounted
// on the camera where the view model holds them; F toggles it too. The editor flashlight (View ▸ Flashlight) stays a
// separate, wider camera light.
public partial class Main
{
    const string PlTorchEnt = "assets/prefabs/weapons/torch/torch.entity.prefab";
    const string PlFlashVm = "assets/prefabs/tools/flashlight/flashlight.viewmodel.prefab";
    const float PlTorchEnergy = 1.4f, PlFlashEnergy = 0.3f;   // Unity light intensity → Godot energy (calibrated by night screenshots)
    const float EditorFlashEnergy = 16f, EditorFlashRange = 300f;   // View ▸ Flashlight (editor camera light)

    sealed class PlLight { public GTransform Xf; public int Type; public Color Col; public float Intensity, Range, Spot, Inner; public bool Shadow; public string Name; }
    readonly List<FxMarker> _plFx = new();
    readonly List<Light3D> _plFlash = new();
    float _plTorchE = 1.6f;

    static GameObject PlFind(GameObject g, string name, int depth = 0)
    {
        if (g == null || depth > 30) return null;
        g.EnsureLinks();
        if (g.m_Name == name) return g;
        if (g.m_Transform == null) return null;
        foreach (var cr in g.m_Transform.m_Children)
            if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && PlFind(cg, name, depth + 1) is GameObject f) return f;
        return null;
    }

    // Transform of g relative to the prefab root (Godot space).
    static GTransform PlRootXf(GameObject root, GameObject g)
    {
        var chain = new List<AssetStudio.Transform>();
        g.EnsureLinks();
        for (var t = g.m_Transform; t != null && t.m_GameObject.TryGet<GameObject>(out var tg) && tg != root; )
        {
            chain.Add(t);
            if (!t.m_Father.TryGet(out AssetStudio.Transform f)) break;
            t = f;
        }
        var xf = GTransform.Identity;
        for (int i = chain.Count - 1; i >= 0; i--) xf *= LocalTransform(chain[i]);
        return xf;
    }

    // Unity Light components in a subtree (EffectParent effects followed), transforms relative to `root`.
    List<PlLight> PlReadLights(GameObject root)
    {
        var list = new List<PlLight>(); var seen = new HashSet<long>();
        void Walk(GameObject g, GTransform xf, int depth)
        {
            if (g == null || depth > 30 || !seen.Add(g.m_PathID)) return;   // EffectParent effects can be the object's own children
            g.EnsureLinks();
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet<AssetStudio.Object>(out var c)) continue;
                if (c.type == ClassIDType.Light && c.ToType() is System.Collections.Specialized.OrderedDictionary d)
                {
                    if ((d.Contains("m_Enabled") && VolF(d, "m_Enabled") < 0.5f) || VolF(d, "m_Range") < 0.1f) continue;   // off / lens glow only
                    var col = d["m_Color"] as System.Collections.Specialized.OrderedDictionary;
                    var sh = d["m_Shadows"] as System.Collections.Specialized.OrderedDictionary;
                    list.Add(new PlLight
                    {
                        Xf = xf, Name = g.m_Name, Type = (int)VolF(d, "m_Type"), Intensity = VolF(d, "m_Intensity"), Range = VolF(d, "m_Range"),
                        Spot = VolF(d, "m_SpotAngle"), Inner = d.Contains("m_InnerSpotAngle") ? VolF(d, "m_InnerSpotAngle") : 0f,
                        Col = col != null ? new Color(VolF(col, "r"), VolF(col, "g"), VolF(col, "b")) : Colors.White,
                        Shadow = sh != null && VolF(sh, "m_Type") > 0.5f,
                    });
                }
                else if (c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "EffectParent")
                {
                    try
                    {
                        if (mb.ToType()?["effect"] is System.Collections.IDictionary ep
                            && new PPtr<AssetStudio.Object>(System.Convert.ToInt32(ep["m_FileID"]), System.Convert.ToInt64(ep["m_PathID"]), mb.assetsFile).TryGet(out var eo) && eo is GameObject eg)
                            Walk(eg, xf, depth + 1);
                    }
                    catch { }
                }
            }
            if (g.m_Transform == null) return;
            foreach (var cr in g.m_Transform.m_Children)
                if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && cg.m_IsActive) Walk(cg, xf * LocalTransform(ct), depth + 1);
        }
        Walk(root, GTransform.Identity, 0);
        return list;
    }

    Light3D PlMakeLight(PlLight l, float energyMul)
    {
        Light3D lt;
        if (l.Type == 0)
            lt = new SpotLight3D { SpotRange = Mathf.Max(0.5f, l.Range), SpotAngle = Mathf.Clamp(l.Spot * 0.5f, 1f, 89f), SpotAngleAttenuation = l.Inner > 0f ? Mathf.Clamp(l.Inner / Mathf.Max(l.Spot, 1f) * 2f, 0.5f, 3f) : 1.2f };
        else
            lt = new OmniLight3D { OmniRange = Mathf.Max(0.5f, l.Range) };
        lt.Name = "Game_" + l.Name.Replace(' ', '_');
        lt.LightColor = l.Col; lt.LightEnergy = l.Intensity * energyMul; lt.ShadowEnabled = l.Shadow && l.Type == 0;
        lt.Transform = l.Xf;
        return lt;
    }

    // ---- torch ----
    // PiSelect hook: flame particles + light on the held torch (hold = the hotbar node, model = the world model under it).
    // The torch ENTITY prefab carries the same mesh (w_torch) plus the lit effects (flames, embers, smoke, point light) placed
    // on its head: they are mapped into the world model's space through w_torch.
    OmniLight3D PlayTorchFx(Node3D hold, Node3D model)
    {
        var ent = ResolveDataGo(PlTorchEnt);
        var wt = ent != null ? PlFind(ent, "w_torch") : null;
        var fx = ent != null ? PlFind(ent, "particleEffects") : null;
        var toModel = wt != null ? PlRootXf(ent, wt).AffineInverse() : GTransform.Identity;
        int built = 0;
        if (fx != null)
        {
            var fxRoot = new Node3D { Name = "TorchFlame", Transform = toModel * PlRootXf(ent, fx) };
            model.AddChild(fxRoot);
            void Walk(GameObject g, Node3D at, int depth)
            {
                if (g == null || depth > 12) return;
                g.EnsureLinks();
                AssetStudio.Object ps = null, psr = null;
                foreach (var cp in g.m_Components)
                    if (cp.TryGet<AssetStudio.Object>(out var c)) { if (c.type == ClassIDType.ParticleSystem) ps = c; else if (c.type == ClassIDType.ParticleSystemRenderer) psr = c; }
                if (ps != null && psr != null)
                {
                    var m = new FxMarker { Node = at, Ps = ps, Psr = psr };
                    if (FxBuild(m, true)) { _plFx.Add(m); built++; }
                }
                if (g.m_Transform == null) return;
                foreach (var cr in g.m_Transform.m_Children)
                    if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && cg.m_IsActive)
                    {
                        var n = new Node3D { Name = cg.m_Name, Transform = LocalTransform(ct) };
                        at.AddChild(n); Walk(cg, n, depth + 1);
                    }
            }
            Walk(fx, fxRoot, 0);
        }
        var gl = ent != null ? PlReadLights(ent).FirstOrDefault(l => l.Type == 2) : null;
        _plTorchE = gl != null ? gl.Intensity * PlTorchEnergy : 1.6f;
        var light = new OmniLight3D { Name = "TorchLight", LightColor = gl?.Col ?? new Color(1f, 0.62f, 0.3f), LightEnergy = _plTorchE, OmniRange = gl?.Range ?? 11f, ShadowEnabled = false,
            Transform = gl != null ? toModel * gl.Xf : new GTransform(Basis.Identity, new Vector3(0, 0.55f, 0)) };
        model.AddChild(light);
        GD.Print($"[playitems] torch flame: {built} particle systems from {PlTorchEnt}, light {(gl != null ? $"{gl.Name} I={gl.Intensity} R={gl.Range}" : "default")}");
        return light;
    }

    // ---- flashlight ----
    bool _plFlashHeld, _plFlashKey;

    // PiSelect hook: the beam is on while the flashlight is held (or toggled with F, PlayToggleFlashlight).
    void PlayFlashlight(bool held) { _plFlashHeld = held; PlayFlashApply(); }
    void PlayToggleFlashlight() { _plFlashKey = !_plFlashKey; PlayFlashApply(); GD.Print($"[play] flashlight={_plFlashKey || _plFlashHeld}"); }

    void PlayFlashApply()
    {
        bool on = _plFlashHeld || _plFlashKey;
        if (!on) { foreach (var l in _plFlash) if (GodotObject.IsInstanceValid(l)) l.Visible = false; return; }
        if (_plFlash.Count == 0 || !_plFlash.All(GodotObject.IsInstanceValid))
        {
            _plFlash.Clear();
            var vm = ResolveDataGo(PlFlashVm);
            var fx = vm != null ? PlFind(vm, "LightEffect_1P") : null;
            if (fx != null)
            {
                var at = PlRootXf(vm, fx);
                foreach (var l in PlReadLights(fx)) { l.Xf = at * l.Xf; var lt = PlMakeLight(l, PlFlashEnergy); _cam.AddChild(lt); _plFlash.Add(lt); }
            }
            GD.Print($"[playitems] flashlight: {string.Join(", ", _plFlash.Select(l => $"{l.Name} E={l.LightEnergy:F2} {(l is SpotLight3D s ? $"spot R={s.SpotRange:F1} A={s.SpotAngle:F0}" : l is OmniLight3D o ? $"omni R={o.OmniRange:F1}" : "")}"))}");
        }
        foreach (var l in _plFlash) l.Visible = true;
    }

    // PlayItemsExit hook.
    void PlayLightsExit()
    {
        foreach (var m in _plFx) FxFree(m);
        _plFx.Clear();
        foreach (var l in _plFlash) if (GodotObject.IsInstanceValid(l)) l.QueueFree();
        _plFlash.Clear(); _plFlashHeld = _plFlashKey = false;
    }
}
