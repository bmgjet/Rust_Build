using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Voice chat UI: Preferences ▸ Co-op ▸ Voice chat rows, the session window's Mute row and "talking" / "muted" marks in
// the player list, a speaker icon over talking avatars, a "Talking" mark on screen while you send, and the push-to-talk
// key taking V from the other V actions while voice chat is on in a session (typing in a text field still types).
public partial class Main
{
    ProgressBar _vcMeter; Label _vcMeterNote; Button _vcTestBtn; OptionButton _vcDevOpt;

    void VcSettingsRows(VBoxContainer o)
    {
        SHead(o, "Voice chat");
        SCheck(o, "Voice chat", () => _vcOn, on => { _vcOn = on; if (on) VcAskMicPermission(); VcStateChanged(); },
            "Talk to the other players in a co-op session and hear them. Off: your microphone is never opened and you hear no one.");
        var mode = new OptionButton();
        mode.AddItem("Push to talk"); mode.AddItem("Open microphone");
        mode.ItemSelected += ix => { if (_setSync) return; _vcOpenMic = ix == 1; SavePrefs(); };
        _setRefresh.Add(() => mode.Select(_vcOpenMic ? 1 : 0));
        SRow(o, "Talk", mode, "Push to talk: hold the key (Preferences ▸ Keybindings ▸ Co-op, V like the game). Open microphone: you are heard whenever you are louder than the level below.");
        SSlider(o, "Open microphone level", 0.002, 0.3, 0.002, () => _vcThreshold, v => _vcThreshold = (float)v, v => $"{v * 100:0.#} %", "How loud you must be before the open microphone sends (the bar below shows your level).");
        var hb = new HBoxContainer();
        _vcMeter = new ProgressBar { MinValue = 0, MaxValue = 1, Step = 0.001, ShowPercentage = false, CustomMinimumSize = new Vector2(150, 14), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        _vcTestBtn = new Button { Text = "Test microphone", ToggleMode = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Hear yourself and see your level (stops after two minutes or when Preferences closes)" };
        _vcTestBtn.Toggled += on => { VcAskMicPermission(); VcMicTestSet(on); };
        hb.AddChild(_vcMeter); hb.AddChild(_vcTestBtn);
        SRow(o, "Your level", hb);
        _vcMeterNote = SNote(o, "");
        _vcDevOpt = new OptionButton { ClipText = true, CustomMinimumSize = new Vector2(150, 0) };
        _vcDevOpt.ItemSelected += ix => { if (_setSync) return; _vcDevice = ix == 0 ? "" : _vcDevOpt.GetItemText((int)ix); if (_vcMic != null) { VcMicStop(); } SavePrefs(); };
        _setRefresh.Add(VcFillDevices);
        SRow(o, "Microphone", _vcDevOpt);
        SSlider(o, "Microphone volume", 0, 4, 0.05, () => _vcMicGain, v => _vcMicGain = (float)v, v => $"{v * 100:0} %");
        SSlider(o, "Voice volume", 0, 2, 0.05, () => _vcVolume, v => _vcVolume = (float)v, v => $"{v * 100:0} %", "How loud the other players are");
        SCheck(o, "Low bandwidth", () => _vcLowBw, on => _vcLowBw = on, "8 kHz instead of 16 kHz: half the data (about 33 instead of 65 kbit/s while you talk), less clear.");
        SCheck(o, "When I host: everyone hears everyone", () => _vcEveryoneHost, on => _vcEveryoneHost = on, "Distance does not matter: every player with voice chat on hears every other at full volume.");
        SNote(o, "Like in the game you hear players within 60 m, quieter the farther they are, from where their player stands. Mute a player in the session window. While voice chat is on in a session the push-to-talk key is used for talking only (V also shows paths and switches the third-person view; change either key in Keybindings).");
    }

    void VcFillDevices()
    {
        if (_vcDevOpt == null || !GodotObject.IsInstanceValid(_vcDevOpt)) return;
        _vcDevOpt.Clear(); _vcDevOpt.AddItem("Default");
        int sel = 0;
        foreach (var d in AudioServer.GetInputDeviceList()) { if (d == "Default") continue; _vcDevOpt.AddItem(d); if (d == _vcDevice) sel = _vcDevOpt.ItemCount - 1; }
        _vcDevOpt.Select(sel);
    }

    void VcAskMicPermission()
    {
        if (OS.GetName() == "Android" && !OS.GetGrantedPermissions().Contains("android.permission.RECORD_AUDIO")) OS.RequestPermission("android.permission.RECORD_AUDIO");
    }

    // ---------------------------------------------------------------- session window: mute row + list marks
    HBoxContainer _vcRow; Button _vcMuteBtn; Label _vcRowNote; double _vcListAt; string _vcListSig = "";

    void VcPanel() => Callable.From(VcPanelRow).CallDeferred();
    void VcPanelRow()
    {
        if (_coopUserList == null || !GodotObject.IsInstanceValid(_coopUserList)) return;
        if (_vcRow == null || !GodotObject.IsInstanceValid(_vcRow))
        {
            _vcRow = new HBoxContainer { Name = "CoopVoiceRow" };
            _vcMuteBtn = new Button { Text = "Mute voice", TooltipText = "You stop hearing the selected players (only you; they are not told)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            _vcMuteBtn.Pressed += () =>
            {
                var s = CoopSelPlayers();
                if (s.Count == 0) { CoopStatus("Select one or more players in the list first."); return; }
                bool mute = s.Any(id => !_vcMuted.Contains(id));
                foreach (var id in s) { if (mute) _vcMuted.Add(id); else _vcMuted.Remove(id); if (mute && _vcSpk.TryGetValue(id, out var sp)) sp.Jit.Clear(); }
                VcStateChanged(); VcListMarks(true); VcRowRefresh();
            };
            _vcRowNote = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
            _vcRowNote.AddThemeFontSizeOverride("font_size", 12);
            _vcRow.AddChild(_vcMuteBtn); _vcRow.AddChild(_vcRowNote);
            var parent = _coopUserList.GetParent();
            parent.AddChild(_vcRow);
            parent.MoveChild(_vcRow, _coopUserList.GetIndex() + 1);
            _coopUserList.MultiSelected += (ix, on) => VcRowRefresh();
            _coopUserList.ItemSelected += ix => VcRowRefresh();
        }
        VcRowRefresh();
        VcListMarks(true);
    }

    void VcRowRefresh()
    {
        if (_vcRow == null || !GodotObject.IsInstanceValid(_vcRow)) return;
        _vcRow.Visible = CoopActive;
        var s = CoopSelPlayers();
        _vcMuteBtn.Text = s.Count > 0 && s.All(_vcMuted.Contains) ? "Unmute voice" : "Mute voice";
        _vcRowNote.Text = VcStatusText();
    }

    string VcStatusText()
    {
        if (!CoopActive) return "";
        if (_coopClient && !_vcHostHas && _vcHelloAt > 0 && CoopNow - _vcHelloAt > 5.0) return "Voice: the host's Rust Build has no voice chat";
        if (!_vcOn) return "Voice: off (Preferences ▸ Co-op)";
        if (_vcWhy == "permission") return "Voice: allow the microphone";
        if (_vcWhy == "input off") return "Voice: no microphone input";
        return (_vcOpenMic ? "Voice: open microphone" : $"Voice: hold {OS.GetKeycodeString(KBKey("coop.talk"))} to talk") + (_vcEveryone ? " · everyone hears everyone" : " · 60 m");
    }

    // " · talking" / " · muted" behind the names (the list is rebuilt by RefreshCoopPanel; marks are re-added here)
    void VcListMarks(bool force)
    {
        if (_coopUserList == null || !GodotObject.IsInstanceValid(_coopUserList) || !_coopUserList.IsVisibleInTree() && !force) return;
        var sig = string.Join(",", _coopNames.Keys.Select(id => VcMark(id)));
        if (!force && sig == _vcListSig) return;
        _vcListSig = sig;
        for (int i = 0; i < _coopUserList.ItemCount; i++)
        {
            var md = _coopUserList.GetItemMetadata(i); if (md.VariantType != Variant.Type.Int) continue;
            int id = md.AsInt32();
            string t = _coopUserList.GetItemText(i);
            foreach (var m in new[] { "  · talking", "  · muted", "  · voice on" }) { int k = t.IndexOf(m, System.StringComparison.Ordinal); if (k >= 0) t = t[..k]; }
            _coopUserList.SetItemText(i, t + VcMark(id));
        }
    }
    string VcMark(int id)
    {
        if (!CoopActive) return "";
        if (_vcMuted.Contains(id)) return "  · muted";
        int me = _coopHost ? 0 : _coopPeerId;
        if (id == me ? _vcWasSending : VcSpeaking(id)) return "  · talking";
        return _vcOnIds.Contains(id) ? "  · voice on" : "";
    }

    // ---------------------------------------------------------------- per frame: HUD mark, avatar icons, preferences meter, list
    Label _vcHud; Texture2D _vcIconTex;
    void VcHudTick(double now)
    {
        if (_vcMeter != null && GodotObject.IsInstanceValid(_vcMeter) && _vcMeter.IsVisibleInTree())
        {
            _vcMeter.Value = Mathf.Clamp(Mathf.Sqrt(_vcLevelShow / 0.5f), 0f, 1f);   // square-root scale: quiet voices still move the bar
            _vcMeter.Modulate = _vcLevelShow >= _vcThreshold ? new Color(0.55f, 1f, 0.55f) : Colors.White;
            string note = !VcCapturing ? "The bar moves while voice chat is on in a session or during the microphone test." :
                _vcWhy == "permission" ? "Allow Rust Build to use the microphone (Android asks once)." : _vcWhy == "input off" ? "Microphone input is not available in this build." :
                _vcTestSrc != null ? "Test signal." : $"Microphone: {AudioServer.InputDevice}";
            if (_vcMeterNote.Text != note) _vcMeterNote.Text = note;
            if (_vcTestBtn.ButtonPressed != _vcMicTest) _vcTestBtn.SetPressedNoSignal(_vcMicTest);
        }
        if (now >= _vcListAt) { _vcListAt = now + 0.25; VcListMarks(false); if (_vcRow != null && GodotObject.IsInstanceValid(_vcRow) && _vcRow.IsVisibleInTree()) _vcRowNote.Text = VcStatusText(); }
        // you are sending
        bool show = CoopActive && _vcOn && _vcTalking && VcSession;
        if (show && (_vcHud == null || !GodotObject.IsInstanceValid(_vcHud)) && _uiLayer != null)
        {
            _vcHud = new Label { Name = "VoiceTalking", AnchorLeft = 0.5f, AnchorRight = 0.5f, AnchorTop = 1, AnchorBottom = 1, OffsetLeft = -200, OffsetRight = 200, OffsetTop = -78, OffsetBottom = -54, HorizontalAlignment = HorizontalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
            _vcHud.AddThemeFontSizeOverride("font_size", 16);
            _vcHud.AddThemeConstantOverride("outline_size", 5);
            _vcHud.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
            _uiLayer.AddChild(_vcHud);
        }
        if (_vcHud != null && GodotObject.IsInstanceValid(_vcHud))
        {
            _vcHud.Visible = show;
            if (show)
            {
                string t = _vcAnyone ? "● Talking" : "● Talking (nobody in range hears you)";
                if (_vcHud.Text != t) _vcHud.Text = t;
                _vcHud.Modulate = _vcAnyone ? new Color(0.5f, 1f, 0.5f) : new Color(1f, 0.8f, 0.4f);
            }
        }
        // speaker icon over talking avatars
        foreach (var (id, s) in _vcSpk)
        {
            bool talk = now < s.TalkUntil && !_vcMuted.Contains(id) && _coopViz.TryGetValue(id, out var v) && v.Root != null && GodotObject.IsInstanceValid(v.Root);
            if (talk && (s.Icon == null || !GodotObject.IsInstanceValid(s.Icon)))
            {
                _vcIconTex ??= VcSpeakerIcon();
                s.Icon = new Sprite3D { Name = "VoiceIcon", Texture = _vcIconTex, PixelSize = 0.0011f, FixedSize = true, NoDepthTest = true, RenderPriority = 111, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Position = new Vector3(0, 0.78f, 0), Modulate = CoopPeerColor(id).Lightened(0.3f) };
                _coopViz[id].Root.AddChild(s.Icon);
            }
            if (s.Icon != null && GodotObject.IsInstanceValid(s.Icon)) s.Icon.Visible = talk;
        }
    }

    // a small loudspeaker with two sound waves, white on transparent
    static Texture2D VcSpeakerIcon()
    {
        const int N = 48;
        var img = Image.CreateEmpty(N, N, false, Image.Format.Rgba8);
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                float fx = x + 0.5f, fy = y + 0.5f, cy = N / 2f, a = 0f;
                if (fx >= 6 && fx <= 14 && Mathf.Abs(fy - cy) <= 6) a = 1f;   // box
                if (fx > 14 && fx <= 24 && Mathf.Abs(fy - cy) <= 6 + (fx - 14) * 1.0f) a = 1f;   // cone
                float r = new Vector2(fx - 22, fy - cy).Length(), ang = Mathf.Abs(Mathf.Atan2(fy - cy, fx - 22));
                if (fx > 26 && ang < 0.8f && (Mathf.Abs(r - 12) < 2f || Mathf.Abs(r - 19) < 2f)) a = 1f;   // waves
                img.SetPixel(x, y, a > 0 ? Colors.White : new Color(0, 0, 0, 0));
            }
        return ImageTexture.CreateFromImage(img);
    }

    // push to talk: the talk key does nothing else while voice chat is on in a session (UiInputRelay sees keys first)
    UiInputRelay _vcKeyRelay;
    void VcEnsureKeyRelay()
    {
        if (_vcKeyRelay != null && GodotObject.IsInstanceValid(_vcKeyRelay)) return;
        _vcKeyRelay = new UiInputRelay { Name = "VoiceKeys" };
        _vcKeyRelay.OnInput = e =>
        {
            if (e is not InputEventKey k || !_vcOn || _vcOpenMic || !VcSession) return false;
            var f = GetViewport()?.GuiGetFocusOwner();
            if (f is LineEdit or TextEdit) return false;
            return KCode(KBKey("coop.talk")) is var code && code != Key.None && k.Keycode == code && !k.CtrlPressed && !k.AltPressed;
        };
        AddChild(_vcKeyRelay);
    }
}
