using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System.Text;

namespace RustBuild;

// Ferrite ports of the Recurse collect-time hooks: sound emitters (FxSound.cs), biome visuals
// (Main.WorldLayers.cs ApplyBiomeVisuals / BiomeVariantSkips) and the play-mode tag layer
// (PlayWorld.cs ScanPlayTag / PlayTagGo). Unity reads those from AssetStudio MonoBehaviour graphs;
// the ferrite stand-in carries none, so class names come from the ScriptIndex and fields from
// cooked values. The scan runs ONCE per prefab (cached by path — a 71k-instance map rebuilds the
// same few hundred prefabs); per instance only the cheap lookups + biome choice run. The hosts
// that keep AssetStudio objects (IOSim / Sim / EnvFx / animated doors) take them from the data shim (FerritePlay.cs).
public partial class Main
{
    sealed class FerriteBuildFx
    {
        public readonly Dictionary<int, List<(int mbIdx, int kind)>> Sounds = new();   // goIdx -> SoundPlayer(1)/AmbienceEmitter(2)
        public readonly Dictionary<int, int[]> Biome = new();                          // goIdx -> [arid, temperate, tundra, arctic, default, ovrSlot] object indices (-1 = none)
        public readonly HashSet<int> BiomeGos = new();                                 // goIdx carrying BiomeVisuals (suppresses suffix variant matching)
        public readonly Dictionary<int, (int tag, bool hasVol, Vector3 c, Vector3 s)> Tags = new();
        public string Path;
        public readonly Dictionary<int, AssetStudio.GameObject> PlayGos = new();       // goIdx play mode registers (doors, electrical, volumes…) -> shim GameObject, made on first build (FerritePlay.cs)
        public readonly Dictionary<int, (List<VolSpec> specs, bool safeZone)> Cols = new();   // goIdx -> collider templates (FerriteCollectColliders)
    }

    readonly Dictionary<string, FerriteBuildFx> _ferriteFxCache = new(System.StringComparer.OrdinalIgnoreCase);
    readonly HashSet<int> _ferriteBiomeSkip = new();     // cooked object indices: biome variants not drawn in this build
    readonly HashSet<int> _ferriteBiomeKeep = new();     // cooked object indices: chosen variants (drawn although saved inactive)
    readonly Dictionary<(PinnedBlob, int), List<(System.Threading.Tasks.Task<AudioStream> clip, float vol)>> _fxSoundDefsF = new();
    readonly Dictionary<AssetGuid, AudioStream> _fxClipsF = new();

    // ---- scan (once per prefab path) ----

