using Godot;
using AssetStudio;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// One-shot effects the way the game plays them (impacts, explosions, muzzle flashes, gibs, footsteps, door sounds…):
// a selected effect prefab (assets/…/fx/…, …/effects/…) or the Effects Tester's effect (FxTester.cs) fires every few seconds:
//  • particle systems: non-looping ones emit once over their duration after their start delay (Unity Play()), looping ones run;
//    systems the game fills from code get a stand-in burst (ParticleFx.cs ScriptEmit)
//  • SoundPlayer one-shots: a weighted random clip with the definition's volume / pitch variation and start delay (looping
//    definitions keep playing through FxSound.cs)
//  • Light components: Omni / Spot lights with the game's colour / range; for a one-shot effect they flash and fade out
//    (TimedRemoval.removeDelay, else a short flash); looping effects keep theirs on
//  • DeferredDecal: a Godot Decal projected along the effect's forward with its material's colour / normal map
//  • ScreenRotate / ScreenBounce / ScreenFov / ExplosionScreenBounceFade: the camera shake, only when the tester's Camera
//    Shake is on (never on a plain selection)
// The repeat period is the effect's own EffectRecycle.recycleTime or its particle length, capped to 10 s.
public partial class Main
{
    sealed class FxExtraMarker { public Node3D Node; public AssetStudio.Object Comp; public int Kind; public string Cls; }
    const int FxXLight = 1, FxXDecal = 2, FxXShake = 3, FxXRecycle = 4, FxXTimed = 5, FxXLightEx = 6;
    readonly List<FxExtraMarker> _fxExtras = new();
    readonly Dictionary<(SerializedFile, long), int> _fxMbExtra = new();

    sealed class FxShot
    {
        public Node3D Root; public string Path;
        public List<FxMarker> Ps = new(); public List<FxSoundMarker> Snd = new(); public List<FxExtraMarker> Ex = new();
        public float Period = 3f, T = 999f; public bool Repeat = true, Fired;
        public readonly List<(float at, System.Action act)> Due = new();
        public readonly List<(Light3D l, float life, float age, float e0)> Lights = new();
        public readonly List<Node> Spawned = new();
        public readonly List<(FxExtraMarker x, float age)> Shakes = new();
        public float Now;
        public int Fires;
    }
    readonly List<FxShot> _fxShots = new();
    Node3D _fxTestRoot;   // FxTester.cs: the tester's effect (not a map instance)
    bool _fxShakeOn;      // FxTester.cs: Camera Shake
    float _fxShotVolume = 1f;
    float _fxCamFov0 = -1f;

    // Hook (FxCollect): lights, decals, screen shakes and recycle / removal timers of effect GameObjects.
    void FxExtraCollect(AssetStudio.Object c, Node3D node)
    {
        if (c.type == ClassIDType.Light) { _fxExtras.Add(new FxExtraMarker { Node = node, Comp = c, Kind = FxXLight, Cls = "Light" }); return; }
        if (c is not MonoBehaviour mb) return;
        var key = (mb.assetsFile, mb.m_PathID);
        if (!_fxMbExtra.TryGetValue(key, out int kind))
        {
            string n = mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : "";
            kind = n switch
            {
                "DeferredDecal" => FxXDecal,
                "ScreenRotate" or "ScreenBounce" or "ScreenFov" or "ExplosionScreenBounceFade" or "ScreenBounceFade" => FxXShake,
                "EffectRecycle" => FxXRecycle,
                "TimedRemoval" => FxXTimed,
                "LightEx" => FxXLightEx,
                _ => 0,
            };
            _fxMbExtra[key] = kind;
        }
        if (kind != 0)
        {
            string cls = mb.m_Script.TryGet(out var ms2) ? ms2.m_ClassName : "";
            _fxExtras.Add(new FxExtraMarker { Node = node, Comp = mb, Kind = kind, Cls = cls });
        }
    }

    static bool FxUnder(Node3D root, Node3D n) => GodotObject.IsInstanceValid(n) && (n == root || root.IsAncestorOf(n));

