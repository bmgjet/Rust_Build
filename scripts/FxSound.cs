using Godot;
using AssetStudio;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Looping sounds of the selected prefab (campfire crackle, steam vents, monument ambience): Rust's SoundPlayer
// (soundDefinition) and AmbienceEmitter (baseAmbience → AmbienceDefinition.sounds) MonoBehaviours → SoundDefinition
// (weightedAudioClips, loop, volume). Only looping definitions play (one-shots such as ignite/extinguish would be
// wrong in an editor). Clips are FSB5: PCM16 is read directly; Vorbis is rebuilt into a standard Ogg stream
// (FsbVorbis.cs, managed, no FMOD) and played by Godot's AudioStreamOggVorbis. Clip bytes are read on the main thread
// (BundleIO), the rebuild runs on a worker; players attach when their clips are ready. Players exist only while selected.
public partial class Main
{
    sealed class FxSoundMarker { public Node3D Node; public MonoBehaviour Mb; public int Kind; public AudioStreamPlayer3D[] Players; public List<(Task<AudioStream> clip, float vol)> Pending;
        public Ferrite.Content.PinnedBlob FBlob; public int FMbIdx; }   // FerriteFx.cs: cooked-graph source of a ferrite marker (null Mb = ferrite)
    readonly List<FxSoundMarker> _fxSounds = new();
    const int MaxFxSounds = 24;
    readonly Dictionary<(SerializedFile, long), int> _fxMbKind = new();      // 0 other, 1 SoundPlayer, 2 AmbienceEmitter
    readonly Dictionary<(SerializedFile, long), Task<AudioStream>> _fxClips = new();
    readonly Dictionary<(SerializedFile, long), List<(AudioClip clip, float vol)>> _fxSoundDefs = new();

    void FxSoundCollect(MonoBehaviour mb, Node3D node)
    {
        var key = (mb.assetsFile, mb.m_PathID);
        if (!_fxMbKind.TryGetValue(key, out int kind))
        {
            kind = 0;
            if (mb.m_Script.TryGet(out var ms)) kind = ms.m_ClassName == "SoundPlayer" ? 1 : ms.m_ClassName == "AmbienceEmitter" ? 2 : 0;
            _fxMbKind[key] = kind;
        }
        if (kind != 0) _fxSounds.Add(new FxSoundMarker { Node = node, Mb = mb, Kind = kind });
    }

    int FxSoundCount() { int n = 0; foreach (var s in _fxSounds) if (s.Players != null) foreach (var p in s.Players) if (GodotObject.IsInstanceValid(p) && p.Playing) n++; return n; }

    // The map is closed: these lists kept its freed nodes, and on Ferrite the file blocks behind them (about 95 MB a map).
    void FxMapReset()
    {
        foreach (var s in _fxSounds) FxSoundStop(s);
        _fxSounds.Clear(); _fxSpecsF.Clear();
        _simTagged.Clear(); _doorEntStamp = -1; _doorEntHosts.Clear();
    }

    void FxSoundStopAll()
    {
        foreach (var s in _fxSounds) FxSoundStop(s);
    }

    static void FxSoundStop(FxSoundMarker s)
    {
        s.Pending = null;
        if (s.Players == null) return;
        foreach (var p in s.Players) if (GodotObject.IsInstanceValid(p)) p.QueueFree();
        s.Players = null;
    }