    unsafe FerriteBuildFx FerriteFxFor(string path, PinnedBlob blob)
    {
        if (_ferriteFxCache.TryGetValue(path, out var fx)) return fx;
        fx = new FerriteBuildFx { Path = path };
        try
        {
            if (_ferriteSi != null && CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca))
            {
                var si = FerriteSiView();
                if (si.IsValid)
                {
                    for (int o = 0; o < ca.ObjectCount; o++)
                    {
                        if ((ca.Object(o).Flags & CookedObjectFlags.GameObject) == 0) continue;
                        var comps = ca.ComponentsOf(o);
                        if (WheelGoNames.Contains(FerriteText(ca, ca.FieldsOf(o), "m_Name"u8) ?? "")) fx.PlayGos[o] = null;
                        for (int c = 0; c < comps.Length; c++)
                        {
                            int co = comps[c];
                            if (ca.Object(co).ClassId == ClAnimator) fx.PlayGos[o] = null;
                            if (ca.Object(co).ClassId != ClMonoBehaviour) continue;
                            string cls = FerriteClassAt(ca, co, si, true);
                            if (cls == null) continue;
                            if (FerritePlayClass(cls)) fx.PlayGos[o] = null;
                            var gf = ca.FieldsOf(co);
                            switch (cls)
                            {
                                case "SoundPlayer":
                                    if (!fx.Sounds.TryGetValue(o, out var sl)) fx.Sounds[o] = sl = new List<(int, int)>();
                                    sl.Add((co, 1));
                                    break;
                                case "AmbienceEmitter":
                                    if (!fx.Sounds.TryGetValue(o, out var sl2)) fx.Sounds[o] = sl2 = new List<(int, int)>();
                                    sl2.Add((co, 2));
                                    break;
                                case "BiomeVisuals":
                                    fx.BiomeGos.Add(o);
                                    fx.Biome[o] = FerriteBiomeRefs(ca, gf);
                                    break;
                                case "TerrainCollisionTrigger":
                                case "TriggerLadder":
                                case "EnvironmentVolume":
                                case "EnvironmentVolumeTrigger":
                                    FerriteTagScan(fx, o, cls, gf);
                                    break;
                            }
                        }
                    }
                }
            }
        }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] fx scan '{path}' failed: {ex.Message}"); }
        _ferriteFxCache[path] = fx;
        return fx;
    }

    // ApplyBiomeVisuals field read: Arid/Temperate/Tundra/Arctic are LocalRefs to variant GameObject
    // indices in this cooked asset; slot 4 = the first ACTIVE variant (Rust's default choice), slot 5 =
    // the OverrideBiome/ToOverride slot (-1 = none). TerrainBiome.Enum flags map 1/2/4/8 -> slot 0..3.
    unsafe int[] FerriteBiomeRefs(CookedAsset ca, CookedBlock gf)
    {
        var r = new int[6];
        r[5] = -1;
        string[] names = { "Arid", "Temperate", "Tundra", "Arctic" };
        for (int s = 0; s < 4; s++)
        {
            if (!gf.TryGet(Encoding.UTF8.GetBytes(names[s]), out var v) || v.Kind != CookedValueKind.LocalRef) continue;
            int lo = v.LocalObject;
            if (lo <= 0 || (ca.Object(lo).Flags & CookedObjectFlags.GameObject) == 0) continue;
            r[s] = lo;
            if (r[4] == 0 && FerriteFieldBool(ca, ca.FieldsOf(lo), "m_IsActive"u8, true)) r[4] = lo;
        }
        if (gf.TryGet("OverrideBiome"u8, out var ov) && FerriteInt(ov, out int ovV) && ovV != 0
            && gf.TryGet("ToOverride"u8, out var to) && FerriteInt(to, out int toV))
            r[5] = toV switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => -1 };
        return r;
    }

    // ScanPlayTag field reads: TerrainCollisionTrigger / TriggerLadder tags + EnvironmentVolume Center/Size.
    unsafe void FerriteTagScan(FerriteBuildFx fx, int goIdx, string cls, CookedBlock gf)
    {
        fx.Tags.TryGetValue(goIdx, out var cur);
        int tag = cur.tag;
        if (cls == "TerrainCollisionTrigger") tag = TagTerrainIgnore;
        else if (cls == "TriggerLadder") tag = TagLadder;
        bool hasVol = cur.hasVol; Vector3 c = cur.c, s = cur.s;
        if ((cls == "EnvironmentVolume" || cls == "EnvironmentVolumeTrigger") && !hasVol
            && gf.TryGet("Center"u8, out var cv) && gf.TryGet("Size"u8, out var sv)
            && FerriteVec3(cv, out Vector3 ctr) && FerriteVec3(sv, out Vector3 siz))
        {
            ctr.Z = -ctr.Z;   // Unity local -> Godot (VolVec3 parity)
            c = ctr; s = siz.Abs(); hasVol = true;
        }
        if (tag != 0 || hasVol) fx.Tags[goIdx] = (tag, hasVol, c, s);
    }

    // ---- per-instance application (FerriteBuildGo) ----

    // Sound markers + biome variant choice + play tags for one GameObject (Unity: FxCollect /
    // ApplyBiomeVisuals / PlayTagGo). layer feeds the EnvironmentVolume box trigger's VolSpec.
    void FerriteBuildFxApply(FerriteBuildFx fx, PinnedBlob blob, CookedAsset ca, int goIndex, Node3D node, int layer, int vs0)
    {
        if (fx == null || node == null) return;
        if (fx.PlayGos.Count > 0) FerritePlayTag(fx, goIndex, node);   // FerritePlay.cs: doors, electrical, environment volumes
        if (fx.Sounds.TryGetValue(goIndex, out var snds))
            foreach (var (mbIdx, kind) in snds)
                _fxSounds.Add(new FxSoundMarker { Node = node, Kind = kind, FBlob = blob, FMbIdx = mbIdx });
        if (fx.Biome.TryGetValue(goIndex, out var refs))
        {
            // Rust SetChoice parity: the override slot wins, else the biome slot, else the first active
            // variant; an empty slot for the biome destroys every variant; the chosen one is kept even
            // when saved inactive. _curBiome was set by BeginInstanceBiome for this instance.
            int b = refs[5] >= 0 ? refs[5] : (_curBiome <= 3 ? _curBiome : -1);
            int keep = b >= 0 ? refs[b] : refs[4];
            _ferriteBiomeChose = true;
            for (int i = 0; i < 4; i++) if (refs[i] != 0 && refs[i] != keep) _ferriteBiomeSkip.Add(refs[i]);
            if (keep != 0) _ferriteBiomeKeep.Add(keep);
        }
        if (fx.Tags.TryGetValue(goIndex, out var tg) && tg.tag != 0)
        {
            if (tg.tag == TagTerrainIgnore && tg.hasVol)
            {
                // EnvironmentVolume.UpdateTrigger: the volume's Center/Size become the (box) trigger
                var s = new VolSpec { Host = node, Center = tg.c, Size = tg.s, Kind = 0, Trigger = true, Layer = layer };
                _volSpecs.Add(s); _specTags[s] = tg.tag;
                return;
            }
            for (int i = vs0; i < _volSpecs.Count; i++) if (_volSpecs[i].Trigger) _specTags[_volSpecs[i]] = tg.tag;
        }
    }

    // BiomeVariantSkips parity (suffix-named variants: foo_temperate/foo_arid/…): the indices of the
    // child GameObjects to skip. kidNames parallels kids; _curBiome selects (exact biome, then
    // Temperate, then the unsuffixed base). Null when there is no variant group.
    // _ferriteBiomeChose: a build picked a biome variant, so Server Spawns makes one template per biome (SpWalkFerrite), as on Unity.
    bool _ferriteBiomeChose;
    unsafe HashSet<int> FerriteBiomeVariantSkips(CookedAsset ca, System.ReadOnlySpan<int> kids, string[] kidNames)
    {
        Dictionary<string, List<(int idx, int biome)>> groups = null;
        var plain = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase); bool bySpot = false;
        for (int i = 0; i < kids.Length && !bySpot; i++) bySpot = BiomeSuffixIndex(kidNames[i] ?? "") >= 0 && !seen.Add(kidNames[i]);
        for (int i = 0; i < kids.Length; i++)
        {
            string n = kidNames[i] ?? "";
            int bi = BiomeSuffixIndex(n, out string prefix);
            string spot = bySpot ? BiomeSpot(FerriteLocalTransform(ca, kids[i]).Origin) : "";
            if (bi < 0) { plain.TryAdd(n + spot, kids[i]); continue; }
            prefix += spot;
            bi = SuffixBiome(bi);
            groups ??= new(System.StringComparer.OrdinalIgnoreCase);
            if (!groups.TryGetValue(prefix, out var list)) groups[prefix] = list = new List<(int, int)>();
            list.Add((kids[i], bi));
        }
        if (groups == null) return null;
        HashSet<int> skip = null;
        foreach (var (prefix, list) in groups)
        {
            int baseGo = plain.TryGetValue(prefix, out int bg) ? bg : -1;
            if (list.Count < 2 && baseGo < 0) continue;   // a lone "_arid"-named child is not a variant set
            _ferriteBiomeChose = true;
            int chosen = FerriteFindBiome(list, _curBiome);
            if (chosen < 0) chosen = FerriteFindBiome(list, 1);
            if (chosen < 0) chosen = baseGo >= 0 ? baseGo : (list.Count > 0 ? list[0].idx : -1);
            if (chosen >= 0 && !FerriteFieldBool(ca, ca.FieldsOf(chosen), "m_IsActive"u8, true))
            {
                bool anyActive = baseGo >= 0 && FerriteFieldBool(ca, ca.FieldsOf(baseGo), "m_IsActive"u8, true);
                if (!anyActive) foreach (var v in list) if (v.idx != chosen && FerriteFieldBool(ca, ca.FieldsOf(v.idx), "m_IsActive"u8, true)) { anyActive = true; break; }
                if (anyActive) _ferriteBiomeKeep.Add(chosen);
            }
            skip ??= new HashSet<int>();
            foreach (var v in list) if (v.idx != chosen) skip.Add(v.idx);
            if (baseGo >= 0 && baseGo != chosen) skip.Add(baseGo);
        }
        return skip;
    }

    static int FerriteFindBiome(List<(int idx, int biome)> list, int biome)
    {
        foreach (var v in list) if (v.biome == biome) return v.idx;
        return -1;
    }

    // ---- sound (FxSound.cs parity) ----

    // Looping defs of a SoundPlayer / AmbienceEmitter marker on the cooked graph — same rules as
    // FxSoundDefsFor (looping definitions only, ≤4 clips, volume). SoundPlayer: soundDefinition ->
    // SoundDefinition asset. AmbienceEmitter: baseAmbience -> ambience-list asset (defs) ->
    // ambience-def assets (sounds) -> SoundDefinition assets. Clips decode synchronously (FACL:
    // Vorbis = a standard Ogg stream, Pcm16 = raw 16-bit) — LoadFromBuffer only parses headers.
    unsafe void FxSoundDefsFerrite(FxSoundMarker s)
    {
        var key = (s.FBlob, s.FMbIdx);
        if (_fxSoundDefsF.TryGetValue(key, out var cached)) { foreach (var e in cached) s.Pending.Add(e); return; }
        var res = new List<(System.Threading.Tasks.Task<AudioStream>, float)>();
        _fxSoundDefsF[key] = res;
        try
        {
            if (CookedAsset.TryOpen(s.FBlob.Pointer, s.FBlob.Length, out CookedAsset ca))
            {
                var gf = ca.FieldsOf(s.FMbIdx);
                if (s.Kind == 1)
                {
                    if (gf.TryGet("soundDefinition"u8, out var dv) && FerriteTryRef(dv, out var dg, out _))
                        FxSoundAddDefF(dg, res);
                }
                else if (gf.TryGet("baseAmbience"u8, out var av) && FerriteTryRef(av, out var ag, out _))
                {
                    if (FerriteOpenDataRef(ag, out CookedAsset list))
                    {
                        int li = FerriteFirstMb(list);
                        if (li >= 0 && list.FieldsOf(li).TryGet("defs"u8, out var defsV)
                            && defsV.Kind == CookedValueKind.List && defsV.TryGetBlock(out var defs))
                            for (int i = 0; i < defs.Count && res.Count < 4; i++)
                            {
                                if (!FerriteTryRef(defs[i], out var dg2, out _)) continue;
                                if (!FerriteOpenDataRef(dg2, out CookedAsset def)) continue;
                                int si2 = FerriteFirstMb(def);
                                if (si2 < 0) continue;
                                var sgf = def.FieldsOf(si2);
                                if (!sgf.TryGet("sounds"u8, out var soundsV) || soundsV.Kind != CookedValueKind.List
                                    || !soundsV.TryGetBlock(out var sounds)) continue;
                                for (int j = 0; j < sounds.Count && res.Count < 4; j++)
                                    if (FerriteTryRef(sounds[j], out var sdg, out _)) FxSoundAddDefF(sdg, res);
                            }
                    }
                }
            }
        }
        catch (System.Exception ex) { GD.Print($"[fxsound] ferrite: {ex.Message}"); }
        foreach (var e in res) s.Pending.Add(e);
    }

    // One SoundDefinition Data asset: looping only (FxAddSoundDef parity), first weighted clip + volume.
    unsafe void FxSoundAddDefF(AssetGuid guid, List<(System.Threading.Tasks.Task<AudioStream>, float)> res)
    {
        if (res.Count >= 4) return;
        if (!FerriteOpenDataRef(guid, out CookedAsset ca)) return;
        int o = FerriteFirstMb(ca);
        if (o < 0) return;
        var gf = ca.FieldsOf(o);
        if (!FerriteFieldBool(ca, gf, "loop"u8, false)) return;
        if (!gf.TryGet("weightedAudioClips"u8, out var clipsV) || clipsV.Kind != CookedValueKind.List
            || !clipsV.TryGetBlock(out var clips) || clips.Count == 0) return;
        var first = clips[0];
        if (first.Kind != CookedValueKind.Map || !first.TryGetBlock(out var em)) return;
        if (!em.TryGet("audioClip"u8, out var cv) || !FerriteTryRef(cv, out var cg, out _)) return;
        float vol = 1f;
        if (gf.TryGet("volume"u8, out var vv) && (!FerriteSingle(vv, out vol) || vol <= 0f)) vol = 1f;
        res.Add((System.Threading.Tasks.Task.FromResult(FxClipF(cg)), vol));
    }

    // One-shot SoundPlayer of an effect (FxOneShotDef parity): every weighted clip with volume / pitch variation and start delay.
    readonly Dictionary<(PinnedBlob, int), FxSndDef> _fxOneShotDefsF = new();
    unsafe FxSndDef FxOneShotDefF(FxSoundMarker sm)
    {
        var key = (sm.FBlob, sm.FMbIdx);
        if (_fxOneShotDefsF.TryGetValue(key, out var d)) return d;
        d = null;
        try
        {
            if (sm.FBlob != null && CookedAsset.TryOpen(sm.FBlob.Pointer, sm.FBlob.Length, out CookedAsset ca))
            {
                var gf = ca.FieldsOf(sm.FMbIdx);
                if (gf.TryGet("soundDefinition"u8, out var dv) && FerriteTryRef(dv, out var dg, out _)) d = FxSoundDefOfF(dg);
                if (d != null) { d.DelayMin = FxNumF(gf, "minStartDelay"u8, 0f); d.DelayMax = FxNumF(gf, "maxStartDelay"u8, 0f); if (d.Loop) d = null; }
            }
        }
        catch (System.Exception ex) { GD.Print("[fxshot] ferrite sound: " + ex.Message); d = null; }
        return _fxOneShotDefsF[key] = d;
    }

    // A looping SoundPlayer / AmbienceEmitter shown in the Effect Tester's clip list.
    unsafe FxSndDef FxLoopDefInfoF(FxSoundMarker sm)
    {
        var d = new FxSndDef { Name = sm.Node.Name, Loop = true };
        try
        {
            if (sm.Kind == 1 && sm.FBlob != null && CookedAsset.TryOpen(sm.FBlob.Pointer, sm.FBlob.Length, out CookedAsset ca)
                && ca.FieldsOf(sm.FMbIdx).TryGet("soundDefinition"u8, out var dv) && FerriteTryRef(dv, out var dg, out _)) return FxSoundDefOfF(dg);
            var tmp = new FxSoundMarker { Node = sm.Node, Kind = sm.Kind, FBlob = sm.FBlob, FMbIdx = sm.FMbIdx };
            FxSoundDefsFerrite(tmp);
            foreach (var (clip, _) in tmp.Pending)
                if (clip.Result is AudioStream st) d.Clips.Add((new FxSndClip { St = FxOnceF(st), Name = "clip " + (d.Clips.Count + 1), Len = st.GetLength() }, 1f));
        }
        catch (System.Exception ex) { GD.Print("[fxshot] ferrite sound: " + ex.Message); }
        return d.Clips.Count == 0 ? null : d;
    }

    unsafe FxSndDef FxSoundDefOfF(AssetGuid guid)
    {
        if (!FerriteOpenDataRef(guid, out CookedAsset ca)) return null;
        int o = FerriteFirstMb(ca);
        if (o < 0) return null;
        var gf = ca.FieldsOf(o);
        if (!gf.TryGet("weightedAudioClips"u8, out var clipsV) || clipsV.Kind != CookedValueKind.List || !clipsV.TryGetBlock(out var clips) || clips.Count == 0) return null;
        var d = new FxSndDef
        {
            Loop = FerriteFieldBool(ca, gf, "loop"u8, false), Vol = FxNumF(gf, "volume"u8, 1f), VolVar = FxNumF(gf, "volumeVariation"u8, 0f),
            Pitch = FxNumF(gf, "pitch"u8, 1f), PitchVar = FxNumF(gf, "pitchVariation"u8, 0f),
        };
        for (int i = 0; i < clips.Count; i++)
        {
            if (clips[i].Kind != CookedValueKind.Map || !clips[i].TryGetBlock(out var em) || !em.TryGet("audioClip"u8, out var cv) || !FerriteTryRef(cv, out var cg, out _)) continue;
            if (FxClipF(cg) is not AudioStream st) continue;
            string name = "clip " + (i + 1);
            var pin = FerriteBlobByGuid(cg);
            if (pin != null && CookedAudioClip.TryOpen(pin.Pointer, pin.Length, out CookedAudioClip ac)) name = Encoding.UTF8.GetString(ac.Name.ToArray());
            d.Clips.Add((new FxSndClip { St = FxOnceF(st), Name = name, Len = st.GetLength() }, System.Math.Max(0.001f, FxNumF(em, "weight"u8, 1f))));
        }
        if (d.Clips.Count > 0 && d.Name.Length == 0) d.Name = d.Clips[0].clip.Name;
        return d.Clips.Count == 0 ? null : d;
    }

    static AudioStream FxOnceF(AudioStream st) => st switch
    {
        AudioStreamOggVorbis o => FxNoLoop((AudioStreamOggVorbis)o.Duplicate()),
        AudioStreamWav w => FxNoLoop((AudioStreamWav)w.Duplicate()),
        _ => null,
    };

    static float FxNumF(CookedBlock gf, System.ReadOnlySpan<byte> name, float def) => gf.TryGet(name, out var v) && FerriteSingle(v, out float f) ? f : def;

    // FACL clip -> Godot stream (cached per guid): Vorbis = standard Ogg, Pcm16 = raw 16-bit samples.
    unsafe AudioStream FxClipF(AssetGuid guid)
    {
        if (_fxClipsF.TryGetValue(guid, out var st)) return st;
        st = null;
        _fxClipsF[guid] = st;
        var pin = FerriteBlobByGuid(guid);
        if (pin == null) return null;
        try
        {
            if (CookedAudioClip.TryOpen(pin.Pointer, pin.Length, out CookedAudioClip clip))
            {
                var h = clip.Header;
                var data = clip.Data.ToArray();
                if (h.Encoding == AudioClipEncoding.Vorbis)
                {
                    var ogg = AudioStreamOggVorbis.LoadFromBuffer(data);
                    if (ogg != null) { ogg.Loop = true; st = ogg; }
                }
                else if (h.Encoding == AudioClipEncoding.Pcm16 && h.Channels > 0 && data.Length >= 2 * h.Channels)
                {
                    st = new AudioStreamWav
                    {
                        Format = AudioStreamWav.FormatEnum.Format16Bits,
                        MixRate = h.Frequency > 0 ? h.Frequency : 44100,
                        Stereo = h.Channels == 2,
                        Data = data,
                        LoopMode = AudioStreamWav.LoopModeEnum.Forward,
                        LoopBegin = 0,
                        LoopEnd = data.Length / (2 * h.Channels),
                    };
                }
                if (st == null)
                    GD.Print($"[fxsound] ferrite: clip '{Encoding.UTF8.GetString(clip.Name.ToArray())}' not decodable (encoding {h.Encoding})");
            }
        }
        catch (System.Exception ex) { GD.Print($"[fxsound] ferrite clip {guid}: {ex.Message}"); }
        _fxClipsF[guid] = st;
        return st;
    }

    // The SoundDefinition / AmbienceDefinition Data assets a guid ref points at (guid-only index;
    // the pins are cached in _ferriteAssets, so the opened view stays valid).
    unsafe bool FerriteOpenDataRef(AssetGuid guid, out CookedAsset ca)
    {
        var pin = FerriteBlobByGuid(guid);
        ca = default;
        return pin != null && CookedAsset.TryOpen(pin.Pointer, pin.Length, out ca);
    }

    static int FerriteFirstMb(CookedAsset ca)
    {
        for (int o = 0; o < ca.ObjectCount; o++)
            if (ca.Object(o).ClassId == ClMonoBehaviour) return o;
        return -1;
    }

    // Dev FX smoke (env RUSTBUILD_FX_SMOKE="path1;path2"): builds the listed prefabs and reports the
    // collect-hook results — sound markers + their decoded defs, the biome variant choice under a forced
    // arid biome (variant names actually built), and play-tag specs. Never runs unless the env var is set.
    void FerriteFxSmoke(string csv)
    {
        bool lodSave = _perf.LodOn;
        _perf.LodOn = true;   // LOD ranges only build while Game LOD is on (PerfLodBuild gate, Lod.cs)
        try { FerriteFxSmokeInner(csv); }
        finally { _perf.LodOn = lodSave; }
    }

    void FerriteFxSmokeInner(string csv)
    {
        foreach (var path in CsvPaths(csv))
        {
            var sgo = FerriteSentinelGo(path);
            if (sgo == null) { GD.Print($"[smoke-fx] '{path}': no stand-in"); continue; }
            var fx = FerriteBlobByPath(path) is { } fb ? FerriteFxFor(path, fb) : null;
            if (fx != null)
                foreach (var kv in fx.Biome)
                    GD.Print($"[smoke-fx]   biome go {kv.Key}: [{string.Join(",", kv.Value)}] (arid,temp,tundra,arctic,default,ovrSlot)");
            int fx0 = _fxMarkers.Count;
            int sounds0 = _fxSounds.Count, tags0 = _specTags.Count;
            var node = PlacePrefab(sgo, path, Vector3.Zero, 0f);
            int sounds = _fxSounds.Count - sounds0, tags = _specTags.Count - tags0;
            var psDesc = new StringBuilder();
            for (int i = fx0; i < _fxMarkers.Count; i++)
            {
                var mk = _fxMarkers[i];
                if (mk.FBlob == null) continue;
                var sp = FxSpecFor(mk);
                psDesc.Append(psDesc.Length > 0 ? ", " : "").Append(sp.Ok
                    ? $"ok(n={sp.Amount} rm={sp.RenderMode} align={sp.Align} shape={sp.Shape} sheet={sp.SheetOn} mat={sp.DrawMat != null} blend={sp.BlendUsed})"
                    : $"FAIL({sp.Why})");
            }
            int defs = 0, streams = 0;
            for (int i = sounds0; i < _fxSounds.Count; i++)
            {
                var m = _fxSounds[i];
                if (m.FBlob == null) continue;
                m.Pending = new();
                FxSoundDefsFerrite(m);
                defs += m.Pending.Count;
                foreach (var (t, _) in m.Pending) if (t.IsCompletedSuccessfully && t.Result != null) streams++;
                m.Pending = null;
            }
            // biome variant names actually built (default temperate, then forced arid)
            (int arid, int temp) CountVariants()
            {
                int a = 0, t = 0;
                if (node == null) return (a, t);
                foreach (var n in node.FindChildren("*", "", true, false))
                {
                    string nm = n.Name.ToString();
                    if (nm.Contains("_arid", System.StringComparison.OrdinalIgnoreCase)) a++;
                    else if (nm.Contains("_temperate", System.StringComparison.OrdinalIgnoreCase)) t++;
                }
                return (a, t);
            }
            var (arid0, temp0) = CountVariants();
            int dbg = _debugForceBiome;
            _debugForceBiome = 0;   // arid: the inactive arid variant must be kept, the temperate one skipped
            try
            {
                node?.Free();
                node = PlacePrefab(FerriteSentinelGo(path), path, Vector3.Zero, 0f);
            }
            finally { _debugForceBiome = dbg; }
            var (arid1, temp1) = CountVariants();
            int lodR = 0, lodSib = 0;
            if (node != null)
                foreach (var n in node.FindChildren("*", "", true, false))
                {
                    if (n.HasMeta("lodr")) lodR++;
                    if (n.Name.ToString().Contains("_LOD", System.StringComparison.Ordinal)) lodSib++;
                }
            int lodGos = FerriteBlobByPath(path) is { } fb2 ? FerriteLodScan(path, fb2).Count : 0;
            GD.Print($"[smoke-fx] '{path}': sounds={sounds} defs={defs} streams={streams} tagSpecs={tags} particles={_fxMarkers.Count - fx0} [{psDesc}] | lod: descGos={lodGos} lodrMetas={lodR} lodSibs={lodSib} | temperate run: arid={arid0} temp={temp0} | arid run: arid={arid1} temp={temp1} | fx: biomeGos={fx?.BiomeGos.Count ?? 0} soundGos={fx?.Sounds.Count ?? 0} tagGos={fx?.Tags.Count ?? 0} meshes={(node != null ? CountMeshes(node) : -1)}");
            node?.Free();
        }
    }
}