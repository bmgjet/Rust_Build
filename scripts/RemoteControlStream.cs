using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RustBuild;

// Remote Control streaming and input (RemoteControl.cs has the server). Main thread: input from the browsers is turned into
// normal Godot input events (Input.ParseInputEvent: the editor cannot tell them from the desktop mouse / keyboard) and the
// window picture is read back at a capped rate, only while a viewer is ready for a frame (one frame in flight per viewer,
// acknowledged by the page = flow control on slow links). Worker thread: scale, skip unchanged pictures, JPEG encode, send.
// Quality and size adapt to the measured round trip.
public partial class Main
{
    sealed class RcIn
    {
        public RcViewer V; public string T, Code, Key, S;
        public float X = -1, Y = -1, Dx, Dy; public int B, M; public bool Dbl, Rep, Rel;
    }
    readonly ConcurrentQueue<RcIn> _rcIn = new();

    volatile bool _rcReadPending, _rcForce; int _rcEncQueued; readonly object _rcEncLock = new();
    double _rcLastCap, _rcLastInput, _rcUiAcc;
    int _rcSame; uint _rcSeq;
    float _rcScale = 1f;
    Image _rcPrev;
    double _rcCapMs, _rcEncMs; int _rcFramesOut; double _rcFpsWin, _rcFpsShown; int _rcSkipped;
    Vector2 _rcMouse; MouseButtonMask _rcButtons; readonly HashSet<Key> _rcKeys = new();
    CanvasLayer _rcBadgeLayer; Button _rcBadge;

    void RcStreamReset()
    {
        _rcPrev?.Dispose(); _rcPrev = null; _rcSame = 0; _rcScale = 1f;
        RcReleaseAll();
        while (_rcIn.TryDequeue(out _)) { }
        if (_rcBadgeLayer != null && GodotObject.IsInstanceValid(_rcBadgeLayer)) _rcBadgeLayer.QueueFree();
        _rcBadgeLayer = null; _rcBadge = null;
    }