    void FxSoundSelectionChanged()
    {
        var start = new List<FxSoundMarker>();
        for (int i = _fxSounds.Count - 1; i >= 0; i--)   // stop the old selection first: its players must not use up the cap
        {
            var s = _fxSounds[i];
            if (!GodotObject.IsInstanceValid(s.Node)) { _fxSounds.RemoveAt(i); continue; }
            bool want = _fxEnabled && s.Node.IsInsideTree()
                && (_fxSelRoots.Count > 0 && FxUnderSelection(s.Node) || _fxLiveSound && s.Node.IsVisibleInTree() && FxLiveNear(s.Node, FxLiveSoundDist));
            if (!want) FxSoundStop(s);
            else if (s.Players == null && s.Pending == null) start.Add(s);
        }
        start.Reverse();
        if (_fxLiveSound && _cam != null) { var cp = _cam.GlobalPosition; start.Sort((a, b) => a.Node.GlobalPosition.DistanceSquaredTo(cp).CompareTo(b.Node.GlobalPosition.DistanceSquaredTo(cp))); }   // nearest first
        int live = 0; foreach (var o in _fxSounds) live += o.Players?.Length ?? o.Pending?.Count ?? 0;
        foreach (var s in start)
        {
            if (live >= MaxFxSounds) break;   // big monuments: dozens of lamp hums / sentries
            s.Pending = new();
            if (s.FBlob != null) { FxSoundDefsFerrite(s); FerriteMarkerBlobDone(s.FBlob); }   // FerriteFx.cs: ferrite markers read defs from the cooked graph
            else foreach (var (ac, vol) in FxSoundDefsFor(s))
                if (FxClip(ac) is { } t) s.Pending.Add((t, vol));
            live += s.Pending.Count;
            FxSoundAttach(s);
        }
    }

    // Players for a marker once all its clips are decoded (cached clips attach in the same frame).
    static void FxSoundAttach(FxSoundMarker s)
    {
        foreach (var (t, _) in s.Pending) if (!t.IsCompleted) return;
        var list = new List<AudioStreamPlayer3D>();
        foreach (var (t, vol) in s.Pending)
        {
            if (!t.IsCompletedSuccessfully || t.Result == null) continue;
            var p = new AudioStreamPlayer3D
            {
                Name = "FxSound", Stream = t.Result, VolumeDb = Mathf.LinearToDb(System.Math.Clamp(vol, 0.01f, 2f)),
                UnitSize = 8f, MaxDistance = 120f, Autoplay = true, AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
            };
            s.Node.AddChild(p);
            list.Add(p);
        }
        s.Players = list.ToArray();
        s.Pending = null;
    }

    void FxSoundTick()
    {
        foreach (var s in _fxSounds)
        {
            if (s.Players == null && s.Pending == null) continue;   // silent: nothing to do (asking the engine about every one each frame was 0.2 ms)
            if (!GodotObject.IsInstanceValid(s.Node)) continue;
            if (!s.Node.IsInsideTree()) { FxSoundStop(s); continue; }   // instance deleted while selected
            if (s.Pending != null) FxSoundAttach(s);
        }
    }

    // Looping clips of a SoundPlayer / AmbienceEmitter (cached per component).
    List<(AudioClip, float)> FxSoundDefsFor(FxSoundMarker s)
    {
        var key = (s.Mb.assetsFile, s.Mb.m_PathID);
        if (_fxSoundDefs.TryGetValue(key, out var res)) return res;
        res = new();
        _fxSoundDefs[key] = res;
        try
        {
            var t = s.Mb.ToType();
            if (s.Kind == 1) FxAddSoundDef(s.Mb, FxD(t, "soundDefinition"), res);
            else if (FxRef(s.Mb, FxD(t, "baseAmbience")) is MonoBehaviour list && list.ToType()?["defs"] is IList defs)
                foreach (var d in defs)
                    if (FxRef(list, d as IDictionary) is MonoBehaviour amb && amb.ToType()?["sounds"] is IList sounds)
                        foreach (var sd in sounds) FxAddSoundDef(amb, sd as IDictionary, res);
        }
        catch (System.Exception ex) { GD.Print($"[fxsound] {ex.Message}"); }
        return res;
    }

