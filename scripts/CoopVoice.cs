using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Proximity voice chat in co-op, like the game's (Preferences ▸ Co-op ▸ Voice chat; off until the user turns it on):
//   • capture: Godot's microphone stream on a silent bus with an AudioEffectCapture (the microphone is only opened while
//     voice chat is on in a session, or while "Test microphone" runs), box-filtered down to 16 kHz mono, 40 ms frames;
//   • talk: push to talk (hold the Co-op ▸ Push to talk key, default V like the game) or open microphone above a level
//     (with 300 ms hang-over); nothing is sent while nobody who has voice on is in range;
//   • codec: IMA ADPCM, 4 bits per sample (16 kHz ≈ 65 kbit/s, "low bandwidth" 8 kHz ≈ 33 kbit/s, only while talking;
//     silent frames are a 4-byte marker), each frame carries its own predictor state so a dropped frame costs nothing else;
//   • network: messages Voice / VoiceCtl (unknown types are ignored by older editors, so the protocol stays 9 and an
//     older host or player simply has no voice). Players tell the host that they have voice on and whom they muted; the
//     host relays each frame only to players with voice on, in range (60 m: the game's voice AudioSource MaxDistance,
//     "everyone hears everyone" when the host chose it) and who did not mute the speaker, at most 30 frames / s and
//     700 bytes per frame per player;
//   • playback: per speaker an AudioStreamPlayer3D with a 16 kHz AudioStreamGenerator at the speaker's avatar head,
//     jitter buffer (starts after 120 ms, catches up past 400 ms), volume from the game's voice AudioSource
//     (player.prefab VoiceProcessor.mouthSpeaker: custom rolloff, 3 m … 60 m, curve below; spatial blend 1).
public partial class Main
{
    const string VcBus = "RustBuildVoiceIn", ScVoice = "Co-op voice chat";
    const int VcRate = 16000, VcFrame = 640;   // 40 ms
    const float VcRange = 60f;
    // the game's mouthSpeaker rolloffCustomCurve (distance / MaxDistance → volume): time, value, in / out slope
    static readonly (float t, float v, float s)[] VcCurve = { (0.05f, 1f, -2.5923593f), (0.25384617f, 0.5f, -3.3026383f), (0.39114222f, 0.20202492f, -0.5713176f), (0.58881116f, 0.09073208f, -0.43082878f), (0.8f, 0.041939255f, -0.1737004f), (1f, 0f, -0.05001994f) };

    // ---------------------------------------------------------------- preferences
    bool _vcOn, _vcOpenMic, _vcEveryoneHost, _vcLowBw; float _vcThreshold = 0.04f, _vcMicGain = 1f, _vcVolume = 1f; string _vcDevice = "";
    readonly HashSet<int> _vcMuted = new();

    void VcLoadPrefs(ConfigFile cf)
    {
        _vcOn = (bool)cf.GetValue("voice", "enabled", false);
        _vcOpenMic = (bool)cf.GetValue("voice", "openMic", false);
        _vcEveryoneHost = (bool)cf.GetValue("voice", "everyone", false);
        _vcLowBw = (bool)cf.GetValue("voice", "lowBandwidth", false);
        _vcThreshold = Mathf.Clamp((float)(double)cf.GetValue("voice", "level", 0.04), 0.002f, 0.5f);
        _vcMicGain = Mathf.Clamp((float)(double)cf.GetValue("voice", "micVolume", 1.0), 0f, 4f);
        _vcVolume = Mathf.Clamp((float)(double)cf.GetValue("voice", "volume", 1.0), 0f, 2f);
        _vcDevice = (string)cf.GetValue("voice", "device", "");
    }
    void VcSavePrefs(ConfigFile cf)
    {
        cf.SetValue("voice", "enabled", _vcOn); cf.SetValue("voice", "openMic", _vcOpenMic); cf.SetValue("voice", "everyone", _vcEveryoneHost);
        cf.SetValue("voice", "lowBandwidth", _vcLowBw); cf.SetValue("voice", "level", (double)_vcThreshold); cf.SetValue("voice", "micVolume", (double)_vcMicGain);
        cf.SetValue("voice", "volume", (double)_vcVolume); cf.SetValue("voice", "device", _vcDevice ?? "");
    }