    // Connection thread: parse one JSON message from a viewer.
    void RcOnMessage(RcViewer v, string json)
    {
        if (json.Length > 8192) return;
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string t = r.TryGetProperty("t", out var tp) ? tp.GetString() : null;
        if (t == null) return;
        float F(string k, float def = 0f) => r.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetSingle() : def;
        int I(string k) => r.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
        string S(string k) => r.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        bool B(string k) => r.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.True;
        switch (t)
        {
            case "ack":
            {
                uint n = (uint)I("n");
                lock (v.W)
                {
                    long sent = v.SentAt[n & 7];
                    if (sent > 0) { double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - sent) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; v.Rtt = v.Rtt * 0.8 + ms * 0.2; v.SentAt[n & 7] = 0; }
                    v.Inflight = Math.Max(0, v.Inflight - 1);
                }
                return;
            }
            case "ping": return;
            case "hello": case "size":
                v.WantW = Math.Clamp(I("w"), 320, 3840); v.Touch = B("touch") || v.Touch; v.Quality = Math.Clamp(I("q"), 0, 3);
                _rcForce = true;
                if (t == "hello") v.SendText("{\"t\":\"info\",\"viewOnly\":" + (_rcViewOnlyPref ? "true" : "false") + ",\"version\":\"" + AppVersion + "\"}");
                return;
        }
        if (_rcViewOnlyPref) return;
        _rcIn.Enqueue(new RcIn { V = v, T = t, X = F("x", -1f), Y = F("y", -1f), Dx = F("dx"), Dy = F("dy"), B = I("b"), M = I("m"), Code = S("code"), Key = S("key"), S = S("s"), Dbl = B("dbl"), Rep = B("rep"), Rel = B("rel") });
    }

    // ---------------------------------------------------------------- main thread tick
    void RcTick(double dt)
    {
        double now = Time.GetTicksMsec() / 1000.0;
        int n = 0;
        while (n++ < 400 && _rcIn.TryDequeue(out var e))
        {
            try { RcApply(e, now); } catch (Exception ex) { GD.PrintErr("[remote] input: " + ex.Message); }
        }
        RcCapture(now);
        _rcUiAcc += dt;
        if (_rcUiAcc >= 0.5)
        {
            _rcFpsShown = _rcFramesOut / Math.Max(0.001, now - _rcFpsWin); _rcFramesOut = 0; _rcFpsWin = now; _rcUiAcc = 0;
            RcBadgeTick();
            if (_rcLogDirty) RcUiRefresh();
        }
    }

    void RcCapture(double now)
    {
        if (_rcReadPending) { if (now - _rcBusySince < 3) return; _rcReadPending = false; }   // a lost read-back must not stop the stream
        if (Volatile.Read(ref _rcEncQueued) >= 2) return;   // the encoder is behind: let it catch up
        List<RcViewer> ready;
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_rcViewers)
        {
            foreach (var v in _rcViewers)   // a lost acknowledgement must not stall a viewer for ever
                lock (v.W) if (v.Inflight > 0 && v.SentAt.All(s => s == 0 || (ts - s) > System.Diagnostics.Stopwatch.Frequency * 4)) v.Inflight = 0;
            ready = _rcViewers.Where(v => !v.Closed && v.Inflight < 2).ToList();   // two pictures in flight: read-back, encode and network overlap
        }
        if (ready.Count == 0) return;
        bool idle = _rcSame >= 6 && now - _rcLastInput > 1.5 && !_rcForce;
        double fps = idle ? 4 : _rcFps;   // nothing changing: look less often until something moves
        if (now - _rcLastCap < 1.0 / fps - 0.002) return;
        _rcLastCap = now;
        var vp = GetViewport();
        var tex = vp?.GetTexture();
        if (tex == null) return;
        int cursor = Input.MouseMode == Input.MouseModeEnum.Captured ? 255 : (int)DisplayServer.CursorGetShape();
        int want = ready.Max(v => v.WantW);
        int q = ready.Select(v => v.Quality == 0 ? _rcQualityPref : (_rcQualityPref == 0 ? v.Quality : Math.Min(v.Quality, _rcQualityPref))).Min();
        double rtt = ready.Max(v => v.Rtt);
        bool force = _rcForce; _rcForce = false;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _rcBusySince = now;
        // GPU readback without waiting: the picture arrives a frame or two later (a plain GetImage stalls the editor ~50 ms
        // on a small GPU). The Compatibility renderer has no RenderingDevice: it falls back to GetImage.
        _rcReadPending = true;
        if (_rcAsyncOk && RcAsyncCapture(tex, img => RcEncode(img, want, q, rtt, cursor, force, ready)))
        {
            _rcCapMs = _rcCapMs * 0.9 + (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency * 0.1;
            return;
        }
        _rcReadPending = false;
        var simg = tex.GetImage();
        _rcCapMs = _rcCapMs * 0.9 + (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency * 0.1;
        if (simg == null || simg.IsEmpty()) return;
        Interlocked.Increment(ref _rcEncQueued);
        Task.Run(() => RcEncode(simg, want, q, rtt, cursor, force, ready));
    }

    bool _rcAsyncOk = true; double _rcBusySince;

    bool RcAsyncCapture(Texture2D tex, Action<Image> done)
    {
        try
        {
            var rd = RenderingServer.GetRenderingDevice();
            if (rd == null) { _rcAsyncOk = false; return false; }
            var rid = RenderingServer.TextureGetRdTexture(tex.GetRid(), false);
            if (!rid.IsValid) { _rcAsyncOk = false; return false; }
            var fmt = rd.TextureGetFormat(rid);
            int w = (int)fmt.Width, h = (int)fmt.Height;
            Image.Format f;
            bool swap = false;
            switch (fmt.Format)
            {
                case RenderingDevice.DataFormat.R8G8B8A8Unorm: case RenderingDevice.DataFormat.R8G8B8A8Srgb: f = Image.Format.Rgba8; break;
                case RenderingDevice.DataFormat.B8G8R8A8Unorm: case RenderingDevice.DataFormat.B8G8R8A8Srgb: f = Image.Format.Rgba8; swap = true; break;
                case RenderingDevice.DataFormat.R16G16B16A16Sfloat: f = Image.Format.Rgbah; break;
                default: GD.Print($"[remote] picture format {fmt.Format}: using the slower read-back"); _rcAsyncOk = false; return false;
            }
            var err = rd.TextureGetDataAsync(rid, 0, Callable.From<byte[]>(data =>
            {
                _rcReadPending = false;
                if (data == null || data.Length < w * h * (f == Image.Format.Rgbah ? 8 : 4)) return;
                Interlocked.Increment(ref _rcEncQueued);
                Task.Run(() =>   // worker: the main thread only hands the bytes over
                {
                    try
                    {
                        if (swap) for (int i = 0; i + 3 < data.Length; i += 4) (data[i], data[i + 2]) = (data[i + 2], data[i]);
                        done(Image.CreateFromData(w, h, false, f, data));
                    }
                    catch (Exception e) { GD.PrintErr("[remote] picture: " + e.Message); Interlocked.Decrement(ref _rcEncQueued); }
                });
            }));
            if (err != Error.Ok) { _rcAsyncOk = false; return false; }
            return true;
        }
        catch (Exception e) { GD.Print("[remote] async read-back unavailable: " + e.Message); _rcAsyncOk = false; return false; }
    }

    void RcEncode(Image img, int want, int quality, double rtt, int cursor, bool force, List<RcViewer> ready)
    {
        lock (_rcEncLock) RcEncodeOne(img, want, quality, rtt, cursor, force, ready);   // one at a time: the unchanged-picture check needs order
    }

    void RcEncodeOne(Image img, int want, int quality, double rtt, int cursor, bool force, List<RcViewer> ready)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (quality == 0)   // auto: follow the round trip
            {
                if (rtt > 350) _rcScale = Math.Max(0.4f, _rcScale * 0.85f);
                else if (rtt < 110) _rcScale = Math.Min(1f, _rcScale * 1.06f);
            }
            float scale = quality switch { 1 => 0.6f, 2 => 0.8f, 3 => 1f, _ => _rcScale };
            int w = img.GetWidth(), h = img.GetHeight();
            int tw = Math.Min(w, Math.Min(2560, (int)(want * scale)));
            if (tw < w - 1) img.Resize(tw, Math.Max(1, (int)Math.Round(h * (double)tw / w)), Image.Interpolation.Bilinear);
            if (img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgb8);
            if (!force && _rcPrev != null && _rcPrev.GetWidth() == img.GetWidth() && _rcPrev.GetHeight() == img.GetHeight())
            {
                var m = img.ComputeImageMetrics(_rcPrev, false);
                if (m != null && m.ContainsKey("max") && (double)m["max"] <= 0.0) { _rcSame++; _rcSkipped++; img.Dispose(); return; }
            }
            _rcPrev?.Dispose(); _rcPrev = img; _rcSame = 0;
            float jq = quality switch { 1 => 0.45f, 2 => 0.65f, 3 => 0.85f, _ => rtt < 90 ? 0.72f : rtt < 220 ? 0.6f : 0.45f };
            byte[] jpg = img.SaveJpgToBuffer(jq);
            uint seq = ++_rcSeq;
            var head = new byte[10];
            head[0] = 1; BitConverter.TryWriteBytes(head.AsSpan(1, 4), seq);
            BitConverter.TryWriteBytes(head.AsSpan(5, 2), (ushort)img.GetWidth()); BitConverter.TryWriteBytes(head.AsSpan(7, 2), (ushort)img.GetHeight());
            head[9] = (byte)cursor;
            foreach (var v in ready)
            {
                if (v.Closed) continue;
                lock (v.W) { v.Inflight++; v.SentAt[seq & 7] = System.Diagnostics.Stopwatch.GetTimestamp(); }
                v.Send(2, head, jpg);
                v.Frames++;
            }
            _rcFramesOut++;
        }
        catch (Exception e) { GD.PrintErr("[remote] encode: " + e.Message); }
        finally
        {
            _rcEncMs = _rcEncMs * 0.9 + (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency * 0.1;
            Interlocked.Decrement(ref _rcEncQueued);
        }
    }

    // ---------------------------------------------------------------- input
    void RcApply(RcIn e, double now)
    {
        if (e.T == "join") { _rcForce = true; Notify($"Remote Control: {e.V.Ip} connected ({e.V.Agent})."); RcBadgeTick(); RcUiRefresh(); return; }
        if (e.T == "leave") { if (RcViewerCount() == 0) RcReleaseAll(); RcBadgeTick(); RcUiRefresh(); return; }
        _rcLastInput = now;
        var win = DisplayServer.WindowGetSize();
        Vector2 P() => e.X < 0 ? _rcMouse : new Vector2(Mathf.Clamp(e.X, 0, 1) * win.X, Mathf.Clamp(e.Y, 0, 1) * win.Y);
        void Mods(InputEventWithModifiers m)
        {
            m.ShiftPressed = (e.M & 1) != 0 || _rcKeys.Contains(Key.Shift);
            m.CtrlPressed = (e.M & 2) != 0 || _rcKeys.Contains(Key.Ctrl);
            m.AltPressed = (e.M & 4) != 0 || _rcKeys.Contains(Key.Alt);
            m.MetaPressed = (e.M & 8) != 0 || _rcKeys.Contains(Key.Meta);
        }
        switch (e.T)
        {
            case "mm":
            {
                var p = P();
                var rel = e.Rel ? new Vector2(e.Dx * win.X, e.Dy * win.Y) : p - _rcMouse;
                RcMotion(p, rel, Mods);
                break;
            }
            case "md": case "mu":
            {
                var p = P();
                if (p != _rcMouse) RcMotion(p, p - _rcMouse, Mods);
                var bi = e.B switch { 2 => MouseButton.Right, 3 => MouseButton.Middle, _ => MouseButton.Left };
                var mask = bi switch { MouseButton.Right => MouseButtonMask.Right, MouseButton.Middle => MouseButtonMask.Middle, _ => MouseButtonMask.Left };
                bool down = e.T == "md";
                if (down) _rcButtons |= mask; else _rcButtons &= ~mask;
                var ev = new InputEventMouseButton { ButtonIndex = bi, Pressed = down, Position = p, GlobalPosition = p, ButtonMask = _rcButtons, DoubleClick = down && e.Dbl };
                Mods(ev);
                Input.ParseInputEvent(ev);
                break;
            }
            case "wh":
            {
                var p = P();
                if (p != _rcMouse) RcMotion(p, p - _rcMouse, Mods);
                void Wheel(MouseButton b, float amount)
                {
                    int steps = Math.Clamp((int)Math.Round(Math.Abs(amount) / 100f), 1, 6);
                    for (int i = 0; i < steps; i++)
                        foreach (bool down in new[] { true, false })
                        {
                            var w = new InputEventMouseButton { ButtonIndex = b, Pressed = down, Position = p, GlobalPosition = p, Factor = 1f, ButtonMask = _rcButtons };
                            Mods(w); Input.ParseInputEvent(w);
                        }
                }
                if (Math.Abs(e.Dy) >= 1) Wheel(e.Dy < 0 ? MouseButton.WheelUp : MouseButton.WheelDown, e.Dy);
                if (Math.Abs(e.Dx) >= 1) Wheel(e.Dx < 0 ? MouseButton.WheelLeft : MouseButton.WheelRight, e.Dx);
                break;
            }
            case "kd": case "ku":
            {
                bool down = e.T == "kd";
                Key phys = RcKeyFromCode(e.Code);
                string k = e.Key ?? "";
                long uni = k.Length == 1 || (k.Length == 2 && char.IsSurrogatePair(k, 0)) ? char.ConvertToUtf32(k, 0) : 0;
                Key logical = phys;
                if (uni >= 'a' && uni <= 'z') logical = (Key)(uni - 32); else if (uni >= 'A' && uni <= 'Z') logical = (Key)uni;
                else if (phys == Key.None && uni > 0 && uni < 128) logical = (Key)char.ToUpperInvariant((char)uni);
                if (logical == Key.None && phys == Key.None && uni == 0) break;
                if (down) _rcKeys.Add(logical); else _rcKeys.Remove(logical);
                var ev = new InputEventKey { Keycode = logical, PhysicalKeycode = phys == Key.None ? logical : phys, KeyLabel = logical, Pressed = down, Echo = down && e.Rep };
                Mods(ev);
                if (down && uni >= 32 && !ev.CtrlPressed && !ev.AltPressed && !ev.MetaPressed) ev.Unicode = uni;
                Input.ParseInputEvent(ev);
                break;
            }
            case "txt":   // phone keyboards: typed text (no key codes)
            {
                string s = e.S ?? "";
                if (s.Length > 256) s = s[..256];
                for (int i = 0; i < s.Length; i++)
                {
                    int cp = char.ConvertToUtf32(s, i); if (char.IsHighSurrogate(s[i])) i++;
                    Key kc = cp >= 'a' && cp <= 'z' ? (Key)(cp - 32) : (cp >= 'A' && cp <= 'Z') || (cp >= '0' && cp <= '9') || cp == ' ' ? (Key)cp : Key.None;
                    foreach (bool down in new[] { true, false })
                    {
                        var ev = new InputEventKey { Keycode = kc, PhysicalKeycode = kc, KeyLabel = kc, Pressed = down, Unicode = down ? cp : 0, ShiftPressed = cp >= 'A' && cp <= 'Z' };
                        Input.ParseInputEvent(ev);
                    }
                }
                break;
            }
            case "release": RcReleaseAll(); break;
        }
    }

    void RcMotion(Vector2 p, Vector2 rel, Action<InputEventWithModifiers> mods)
    {
        var mm = new InputEventMouseMotion { Position = p, GlobalPosition = p, Relative = rel, ScreenRelative = rel, ButtonMask = _rcButtons };
        mods(mm);
        _rcMouse = p;
        Input.ParseInputEvent(mm);
    }

    // A viewer left (or the page lost focus): let go of everything it held, so the camera is not stuck looking / flying.
    void RcReleaseAll()
    {
        foreach (var k in _rcKeys.ToList()) Input.ParseInputEvent(new InputEventKey { Keycode = k, PhysicalKeycode = k, KeyLabel = k, Pressed = false });
        _rcKeys.Clear();
        foreach (var (b, m) in new[] { (MouseButton.Left, MouseButtonMask.Left), (MouseButton.Right, MouseButtonMask.Right), (MouseButton.Middle, MouseButtonMask.Middle) })
            if ((_rcButtons & m) != 0) { _rcButtons &= ~m; Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = b, Pressed = false, Position = _rcMouse, GlobalPosition = _rcMouse, ButtonMask = _rcButtons }); }
    }

    // Browser KeyboardEvent.code → Godot key.
    static Key RcKeyFromCode(string code)
    {
        if (string.IsNullOrEmpty(code)) return Key.None;
        if (code.Length == 4 && code.StartsWith("Key")) return (Key)code[3];
        if (code.Length == 6 && code.StartsWith("Digit")) return (Key)code[5];
        if (code.Length == 7 && code.StartsWith("Numpad") && char.IsDigit(code[6])) return Key.Kp0 + (code[6] - '0');
        if (code[0] == 'F' && int.TryParse(code[1..], out int fn) && fn >= 1 && fn <= 24) return Key.F1 + (fn - 1);
        return code switch
        {
            "Escape" => Key.Escape, "Tab" => Key.Tab, "Backspace" => Key.Backspace, "Enter" => Key.Enter, "NumpadEnter" => Key.KpEnter,
            "Insert" => Key.Insert, "Delete" => Key.Delete, "Home" => Key.Home, "End" => Key.End, "PageUp" => Key.Pageup, "PageDown" => Key.Pagedown,
            "ArrowLeft" => Key.Left, "ArrowUp" => Key.Up, "ArrowRight" => Key.Right, "ArrowDown" => Key.Down,
            "ShiftLeft" or "ShiftRight" => Key.Shift, "ControlLeft" or "ControlRight" => Key.Ctrl, "AltLeft" or "AltRight" => Key.Alt,
            "MetaLeft" or "MetaRight" or "OSLeft" or "OSRight" => Key.Meta, "CapsLock" => Key.Capslock, "Space" => Key.Space,
            "Minus" => Key.Minus, "Equal" => Key.Equal, "BracketLeft" => Key.Bracketleft, "BracketRight" => Key.Bracketright, "Backslash" => Key.Backslash,
            "Semicolon" => Key.Semicolon, "Quote" => Key.Apostrophe, "Backquote" => Key.Quoteleft, "Comma" => Key.Comma, "Period" => Key.Period, "Slash" => Key.Slash,
            "NumpadAdd" => Key.KpAdd, "NumpadSubtract" => Key.KpSubtract, "NumpadMultiply" => Key.KpMultiply, "NumpadDivide" => Key.KpDivide, "NumpadDecimal" => Key.KpPeriod,
            "ContextMenu" => Key.Menu, "PrintScreen" => Key.Print, "Pause" => Key.Pause, "ScrollLock" => Key.Scrolllock, "NumLock" => Key.Numlock,
            _ => Key.None,
        };
    }

    // ---------------------------------------------------------------- desktop badge
    // Bottom right while someone is connected, so the person at the PC always knows; click = Preferences ▸ Remote Control.
    void RcBadgeTick()
    {
        int n = RcViewerCount();
        if (n == 0) { if (_rcBadgeLayer != null && GodotObject.IsInstanceValid(_rcBadgeLayer)) _rcBadgeLayer.Visible = false; return; }
        if (_rcBadgeLayer == null || !GodotObject.IsInstanceValid(_rcBadgeLayer))
        {
            _rcBadgeLayer = new CanvasLayer { Name = "RemoteControlBadge", Layer = 90 };
            AddChild(_rcBadgeLayer);
            _rcBadge = new Button { FocusMode = Control.FocusModeEnum.None, TooltipText = "Someone is using this editor through Remote Control. Click for the settings, the connection log and Stop." };
            _rcBadge.AddThemeFontSizeOverride("font_size", 12);
            _rcBadge.AddThemeColorOverride("font_color", new Color(0.55f, 1f, 0.6f));
            _rcBadge.Pressed += () => OpenSettings("Remote Control");
            _rcBadgeLayer.AddChild(_rcBadge);
        }
        string ips; lock (_rcViewers) ips = string.Join(", ", _rcViewers.Where(v => !v.Closed).Select(v => v.Ip).Distinct());
        _rcBadge.Text = $"● Remote Control: {n} connected ({ips})";
        _rcBadgeLayer.Visible = true;
        var vs = GetViewport().GetVisibleRect().Size;
        _rcBadge.Size = _rcBadge.GetCombinedMinimumSize();
        _rcBadge.Position = new Vector2(vs.X - _rcBadge.Size.X - 8, vs.Y - _rcBadge.Size.Y - 30);
    }
}