    static AssetStudio.Object FxRef(AssetStudio.Object owner, IDictionary pp)
    {
        if (pp == null || !pp.Contains("m_PathID")) return null;
        long pid = System.Convert.ToInt64(pp["m_PathID"]);
        if (pid == 0) return null;
        return new PPtr<AssetStudio.Object>(FxI(pp, "m_FileID"), pid, owner.assetsFile).TryGet(out var o) ? o : null;
    }

    static void FxAddSoundDef(AssetStudio.Object owner, IDictionary pp, List<(AudioClip, float)> res)
    {
        if (FxRef(owner, pp) is not MonoBehaviour def) return;
        var t = def.ToType();
        if (t == null || !FxB(t, "loop") || res.Count >= 4) return;
        if (t["weightedAudioClips"] is not IList clips || clips.Count == 0) return;
        if (FxRef(def, FxD(clips[0], "audioClip")) is not AudioClip ac) return;
        res.Add((ac, FxF(t, "volume", 1f)));
    }

    // Decoded clip (cached per AudioClip): bytes read here, FSB5 → Godot stream on a worker. Null result = undecodable.
    Task<AudioStream> FxClip(AudioClip ac)
    {
        var key = (ac.assetsFile, ac.m_PathID);
        if (_fxClips.TryGetValue(key, out var t)) return t;
        byte[] data = null;
        try { data = ac.m_AudioData?.GetData(); } catch (System.Exception ex) { GD.Print($"[fxsound] cannot read '{ac.m_Name}': {ex.Message}"); }
        string name = ac.m_Name;
        t = data == null || data.Length < 64 ? Task.FromResult<AudioStream>(null) : Task.Run(() => FxDecode(name, data));
        _fxClips[key] = t;
        return t;
    }

    static AudioStream FxDecode(string name, byte[] data)
    {
        try
        {
            var s = FsbVorbis.ParseFsb5(data);
            if (s != null && s.Mode == 2 && Fsb5Pcm16(data) is { Length: >= 4 } pcm)
                return new AudioStreamWav
                {
                    Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = s.Rate, Stereo = s.Channels == 2, Data = pcm,
                    LoopMode = AudioStreamWav.LoopModeEnum.Forward, LoopBegin = 0, LoopEnd = pcm.Length / (2 * s.Channels),
                };
            if (s != null && s.Mode == 15)
            {
                var ogg = FsbVorbis.ToOgg(s, out var why);
                if (ogg == null) { GD.Print($"[fxsound] cannot decode '{name}' (Vorbis): {why}"); return null; }
                var st = AudioStreamOggVorbis.LoadFromBuffer(ogg);
                if (st == null || st.GetLength() <= 0) { GD.Print($"[fxsound] cannot decode '{name}' (Vorbis): Godot rejected the rebuilt Ogg"); return null; }
                st.Loop = true;
                GD.Print($"[fxsound] decoded '{name}' Vorbis {s.Channels}ch {s.Rate}Hz {st.GetLength():F1}s ({data.Length / 1024} KB)");
                return st;
            }
            GD.Print($"[fxsound] cannot decode '{name}': {(s == null ? "not FSB5" : "unsupported FSB5 codec " + s.Mode)}");
        }
        catch (System.Exception ex) { GD.Print($"[fxsound] cannot decode '{name}': {ex.Message}"); }
        return null;
    }

    // FSB5 with one PCM16 subsound: data follows the 60/64-byte header + sample headers + name table.
    static byte[] Fsb5Pcm16(byte[] d)
    {
        int ver = System.BitConverter.ToInt32(d, 4), shdr = System.BitConverter.ToInt32(d, 12), names = System.BitConverter.ToInt32(d, 16), size = System.BitConverter.ToInt32(d, 20);
        int start = (ver == 0 ? 64 : 60) + shdr + names;
        if (start <= 0 || start >= d.Length) return null;
        int len = System.Math.Min(size, d.Length - start) & ~1;
        var pcm = new byte[len];
        System.Buffer.BlockCopy(d, start, pcm, 0, len);
        return pcm;
    }



}