    // ---------------------------------------------------------------- state
    sealed class VcPeer { public bool On; public HashSet<int> Muted = new(); public double Tokens = 40, At; public long In, Fwd, Dropped; }
    readonly Dictionary<int, VcPeer> _vcPeers = new();   // host: what each player told us (id 0 = the host itself)
    bool _vcHostHas, _vcEveryone; double _vcHelloAt = -1; string _vcSig = ""; double _vcSigAt;
    readonly HashSet<int> _vcOnIds = new();   // players with voice on (from the host)

    sealed class VcSpeaker
    {
        public AudioStreamPlayer3D Player; public AudioStreamGeneratorPlayback Pb; public readonly Queue<float[]> Jit = new();
        public bool Prebuf = true; public double LastAt, TalkUntil; public long Frames, Bytes, Under, Dropped; public float Gain, Level; public ushort Seq; public int Lost;
        public double OutSq; public long OutN;   // what went to the speaker after the distance volume (verifier)
        public Sprite3D Icon;
    }
    readonly Dictionary<int, VcSpeaker> _vcSpk = new();

    // capture / send
    AudioStreamPlayer _vcMic; AudioEffectCapture _vcCap; double _vcMicPhase; float _vcAcc; int _vcAccN;
    readonly List<float> _vcIn = new(); readonly float[] _vcFrameBuf = new float[VcFrame];
    bool _vcTalking, _vcWasSending; double _vcHangUntil; ushort _vcSeq; float _vcLevel, _vcLevelShow; bool _vcAnyone;
    long _vcSentBytes, _vcSentFrames, _vcRecvBytes, _vcRecvFrames, _vcCpuTicks, _vcCpuFrames; double _vcStatT0;
    string _vcTestSrc; float[] _vcTestWav; double _vcTestPos, _vcTestT; bool _vcMicTest; double _vcMicTestUntil;
    string _vcWhy = "";   // why the microphone is not running (shown in Preferences)

    bool VcSession => CoopActive && _coopReady && !_coopLoading && (_coopHost || _vcHostHas);
    bool VcCapturing => _vcOn && VcSession || _vcMicTest;