    // Effect prefabs keep some lights switched off (impact "PFX Light": the game turns them on by its light quality setting);
    // when an effect prefab is built (PlacePrefabXf) they become light markers at their place, so testing shows them.
    bool _fxBuildEffect;
    void FxInactiveLight(GameObject go, Node3D parent, AssetStudio.Transform ut)
    {
        if (parent == null || go.m_Components == null) return;
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c) || c.type != ClassIDType.Light) continue;
            var n = new Node3D { Name = go.m_Name, Transform = LocalTransform(ut) };
            parent.AddChild(n);
            _fxExtras.Add(new FxExtraMarker { Node = n, Comp = c, Kind = FxXLight, Cls = "Light" });
            foreach (var cp2 in go.m_Components)   // its removal timer
                if (cp2.TryGet<AssetStudio.Object>(out var c2) && c2 is MonoBehaviour) FxExtraCollect(c2, n);
            return;
        }
    }

    // ------------------------------------------------------------------ shots
    FxShot FxShotStart(Node3D root, string path, bool repeat)
    {
        var sh = new FxShot { Root = root, Path = path, Repeat = repeat };
        foreach (var m in _fxMarkers) if (m.Shot == null && FxUnder(root, m.Node)) { m.Shot = sh; sh.Ps.Add(m); }
        foreach (var s in _fxSounds) if (FxUnder(root, s.Node)) sh.Snd.Add(s);
        for (int i = _fxExtras.Count - 1; i >= 0; i--)
        {
            var x = _fxExtras[i];
            if (!GodotObject.IsInstanceValid(x.Node)) { _fxExtras.RemoveAt(i); continue; }
            if (FxUnder(root, x.Node)) sh.Ex.Add(x);
        }
        sh.Ex.Reverse();
        // period: the effect's recycle time, else the longest particle system (delay + duration + lifetime)
        float recycle = 0f, psEnd = 0f;
        foreach (var x in sh.Ex) if (x.Kind == FxXRecycle) { var t = x.Comp.ToType(); recycle = System.Math.Max(recycle, System.Math.Max(FxF(t, "recycleTime"), FxF(t, "detachTime"))); }
        foreach (var m in sh.Ps)
        {
            var s = m.Spec ??= FxSpecFor(m);
            if (s.Ok && !s.Looping) psEnd = System.Math.Max(psEnd, s.StartDelay + s.Duration + s.LifeMax);
        }
        sh.Period = System.Math.Clamp(System.Math.Max(recycle, psEnd) + 0.6f, 1.2f, 10f);
        _fxShots.Add(sh);
        GD.Print($"[fxshot] {System.IO.Path.GetFileName(path)}: {sh.Ps.Count} particle systems, {sh.Snd.Count} sound players, {sh.Ex.Count(x => x.Kind == FxXLight)} lights, {sh.Ex.Count(x => x.Kind == FxXDecal)} decals, {sh.Ex.Count(x => x.Kind == FxXShake)} shakes, period {sh.Period:F1}s");
        return sh;
    }

    void FxShotStop(FxShot sh)
    {
        foreach (var m in sh.Ps) { if (m.ShotBuilt) FxFree(m); m.Shot = null; m.ShotBuilt = false; }
        foreach (var (l, _, _, _) in sh.Lights) if (GodotObject.IsInstanceValid(l)) l.QueueFree();
        foreach (var n in sh.Spawned) if (GodotObject.IsInstanceValid(n)) n.QueueFree();
        sh.Lights.Clear(); sh.Spawned.Clear(); sh.Due.Clear(); sh.Shakes.Clear();
        _fxShots.Remove(sh);
        if (_fxShots.All(s => s.Shakes.Count == 0)) FxShakeApply(Vector2.Zero, 0f);
        _fxForce = true;   // the markers go back to the normal frozen / playing rules
    }

    // Selection change: selected effect prefabs (and the tester's effect) play as shots, everything else stops.
    void FxShotSync()
    {
        var want = new List<(Node3D root, string path)>();
        if (_fxEnabled)
        {
            var sel = _selection.Count > 0 ? _selection : (InstAlive(_selected) ? new List<Inst> { _selected } : new List<Inst>());
            foreach (var i in sel)
            {
                if (want.Count >= 8) break;
                if (!InstAlive(i)) continue;
                var p = InstPath(i);
                if (p != null && FxIsEffectPath(p)) want.Add((i.Node, p));
            }
            if (_fxTestRoot != null && GodotObject.IsInstanceValid(_fxTestRoot) && _fxTestRoot.IsInsideTree()) want.Add((_fxTestRoot, _fxTestPath));
        }
        foreach (var sh in _fxShots.ToArray()) if (!want.Any(w => w.root == sh.Root) || !GodotObject.IsInstanceValid(sh.Root)) FxShotStop(sh);
        foreach (var (root, path) in want) if (!_fxShots.Any(s => s.Root == root)) FxShotStart(root, path, root != _fxTestRoot || _fxTestRepeat);
    }

    // Hook (FxTick): fire, run due actions, fade lights, shake.
    void FxShotTick(float dt)
    {
        if (_fxShots.Count == 0) return;
        Vector2 shake = Vector2.Zero; float fov = 0f;
        foreach (var sh in _fxShots.ToArray())
        {
            if (!GodotObject.IsInstanceValid(sh.Root) || !sh.Root.IsInsideTree()) { FxShotStop(sh); continue; }
            sh.Now += dt; sh.T += dt;
            if (sh.T >= sh.Period && (sh.Repeat || !sh.Fired)) FxShotFire(sh);
            for (int i = sh.Due.Count - 1; i >= 0; i--)
                if (sh.Due[i].at <= sh.Now) { var a = sh.Due[i].act; sh.Due.RemoveAt(i); try { a(); } catch (System.Exception ex) { GD.Print("[fxshot] " + ex.Message); } }
            for (int i = sh.Lights.Count - 1; i >= 0; i--)
            {
                var (l, life, age, e0) = sh.Lights[i];
                if (!GodotObject.IsInstanceValid(l)) { sh.Lights.RemoveAt(i); continue; }
                if (life <= 0f) continue;   // stays on (looping effect)
                age += dt;
                if (age >= life) { l.QueueFree(); sh.Lights.RemoveAt(i); continue; }
                float k = age / life;
                l.LightEnergy = e0 * (k < 0.1f ? 1f : 1f - (k - 0.1f) / 0.9f);
                sh.Lights[i] = (l, life, age, e0);
            }
            for (int i = sh.Shakes.Count - 1; i >= 0; i--)
            {
                var (x, age) = sh.Shakes[i];
                age += dt;
                var t = x.Comp.ToType();
                float len = System.Math.Max(0.05f, FxF(t, "length", 1f));
                if (age >= len || !GodotObject.IsInstanceValid(x.Node)) { sh.Shakes.RemoveAt(i); continue; }
                float u = age / len;
                float near = _cam == null ? 0f : System.Math.Clamp(1f - _cam.GlobalPosition.DistanceTo(x.Node.GlobalPosition) / 60f, 0f, 1f);
                switch (x.Cls)
                {
                    case "ScreenRotate":
                        float sc = FxF(t, "scale", 1f) * near;
                        shake += new Vector2(FxCurve(FxD(t, "Yaw"), u), FxCurve(FxD(t, "Pitch"), u)) * 0.012f * sc;
                        break;
                    case "ScreenFov":
                        fov += FxCurve(FxD(t, "FovAdjustment"), u) * near;
                        break;
                    default:   // ScreenBounce / ExplosionScreenBounceFade / ScreenBounceFade
                        float amp = FxCurve(FxD(t, "bounceScale"), u) * 0.12f * near;
                        float sp = System.Math.Max(1f, FxCurve(FxD(t, "bounceSpeed"), u)) * 4f;
                        shake += new Vector2(Mathf.Sin(sh.Now * sp * 6.283f), Mathf.Cos(sh.Now * sp * 5.1f)) * amp;
                        break;
                }
                sh.Shakes[i] = (x, age);
            }
        }
        FxShakeApply(shake, fov);
    }

    void FxShakeApply(Vector2 off, float fov)
    {
        if (_cam == null) return;
        _cam.HOffset = Mathf.Clamp(off.X, -0.6f, 0.6f); _cam.VOffset = Mathf.Clamp(off.Y, -0.6f, 0.6f);
        if (System.Math.Abs(fov) > 0.01f) { if (_fxCamFov0 < 0f) _fxCamFov0 = _cam.Fov; _cam.Fov = Mathf.Clamp(_fxCamFov0 + fov, 20f, 120f); }
        else if (_fxCamFov0 > 0f) { _cam.Fov = _fxCamFov0; _fxCamFov0 = -1f; }
    }

    void FxShotFire(FxShot sh)
    {
        sh.T = 0f; sh.Fired = true; sh.Fires++;
        float now = sh.Now;
        // particles
        foreach (var m in sh.Ps)
        {
            if (!GodotObject.IsInstanceValid(m.Node) || !m.Node.IsInsideTree()) continue;
            var s = m.Spec ??= FxSpecFor(m);
            if (!s.Ok) continue;
            if (s.Looping) { if (m.Gp == null || !GodotObject.IsInstanceValid(m.Gp) || !m.Playing) { if (m.Gp != null) FxFree(m); FxBuild(m, true, true); } continue; }
            if (m.Gp == null || !GodotObject.IsInstanceValid(m.Gp) || !m.ShotBuilt) { if (m.Gp != null) FxFree(m); FxBuild(m, true, true); }
            var gp = m.Gp; if (gp == null) continue;
            gp.Emitting = false;
            sh.Due.Add((now + s.StartDelay, () => { if (GodotObject.IsInstanceValid(gp)) { gp.SpeedScale = 1f; gp.Restart(); gp.Emitting = true; } }));
        }
        // one-shot sounds
        foreach (var sm in sh.Snd)
        {
            if (!GodotObject.IsInstanceValid(sm.Node) || sm.Kind != 1) continue;
            var d = FxOneShotDef(sm);
            if (d == null) continue;
            float delay = d.DelayMin + (float)GD.Randf() * System.Math.Max(0f, d.DelayMax - d.DelayMin);
            var node = sm.Node;
            sh.Due.Add((now + delay, () => FxPlayOneShot(sh, node, d)));
        }
        // lights, decals, shakes
        bool oneShot = sh.Ex.Any(x => x.Kind == FxXRecycle) || sh.Ps.Any(m => m.Spec?.Ok == true && !m.Spec.Looping);
        foreach (var x in sh.Ex)
        {
            if (!GodotObject.IsInstanceValid(x.Node) || !x.Node.IsInsideTree()) continue;
            if (x.Kind == FxXLight)
            {
                if (!oneShot && sh.Lights.Any(l => GodotObject.IsInstanceValid(l.l) && l.l.GetParent() == x.Node)) continue;   // a looping effect's light stays on
                var l = FxMakeLight(x);
                if (l == null) continue;
                float life = 0f;
                if (oneShot)
                {
                    var tr = sh.Ex.FirstOrDefault(o => o.Kind == FxXTimed && o.Node == x.Node);
                    life = tr != null ? System.Math.Clamp(FxF(tr.Comp.ToType(), "removeDelay", 0.2f), 0.05f, 5f) : 0.35f;
                }
                x.Node.AddChild(l);
                sh.Lights.Add((l, life, 0f, l.LightEnergy));
            }
            else if (x.Kind == FxXDecal)
            {
                if (sh.Spawned.Any(n => GodotObject.IsInstanceValid(n) && n.GetParent() == x.Node)) continue;
                var dc = FxMakeDecal(x);
                if (dc != null) { x.Node.AddChild(dc); sh.Spawned.Add(dc); }
            }
            else if (x.Kind == FxXShake && _fxShakeOn && sh.Root == _fxTestRoot && FxI(x.Comp.ToType(), "m_Enabled", 1) != 0)
                sh.Shakes.Add((x, 0f));
        }
    }

    // ------------------------------------------------------------------ one-shot sounds
    sealed class FxSndClip { public AudioClip Ac; public AudioStream St; public string Name = ""; public double Len; }   // St = Ferrite clip (decoded, plays once)
    sealed class FxSndDef { public List<(FxSndClip clip, float w)> Clips = new(); public float Vol = 1f, VolVar, Pitch = 1f, PitchVar, DelayMin, DelayMax; public bool Loop; public string Name = ""; }
    readonly Dictionary<(SerializedFile, long), FxSndDef> _fxOneShotDefs = new();
    readonly Dictionary<(SerializedFile, long), AudioStream> _fxOnceStreams = new();

    FxSndDef FxOneShotDef(FxSoundMarker sm)
    {
        if (sm.Mb == null) return FxOneShotDefF(sm);   // FerriteFx.cs
        var key = (sm.Mb.assetsFile, sm.Mb.m_PathID);
        if (_fxOneShotDefs.TryGetValue(key, out var d)) return d;
        d = null;
        try
        {
            var t = sm.Mb.ToType();
            d = FxSoundDefOf(sm.Mb, FxD(t, "soundDefinition"));
            if (d != null) { d.DelayMin = FxF(t, "minStartDelay"); d.DelayMax = FxF(t, "maxStartDelay"); if (d.Loop) d = null; }
        }
        catch (System.Exception ex) { GD.Print("[fxshot] sound: " + ex.Message); d = null; }
        _fxOneShotDefs[key] = d;
        return d;
    }

    static FxSndDef FxSoundDefOf(AssetStudio.Object owner, IDictionary pp)
    {
        if (FxRef(owner, pp) is not MonoBehaviour def) return null;
        var t = def.ToType();
        if (t == null || t["weightedAudioClips"] is not IList clips || clips.Count == 0) return null;
        var d = new FxSndDef { Loop = FxB(t, "loop"), Vol = FxF(t, "volume", 1f), VolVar = FxF(t, "volumeVariation"), Pitch = FxF(t, "pitch", 1f), PitchVar = FxF(t, "pitchVariation"), Name = def.m_Name ?? "" };
        foreach (var c in clips)
            if (c is IDictionary cd && FxRef(def, FxD(cd, "audioClip")) is AudioClip ac) d.Clips.Add((FxSndClipOf(ac), System.Math.Max(0.001f, FxF(cd, "weight", 1f))));
        return d.Clips.Count == 0 ? null : d;
    }

    // The decoded clip without its loop (FxSound.cs decodes looping streams for ambience).
    AudioStream FxOnceStream(AudioClip ac)
    {
        var key = (ac.assetsFile, ac.m_PathID);
        if (_fxOnceStreams.TryGetValue(key, out var st)) return st;
        var t = FxClip(ac);
        if (!t.IsCompleted) return null;
        st = t.Result switch
        {
            AudioStreamOggVorbis o => FxNoLoop((AudioStreamOggVorbis)o.Duplicate()),
            AudioStreamWav w => FxNoLoop((AudioStreamWav)w.Duplicate()),
            _ => null,
        };
        _fxOnceStreams[key] = st;
        return st;
    }
    static AudioStream FxNoLoop(AudioStreamOggVorbis o) { o.Loop = false; return o; }
    static AudioStream FxNoLoop(AudioStreamWav w) { w.LoopMode = AudioStreamWav.LoopModeEnum.Disabled; return w; }

    static FxSndClip FxSndClipOf(AudioClip ac) => new() { Ac = ac, Name = ac.m_Name, Len = ac.m_Length };

    static FxSndClip FxPickClip(FxSndDef d)
    {
        float tot = d.Clips.Sum(c => c.w), r = (float)GD.Randf() * tot;
        foreach (var (c, w) in d.Clips) { r -= w; if (r <= 0f) return c; }
        return d.Clips[^1].clip;
    }

    void FxPlayOneShot(FxShot sh, Node3D node, FxSndDef d, FxSndClip pick = null)
    {
        if (!GodotObject.IsInstanceValid(node) || !node.IsInsideTree()) return;
        var ac = pick ?? FxPickClip(d);
        var st = ac.Ac == null ? ac.St : FxOnceStream(ac.Ac);
        if (st == null)
        {
            if (ac.Ac == null) return;
            // still decoding (first play): try again shortly
            var tk = FxClip(ac.Ac);
            if (!tk.IsCompleted && sh != null) sh.Due.Add((sh.Now + 0.1f, () => FxPlayOneShot(sh, node, d, ac)));
            return;
        }
        float vol = d.Vol * (1f + ((float)GD.Randf() * 2f - 1f) * d.VolVar) * _fxShotVolume;
        var p = new AudioStreamPlayer3D
        {
            Name = "FxOneShot", Stream = st, VolumeDb = Mathf.LinearToDb(System.Math.Clamp(vol, 0.01f, 2f)),
            PitchScale = System.Math.Clamp(d.Pitch * (1f + ((float)GD.Randf() * 2f - 1f) * d.PitchVar), 0.3f, 3f),
            UnitSize = 10f, MaxDistance = 200f, AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
        };
        node.AddChild(p);
        p.Finished += () => { if (GodotObject.IsInstanceValid(p)) p.QueueFree(); };
        p.Play();
        sh?.Spawned.Add(p);
        _fxOneShotsPlayed++;
    }
    int _fxOneShotsPlayed;

    // ------------------------------------------------------------------ lights / decals
    Light3D FxMakeLight(FxExtraMarker x)
    {
        if (x.Comp.ToType() is not IDictionary d) return null;
        if (FxI(d, "m_Enabled", 1) == 0) return null;
        int type = FxI(d, "m_Type", 2);
        if (type == 1) return null;   // directional (sun-like): not for an effect
        float range = FxF(d, "m_Range", 5f);
        if (range < 0.1f) return null;
        var col = FxD(d, "m_Color");
        var c = col != null ? new Color(FxF(col, "r", 1f), FxF(col, "g", 1f), FxF(col, "b", 1f)) : Colors.White;
        Light3D lt = type == 0
            ? new SpotLight3D { SpotRange = range, SpotAngle = Mathf.Clamp(FxF(d, "m_SpotAngle", 30f) * 0.5f, 1f, 89f) }
            : new OmniLight3D { OmniRange = range };
        lt.Name = "FxLight"; lt.LightColor = c; lt.LightEnergy = FxF(d, "m_Intensity", 1f) * 1.5f; lt.ShadowEnabled = false;
        return lt;
    }

    Decal FxMakeDecal(FxExtraMarker x)
    {
        var t = x.Comp.ToType();
        if (FxRef(x.Comp, FxD(t, "material")) is not AssetStudio.Material um) return null;
        Godot.Texture2D alb = null, nrm = null;
        foreach (var kv in um.m_SavedProperties?.m_TexEnvs ?? System.Array.Empty<KeyValuePair<string, AssetStudio.UnityTexEnv>>())
        {
            if (kv.Value.m_Texture.m_PathID == 0) continue;
            if (alb == null && kv.Key is "_MainTex" or "_BaseMap") alb = GetGodotTexture(kv.Value.m_Texture, out _);
            else if (nrm == null && kv.Key is "_BumpMap" or "_NormalMap") nrm = GetGodotTexture(kv.Value.m_Texture, out _);
        }
        if (alb == null) return null;
        MatColorUsed(um, "_Color", out var col);
        // Unity's decal box projects along its -Z (into the surface the effect faces); Godot's Decal projects along -Y.
        var dc = new Decal
        {
            Name = "FxDecal", TextureAlbedo = alb, TextureNormal = nrm, Modulate = col.A > 0.01f ? col : Colors.White,
            Size = new Vector3(1f, 1f, 1f), NormalFade = 0.3f, UpperFade = 0.1f, LowerFade = 0.1f,
            Transform = new Transform3D(new Basis(new Vector3(1, 0, 0), new Vector3(0, 0, -1), new Vector3(0, 1, 0)), Vector3.Zero),
        };
        return dc;
    }

}