    // ---------------------------------------------------------------- per frame (CoopTick hook) + while not in a session
    void VcTick()
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        double now = CoopNow;
        if (!CoopActive) { if (_vcSpk.Count > 0 || _vcPeers.Count > 0 || _vcHostHas) VcReset(); }
        else VcSessionTick(now);
        if (_vcMicTest && (now > _vcMicTestUntil || _prefsWin == null || !GodotObject.IsInstanceValid(_prefsWin) || !_prefsWin.Visible)) VcMicTestSet(false);
        VcCaptureTick(now);
        VcPlayTick(now);
        VcHudTick(now);   // CoopVoiceUi.cs
        if (VcCapturing || _vcSpk.Count > 0) { _vcCpuTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; _vcCpuFrames++; }
    }

    void VcReset()
    {
        foreach (var s in _vcSpk.Values) VcFreeSpeaker(s);
        _vcSpk.Clear(); _vcPeers.Clear(); _vcOnIds.Clear(); _vcMuted.Clear();
        _vcHostHas = false; _vcEveryone = false; _vcHelloAt = -1; _vcSig = ""; _vcTalking = _vcWasSending = false;
    }

    void VcSessionTick(double now)
    {
        if (!_coopReady || _coopLoading) return;
        VcEnsureKeyRelay();   // CoopVoiceUi.cs
        if (_coopHost)
        {
            var me = _vcPeers.TryGetValue(0, out var m) ? m : _vcPeers[0] = new VcPeer();
            me.On = _vcOn; me.Muted = new HashSet<int>(_vcMuted);
            _vcEveryone = _vcEveryoneHost;
            foreach (var id in _vcPeers.Keys.Where(id => id != 0 && !_coopNames.ContainsKey(id)).ToList()) _vcPeers.Remove(id);
            _vcOnIds.Clear(); foreach (var (id, p) in _vcPeers) if (p.On) _vcOnIds.Add(id);
            if (now >= _vcSigAt)
            {
                _vcSigAt = now + 0.5;
                string sig = (_vcEveryone ? "E" : "") + string.Join(",", _vcOnIds.OrderBy(x => x));
                if (sig != _vcSig) { _vcSig = sig; foreach (var q in _coopPeers) if (q.Authed && _vcPeers.ContainsKey(q.Id)) CoopSend(q, CoopMsg.VoiceCtl, VcStateMsg()); }
            }
        }
        else if (_vcHelloAt < 0 || (!_vcHostHas && now - _vcHelloAt > 5.0 && now - _vcHelloAt < 5.1)) { if (_vcHelloAt < 0) _vcHelloAt = now; VcSendHello(); }
        foreach (var id in _vcSpk.Keys.Where(id => !_coopNames.ContainsKey(id)).ToList()) { VcFreeSpeaker(_vcSpk[id]); _vcSpk.Remove(id); }
        _vcMuted.RemoveWhere(id => !_coopNames.ContainsKey(id));
    }

    byte[] VcStateMsg() => Bytes(w => { w.Write((byte)2); w.Write(_vcEveryone); w.Write(_vcOnIds.Count); foreach (var id in _vcOnIds) w.Write(id); });
    void VcSendHello()
    {
        if (!_coopClient || _coopLink == null) return;
        CoopSend(_coopLink, CoopMsg.VoiceCtl, Bytes(w => { w.Write((byte)1); w.Write((byte)1); w.Write(_vcOn); w.Write(_vcMuted.Count); foreach (var id in _vcMuted) w.Write(id); }));
    }
    // preferences / mute changed
    void VcStateChanged() { if (_coopClient && _coopReady) VcSendHello(); if (!_vcOn) foreach (var s in _vcSpk.Values) s.Jit.Clear(); }

    // ---------------------------------------------------------------- messages (CoopRoles.cs CoopHost/ClientHandleExtra hooks)
    bool VcHostMsg(CoopPeer p, CoopMsg t, byte[] pl)
    {
        if (t != CoopMsg.Voice && t != CoopMsg.VoiceCtl) return false;
        if (_vcIgnore) return false;   // verifier: an editor without voice chat ignores both
        if (!p.Authed || pl.Length < 1) return true;
        if (t == CoopMsg.VoiceCtl)
        {
            using var r = new BinaryReader(new MemoryStream(pl));
            if (r.ReadByte() != 1) return true;
            r.ReadByte();
            if (!_vcPeers.TryGetValue(p.Id, out var vp)) _vcPeers[p.Id] = vp = new VcPeer();
            vp.On = r.ReadBoolean(); vp.Muted.Clear();
            int n = System.Math.Min(r.ReadInt32(), 256); for (int i = 0; i < n; i++) vp.Muted.Add(r.ReadInt32());
            if (vp.On) _vcOnIds.Add(p.Id); else _vcOnIds.Remove(p.Id);
            CoopSend(p, CoopMsg.VoiceCtl, VcStateMsg());
            return true;
        }
        if (!_vcPeers.TryGetValue(p.Id, out var sp) || !sp.On) return true;
        double now = CoopNow;   // token bucket: 30 frames / s, bursts of 40 (a slow editor sends a second at once); frames over 700 bytes are dropped
        sp.Tokens = System.Math.Min(40, sp.Tokens + (now - sp.At) * 30); sp.At = now;
        if (sp.Tokens < 1 || pl.Length > 700) { sp.Dropped++; return true; }
        sp.Tokens -= 1; sp.In++;
        VcRelay(p.Id, pl);
        return true;
    }

    void VcClientMsg(CoopMsg t, byte[] pl)
    {
        if (t == CoopMsg.VoiceCtl)
        {
            using var r = new BinaryReader(new MemoryStream(pl));
            if (r.ReadByte() != 2) return;
            _vcHostHas = true; _vcEveryone = r.ReadBoolean();
            int n = System.Math.Min(r.ReadInt32(), 4096); _vcOnIds.Clear(); for (int i = 0; i < n; i++) _vcOnIds.Add(r.ReadInt32());
            return;
        }
        if (pl.Length < 8 || !_vcOn) return;
        int id = System.BitConverter.ToInt32(pl, 0);
        if (id == _coopPeerId || _vcMuted.Contains(id)) return;
        VcReceive(id, pl, 4);
    }

    Vector3? VcPosOf(int id)
    {
        if (_coopHost) return id == 0 ? _cam?.GlobalPosition : _coopPres.TryGetValue(id, out var s) ? s.Pos : null;
        if (id == _coopPeerId) return _cam?.GlobalPosition;
        return _coopViz.TryGetValue(id, out var v) && v.Has ? v.Target : null;
    }
    bool VcInRange(int a, int b) => _vcEveryone || (VcPosOf(a) is Vector3 pa && VcPosOf(b) is Vector3 pb && pa.DistanceTo(pb) <= VcRange + 2f);

    // host: one frame from player `from` (payload without the id) to everyone who should hear it
    void VcRelay(int from, byte[] pl)
    {
        byte[] f = null;
        foreach (var q in _coopPeers)
        {
            if (!q.Authed || q.Closing || q.Id == from || !_vcPeers.TryGetValue(q.Id, out var vq) || !vq.On || vq.Muted.Contains(from) || !VcInRange(from, q.Id)) continue;
            f ??= Frame(CoopMsg.Voice, VcWithId(from, pl));
            q.Out.Enqueue(f);
            if (_vcPeers.TryGetValue(from, out var fp)) fp.Fwd++;
        }
        if (from != 0 && _vcOn && !_vcMuted.Contains(from) && VcInRange(from, 0)) VcReceive(from, pl, 0);
    }
    static byte[] VcWithId(int id, byte[] pl) { var b = new byte[pl.Length + 4]; System.BitConverter.TryWriteBytes(b, id); System.Buffer.BlockCopy(pl, 0, b, 4, pl.Length); return b; }

    // anyone to talk to? (sender side: host knows every player's mutes, a player only who has voice on)
    bool VcAnyListener()
    {
        int me = _coopHost ? 0 : _coopPeerId;
        if (_coopHost) return _vcPeers.Any(kv => kv.Key != 0 && kv.Value.On && !kv.Value.Muted.Contains(0) && VcInRange(0, kv.Key));
        return _vcOnIds.Any(id => id != me && VcInRange(me, id));
    }

    // ---------------------------------------------------------------- capture
    void VcCaptureTick(double now)
    {
        bool want = VcCapturing;
        if (want && _vcTestSrc == null) VcMicEnsure(); else VcMicStop();
        if (!want) { _vcIn.Clear(); _vcLevel = 0; if (_vcWasSending) VcEndTalk(); _vcTalking = false; return; }
        if (_vcTestSrc != null) VcTestFill(now);
        else if (_vcCap != null)
        {
            int n = _vcCap.GetFramesAvailable();
            if (n > 0)
            {
                var buf = _vcCap.GetBuffer(n);
                float inRate = AudioServer.GetMixRate();
                foreach (var fr in buf)
                {
                    _vcAcc += (fr.X + fr.Y) * 0.5f; _vcAccN++;
                    _vcMicPhase += VcRate;
                    if (_vcMicPhase >= inRate) { _vcMicPhase -= inRate; _vcIn.Add(_vcAcc / _vcAccN); _vcAcc = 0; _vcAccN = 0; }
                }
            }
        }
        int most = System.Math.Max(12, (int)(GetProcessDeltaTime() * 2 * VcRate / VcFrame) + 2);
        if (_vcIn.Count > VcFrame * most) _vcIn.RemoveRange(0, _vcIn.Count - VcFrame * (most / 2));   // a stall (not just a slow frame rate): drop the backlog
        bool ptt = VcPttHeld();
        _vcAnyone = _vcOn && VcSession && VcAnyListener();
        while (_vcIn.Count >= VcFrame)
        {
            double sq = 0;
            for (int i = 0; i < VcFrame; i++) { float x = Mathf.Clamp(_vcIn[i] * _vcMicGain, -1f, 1f); _vcFrameBuf[i] = x; sq += x * x; }
            _vcIn.RemoveRange(0, VcFrame);
            float rms = (float)System.Math.Sqrt(sq / VcFrame);
            _vcLevel = rms; _vcLevelShow = System.Math.Max(rms, _vcLevelShow * 0.85f);
            bool talk = _vcOpenMic ? rms >= _vcThreshold || now < _vcHangUntil : ptt;
            if (_vcOpenMic && rms >= _vcThreshold) _vcHangUntil = now + 0.3;
            _vcTalking = talk;
            if (_vcMicTest && !VcSession) { VcLoopback(_vcFrameBuf); continue; }
            if (talk && _vcAnyone) { VcSendFrame(_vcFrameBuf, rms, false); _vcWasSending = true; }
            else if (_vcWasSending) VcEndTalk();
        }
    }

    bool VcPttHeld()
    {
        var f = GetViewport()?.GuiGetFocusOwner();
        if (f is LineEdit or TextEdit) return false;   // typing in the chat
        return KBHeld("coop.talk");
    }
    bool _vcIgnore;

    void VcEndTalk() { _vcWasSending = false; VcSendFrame(null, 0, true); }

    // [flags: 1 = 8 kHz, 2 = end of talk, 4 = silence][seq u16][level 0–255][ADPCM: predictor s16, index u8, nibbles]
    void VcSendFrame(float[] s, float rms, bool end)
    {
        byte flags = (byte)((end ? 2 : 0) | (!end && rms < 0.0015f ? 4 : 0) | (_vcLowBw ? 1 : 0));
        byte[] pl;
        using (var ms = new MemoryStream(_vcLowBw ? 170 : 330))
        {
            ms.WriteByte(flags); ms.WriteByte((byte)(_vcSeq & 255)); ms.WriteByte((byte)(_vcSeq >> 8)); ms.WriteByte((byte)Mathf.Clamp(rms * 4f * 255f, 0f, 255f));
            if ((flags & 6) == 0)
            {
                int n = _vcLowBw ? VcFrame / 2 : VcFrame;
                var pcm = new short[n];
                for (int i = 0; i < n; i++) pcm[i] = (short)Mathf.Clamp(_vcLowBw ? (s[2 * i] + s[2 * i + 1]) * 16383.5f : s[i] * 32767f, -32768f, 32767f);
                VcAdpcmEncode(pcm, ms);
            }
            pl = ms.ToArray();
        }
        _vcSeq++;
        _vcSentFrames++; _vcSentBytes += pl.Length + 5;
        if (_coopClient) CoopSend(_coopLink, CoopMsg.Voice, pl);
        else if (_coopHost) VcRelay(0, pl);
    }

    void VcMicEnsure()
    {
        if (_vcMic != null && GodotObject.IsInstanceValid(_vcMic)) return;
        if (OS.GetName() == "Android" && !OS.GetGrantedPermissions().Contains("android.permission.RECORD_AUDIO"))
        {
            if (_vcWhy != "permission") { _vcWhy = "permission"; OS.RequestPermission("android.permission.RECORD_AUDIO"); }
            return;
        }
        if (!(bool)ProjectSettings.GetSetting("audio/driver/enable_input", false)) { _vcWhy = "input off"; return; }
        string sink = VcSinkBus();
        int bus = AudioServer.GetBusIndex(VcBus);
        if (bus < 0)
        {
            AudioServer.AddBus(); bus = AudioServer.BusCount - 1;
            AudioServer.SetBusName(bus, VcBus);
            AudioServer.AddBusEffect(bus, new AudioEffectCapture { BufferLength = 1f });
            AudioServer.SetBusSend(bus, sink);   // full level into the capture, then into the silent bus (no playback of your own microphone)
        }
        _vcCap = AudioServer.GetBusEffect(bus, 0) as AudioEffectCapture;
        if (!string.IsNullOrEmpty(_vcDevice) && AudioServer.GetInputDeviceList().Contains(_vcDevice)) AudioServer.InputDevice = _vcDevice;
        _vcMic = new AudioStreamPlayer { Name = "VoiceMic", Stream = new AudioStreamMicrophone(), Bus = VcBus };
        AddChild(_vcMic);
        _vcMic.Play();
        _vcCap?.ClearBuffer();
        _vcWhy = "";
        GD.Print($"[voice] microphone on ({AudioServer.InputDevice}, {AudioServer.GetMixRate()} Hz)");
    }
    void VcMicStop()
    {
        if (_vcMic == null) return;
        if (GodotObject.IsInstanceValid(_vcMic)) { _vcMic.Stop(); _vcMic.QueueFree(); }
        _vcMic = null; _vcCap?.ClearBuffer();
        GD.Print("[voice] microphone off");
    }

    // ---------------------------------------------------------------- receive / play
    void VcReceive(int id, byte[] pl, int off)
    {
        if (pl.Length - off < 4) return;
        _vcRecvFrames++; _vcRecvBytes += pl.Length + 5;
        if (!_vcSpk.TryGetValue(id, out var s)) _vcSpk[id] = s = new VcSpeaker();
        s.Frames++; s.Bytes += pl.Length;
        byte flags = pl[off]; ushort seq = (ushort)(pl[off + 1] | pl[off + 2] << 8);
        if (s.Frames > 1 && (ushort)(seq - s.Seq) > 1) s.Lost += (ushort)(seq - s.Seq) - 1;
        s.Seq = seq; s.Level = pl[off + 3] / 255f;
        double now = CoopNow; s.LastAt = now;
        if ((flags & 2) != 0) { s.TalkUntil = 0; return; }
        if (s.Level > 0.02f) s.TalkUntil = now + 0.6;
        var f = new float[VcFrame];
        if ((flags & 4) == 0)
        {
            bool low = (flags & 1) != 0;
            var pcm = VcAdpcmDecode(pl, off + 4, low ? VcFrame / 2 : VcFrame);
            if (low) for (int i = 0; i < VcFrame; i++) { int a = i >> 1; float x0 = pcm[a], x1 = a + 1 < pcm.Length ? pcm[a + 1] : x0; f[i] = ((i & 1) == 0 ? x0 : (x0 + x1) * 0.5f) / 32768f; }
            else for (int i = 0; i < VcFrame; i++) f[i] = pcm[i] / 32768f;
        }
        s.Jit.Enqueue(f);
        int most = System.Math.Max(10, (int)(GetProcessDeltaTime() * 3 * VcRate / VcFrame) + 4);   // 400 ms behind (more at a low frame rate): catch up
        if (s.Jit.Count > most) while (s.Jit.Count > most / 2) { s.Jit.Dequeue(); s.Dropped++; }
    }

    // the game's custom rolloff (Unity AnimationCurve, Hermite between keys)
    static float VcFalloff(float dist)
    {
        float t = dist / VcRange;
        if (t <= VcCurve[0].t) return VcCurve[0].v;
        if (t >= 1f) return 0f;
        for (int i = 0; i < VcCurve.Length - 1; i++)
        {
            var (t0, v0, s0) = VcCurve[i]; var (t1, v1, s1) = VcCurve[i + 1];
            if (t > t1) continue;
            float dt = t1 - t0, u = (t - t0) / dt, u2 = u * u, u3 = u2 * u;
            return Mathf.Max(0f, (2 * u3 - 3 * u2 + 1) * v0 + (u3 - 2 * u2 + u) * dt * s0 + (-2 * u3 + 3 * u2) * v1 + (u3 - u2) * dt * s1);
        }
        return 0f;
    }

    Vector3 VcHeadOf(int id)
    {
        if (_coopAnim.TryGetValue(id, out var a) && a.Av?.Skel != null && GodotObject.IsInstanceValid(a.Av.Skel) && a.Av.Root.Visible)
        {
            int h = a.Av.Skel.FindBone("head");
            if (h >= 0) return a.Av.Skel.GlobalTransform * a.Av.Skel.GetBoneGlobalPose(h).Origin;
        }
        return _coopViz.TryGetValue(id, out var v) ? v.Pos : _cam.GlobalPosition;
    }

    void VcPlayTick(double now)
    {
        if (_vcSpk.Count == 0 || _cam == null) return;
        foreach (var (id, s) in _vcSpk)
        {
            if (s.Player == null || !GodotObject.IsInstanceValid(s.Player))
            {
                var gen = new AudioStreamGenerator { MixRate = VcRate, BufferLength = 1f };
                s.Player = new AudioStreamPlayer3D { Name = $"Voice{id}", Stream = gen, AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.Disabled, MaxDistance = 0f, DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled, MaxPolyphony = 1, Bus = VcOutBus() };
                AddChild(s.Player);
                s.Player.Play();
                s.Pb = s.Player.GetStreamPlayback() as AudioStreamGeneratorPlayback;
                s.Prebuf = true;
            }
            var head = VcHeadOf(id);
            s.Player.GlobalPosition = head;
            float dist = head.DistanceTo(_cam.GlobalPosition);
            s.Gain = _vcEveryone ? 1f : VcFalloff(dist);
            float g = s.Gain * _vcVolume;
            s.Player.VolumeDb = g > 1e-4f ? Mathf.LinearToDb(g) : -80f;
            if (s.Pb == null) continue;
            int free = s.Pb.GetFramesAvailable(), cap = VcRate, queued = cap - free;
            float lead = Mathf.Max(0.16f, (float)GetProcessDeltaTime() * 1.6f);   // keep this much queued: more when frames are slow
            if (s.Prebuf && (s.Jit.Count * VcFrame >= lead * VcRate * 0.75f || (s.Jit.Count > 0 && now - s.LastAt > 0.15))) s.Prebuf = false;
            while (!s.Prebuf && s.Jit.Count > 0 && queued < VcRate * lead && free >= VcFrame)
            {
                var f = s.Jit.Dequeue();
                var fr = new Vector2[VcFrame];
                for (int i = 0; i < VcFrame; i++) { fr[i] = new Vector2(f[i], f[i]); float o = f[i] * g; s.OutSq += o * o; }
                s.OutN += VcFrame;
                s.Pb.PushBuffer(fr);
                queued += VcFrame; free -= VcFrame;
            }
            if (!s.Prebuf && s.Jit.Count == 0 && queued < VcFrame / 2) { if (now - s.LastAt < 0.15) s.Under++; s.Prebuf = true; }
        }
    }

    // the players' voices go through their own bus (into Master)
    static string VcOutBus()
    {
        const string name = "RustBuildVoice";
        VcSinkBus();   // first, so the voice buses (later indices) may send into it
        if (AudioServer.GetBusIndex(name) < 0) { AudioServer.AddBus(); int b = AudioServer.BusCount - 1; AudioServer.SetBusName(b, name); AudioServer.SetBusSend(b, "Master"); }
        return name;
    }
    // a silent bus: what is sent here is never heard (buses only send to buses before them)
    static string VcSinkBus()
    {
        const string name = "RustBuildVoiceSink";
        if (AudioServer.GetBusIndex(name) < 0) { AudioServer.AddBus(); int b = AudioServer.BusCount - 1; AudioServer.SetBusName(b, name); AudioServer.SetBusSend(b, "Master"); AudioServer.SetBusVolumeDb(b, -80f); AudioServer.SetBusMute(b, true); }
        return name;
    }

    void VcFreeSpeaker(VcSpeaker s)
    {
        if (s.Player != null && GodotObject.IsInstanceValid(s.Player)) s.Player.QueueFree();
        if (s.Icon != null && GodotObject.IsInstanceValid(s.Icon)) s.Icon.QueueFree();
        s.Player = null; s.Pb = null; s.Icon = null;
    }
    bool VcSpeaking(int id) => _vcSpk.TryGetValue(id, out var s) && CoopNow < s.TalkUntil;

    // "Test microphone": you hear yourself (no session needed)
    AudioStreamPlayer _vcLoop; AudioStreamGeneratorPlayback _vcLoopPb;
    void VcLoopback(float[] f)
    {
        if (_vcLoop == null || !GodotObject.IsInstanceValid(_vcLoop))
        {
            _vcLoop = new AudioStreamPlayer { Name = "VoiceLoopback", Stream = new AudioStreamGenerator { MixRate = VcRate, BufferLength = 0.3f } };
            AddChild(_vcLoop); _vcLoop.Play(); _vcLoopPb = _vcLoop.GetStreamPlayback() as AudioStreamGeneratorPlayback;
        }
        if (_vcLoopPb == null || _vcLoopPb.GetFramesAvailable() < VcFrame) return;
        var fr = new Vector2[VcFrame];
        for (int i = 0; i < VcFrame; i++) { float x = f[i] * _vcVolume; fr[i] = new Vector2(x, x); }
        _vcLoopPb.PushBuffer(fr);
    }
    void VcMicTestSet(bool on)
    {
        _vcMicTest = on; _vcMicTestUntil = CoopNow + 120.0;
        if (!on && _vcLoop != null) { if (GodotObject.IsInstanceValid(_vcLoop)) _vcLoop.QueueFree(); _vcLoop = null; _vcLoopPb = null; }
    }

    // ---------------------------------------------------------------- test source (verifier: no microphone needed)
    void VcTestFill(double now)
    {
        if (_vcTestT <= 0) { _vcTestT = now; return; }
        int n = (int)((now - _vcTestT) * VcRate); if (n <= 0) return;
        _vcTestT += n / (double)VcRate;
        n = System.Math.Min(n, VcRate);
        if (_vcTestSrc.StartsWith("tone:"))
        {
            float hz = float.TryParse(_vcTestSrc[5..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var h) ? h : 440f;
            for (int i = 0; i < n; i++) { _vcIn.Add(0.25f * Mathf.Sin((float)(_vcTestPos * Mathf.Tau * hz / VcRate))); _vcTestPos++; }
        }
        else if (_vcTestWav != null && _vcTestWav.Length > 0)
            for (int i = 0; i < n; i++) { _vcIn.Add(_vcTestWav[(int)(_vcTestPos % _vcTestWav.Length)]); _vcTestPos++; }
        else for (int i = 0; i < n; i++) _vcIn.Add(0f);
    }

    // 16-bit PCM WAV (any rate / channels) → 16 kHz mono
    static float[] VcReadWav(string path)
    {
        var b = System.IO.File.ReadAllBytes(path);
        int ch = 1, rate = 16000, bits = 16, dataOff = -1, dataLen = 0;
        for (int p = 12; p + 8 <= b.Length;)
        {
            string id = System.Text.Encoding.ASCII.GetString(b, p, 4); int len = System.BitConverter.ToInt32(b, p + 4);
            if (id == "fmt ") { ch = System.BitConverter.ToInt16(b, p + 10); rate = System.BitConverter.ToInt32(b, p + 12); bits = System.BitConverter.ToInt16(b, p + 22); }
            else if (id == "data") { dataOff = p + 8; dataLen = System.Math.Min(len, b.Length - dataOff); break; }
            p += 8 + len + (len & 1);
        }
        if (dataOff < 0 || bits != 16) return null;
        int frames = dataLen / (2 * ch);
        var outL = new List<float>(); double acc = 0, ph = 0; int an = 0;
        for (int i = 0; i < frames; i++)
        {
            float x = 0; for (int c = 0; c < ch; c++) x += System.BitConverter.ToInt16(b, dataOff + (i * ch + c) * 2) / 32768f;
            acc += x / ch; an++; ph += VcRate;
            if (ph >= rate) { ph -= rate; outL.Add((float)(acc / an)); acc = 0; an = 0; }
        }
        return outL.ToArray();
    }

    // ---------------------------------------------------------------- IMA ADPCM
    static readonly int[] VcStep = { 7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767 };
    static readonly int[] VcIdx = { -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8 };
    int _vcEncPred, _vcEncIdx;

    void VcAdpcmEncode(short[] pcm, Stream o)
    {
        int pred = _vcEncPred, idx = _vcEncIdx;
        o.WriteByte((byte)(pred & 255)); o.WriteByte((byte)((pred >> 8) & 255)); o.WriteByte((byte)idx);
        int acc = 0;
        for (int i = 0; i < pcm.Length; i++)
        {
            int step = VcStep[idx], diff = pcm[i] - pred, code = 0;
            if (diff < 0) { code = 8; diff = -diff; }
            int delta = step >> 3;
            if (diff >= step) { code |= 4; diff -= step; delta += step; }
            step >>= 1; if (diff >= step) { code |= 2; diff -= step; delta += step; }
            step >>= 1; if (diff >= step) { code |= 1; delta += step; }
            pred = System.Math.Clamp((code & 8) != 0 ? pred - delta : pred + delta, -32768, 32767);
            idx = System.Math.Clamp(idx + VcIdx[code], 0, 88);
            if ((i & 1) == 0) acc = code; else o.WriteByte((byte)(acc | code << 4));
        }
        if ((pcm.Length & 1) != 0) o.WriteByte((byte)acc);
        _vcEncPred = pred; _vcEncIdx = idx;
    }

    static short[] VcAdpcmDecode(byte[] b, int off, int n)
    {
        var o = new short[n];
        if (b.Length - off < 3) return o;
        int pred = (short)(b[off] | b[off + 1] << 8), idx = System.Math.Clamp((int)b[off + 2], 0, 88);
        off += 3;
        for (int i = 0; i < n; i++)
        {
            int p = off + (i >> 1); if (p >= b.Length) break;
            int code = (i & 1) == 0 ? b[p] & 15 : b[p] >> 4;
            int step = VcStep[idx], delta = step >> 3;
            if ((code & 4) != 0) delta += step; if ((code & 2) != 0) delta += step >> 1; if ((code & 1) != 0) delta += step >> 2;
            pred = System.Math.Clamp((code & 8) != 0 ? pred - delta : pred + delta, -32768, 32767);
            idx = System.Math.Clamp(idx + VcIdx[code], 0, 88);
            o[i] = (short)pred;
        }
        return o;
    }
}
