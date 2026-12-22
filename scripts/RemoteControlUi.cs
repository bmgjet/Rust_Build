using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Preferences ▸ Remote Control (RemoteControl.cs): turn on, address / port / host name, password, HTTPS certificate (or a
// self-signed one made here), viewers, frame rate, quality, the address to open + QR code, blocked addresses with Unblock,
// and the connection log.
public partial class Main
{
    readonly List<Action> _rcUi = new();
    int _rcMainTid = -1;
    FileDialog _rcCertDlg; bool _rcDlgKey;

    void RcUiRefresh()
    {
        if (System.Environment.CurrentManagedThreadId != _rcMainTid) { _rcLogDirty = true; return; }   // from a connection thread: the ticker refreshes
        _rcLogDirty = false;
        if (!IsInsideTree()) return;
        foreach (var r in _rcUi) try { r(); } catch (Exception e) { GD.PrintErr("[remote] ui: " + e.Message); }
    }

    static Label RcColLabel(VBoxContainer p, Color c)
    {
        var l = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(SettingsPageW - 30, 0) };
        l.AddThemeFontSizeOverride("font_size", 12);
        l.AddThemeColorOverride("font_color", c);
        p.AddChild(l);
        return l;
    }

    void RcSettingsPage(TabContainer tabs)
    {
        _rcMainTid = System.Environment.CurrentManagedThreadId;
        _rcUi.Clear();
        var p = SettingsPage(tabs, "Remote Control");
        SHead(p, "Remote Control");
        SNote(p, "Use this editor from a web browser on your phone, tablet or another computer: the browser shows the editor and your taps, clicks and keys work as if you were at this PC. The PC keeps working as normal at the same time.");
        SCheck(p, "Turn on Remote Control", () => _rcOn, on => { _rcOn = on; RcApply(); }, "Off by default. Needs a password (below). Windows may ask to allow Rust Build through the firewall.");
        var st = RcColLabel(p, new Color(1, 1, 1, 0.75f));
        var urlRow = new HBoxContainer();
        var copy = new Button { Text = "Copy address", FocusMode = Control.FocusModeEnum.None };
        copy.Pressed += () => { var u = RcUrls().FirstOrDefault(); if (u != null) { DisplayServer.ClipboardSet(u); Notify("Address copied: " + u); } };
        var open = new Button { Text = "Open in browser", FocusMode = Control.FocusModeEnum.None };
        open.Pressed += () => { var u = RcUrls().LastOrDefault(); if (u != null) OS.ShellOpen(u); };
        var logout = new Button { Text = "Log everyone out", FocusMode = Control.FocusModeEnum.None, TooltipText = "Closes every browser connection; they need the password again." };
        logout.Pressed += () => { RcEndAllSessions("logged out"); RcLog("", "everyone logged out from the PC"); Notify("Remote Control: everyone logged out."); };
        urlRow.AddChild(copy); urlRow.AddChild(open); urlRow.AddChild(logout);
        p.AddChild(urlRow);
        var qrBox = new HBoxContainer();
        var qr = new TextureRect { StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, CustomMinimumSize = new Vector2(150, 150), TextureFilter = CanvasItem.TextureFilterEnum.Nearest };
        var qrNote = new Label { Text = "Scan with your phone's camera to open the address.\nThe phone must be on the same network (Wi-Fi) as this PC.", AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, VerticalAlignment = VerticalAlignment.Center };
        qrNote.AddThemeFontSizeOverride("font_size", 12);
        qrBox.AddChild(qr); qrBox.AddChild(qrNote);
        p.AddChild(qrBox);
        string qrFor = null;
        void Status()
        {
            bool on = _rcSrv?.Running == true;
            int n = RcViewerCount();
            st.Text = "Status: " + _rcState + (on ? $"\nConnected now: {n}" : "");
            st.AddThemeColorOverride("font_color", on ? new Color(0.6f, 1f, 0.65f) : _rcState == "Off" ? new Color(1, 1, 1, 0.7f) : new Color(1f, 0.6f, 0.5f));
            urlRow.Visible = on; qrBox.Visible = on;
            string u = on ? RcUrls().FirstOrDefault() : null;
            if (on && u != qrFor) { qrFor = u; qr.Texture = RcQrTexture(u); }
        }
        _setRefresh.Add(Status); _rcUi.Add(Status);

        SHead(p, "Password");
        var pwRow = new HBoxContainer();
        var pw = new LineEdit { Secret = true, PlaceholderText = "new password (6 or more characters)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var setPw = new Button { Text = "Set password", FocusMode = Control.FocusModeEnum.None };
        var pwSt = RcColLabel(p, new Color(1, 1, 1, 0.7f));
        void SetPw()
        {
            string t = pw.Text ?? "";
            if (t.Length < 6) { Notify("The password needs 6 or more characters."); return; }
            RcSetPassword(t); pw.Text = ""; SavePrefs();
            RcLog("", "password changed");
            Notify("Remote Control password set.");
            if (_rcOn) RcStart(); else RcUiRefresh();
        }
        setPw.Pressed += SetPw; pw.TextSubmitted += _ => SetPw();
        pwRow.AddChild(pw); pwRow.AddChild(setPw);
        p.RemoveChild(pwSt);
        SRow(p, "Password", pwRow, "Required. Everyone who opens the address must type it. Only a scrambled check value is stored, never the password itself.");
        p.AddChild(pwSt);
        void PwSt() { pwSt.Text = RcHasPassword ? "A password is set. Setting a new one logs everyone out." : "No password yet: Remote Control can't be turned on until you set one."; pwSt.AddThemeColorOverride("font_color", RcHasPassword ? new Color(1, 1, 1, 0.7f) : new Color(1f, 0.62f, 0.35f)); }
        _setRefresh.Add(PwSt); _rcUi.Add(PwSt);

        SHead(p, "Connection");
        var bind = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        string[] bindVals = null;
        void FillBind()
        {
            var vals = new List<string> { "" }; var names = new List<string> { "All network connections" };
            foreach (var a in McpLanAddresses()) { vals.Add(a); names.Add(a); }
            vals.Add("127.0.0.1"); names.Add("This computer only (127.0.0.1)");
            if (!string.IsNullOrWhiteSpace(_rcBind) && !vals.Contains(_rcBind)) { vals.Add(_rcBind); names.Add(_rcBind + " (not found now)"); }
            bindVals = vals.ToArray();
            bind.Clear(); foreach (var n in names) bind.AddItem(n);
            bind.Selected = Math.Max(0, Array.IndexOf(bindVals, _rcBind ?? ""));
        }
        bind.ItemSelected += i => { if (_setSync || bindVals == null) return; _rcBind = bindVals[i]; SavePrefs(); if (_rcOn) RcStart(); };
        _setRefresh.Add(FillBind);
        SRow(p, "Listen on", bind, "Which of this PC's network addresses browsers can use. \"All network connections\" works for every network the PC is on.");
        var port = new SpinBox { MinValue = 1024, MaxValue = 65535, Step = 1, CustomMinimumSize = new Vector2(110, 0) };
        port.ValueChanged += v => { if (_setSync) return; _rcPort = (int)v; SavePrefs(); if (_rcOn) RcStart(); };
        _setRefresh.Add(() => port.Value = _rcPort);
        SRow(p, "Port", port, $"Default {RcDefaultPort}. Must differ from the co-op and AI assistant ports.");
        var host = new LineEdit { PlaceholderText = "optional, e.g. " + System.Environment.MachineName.ToLowerInvariant() + ".local" };
        host.TextChanged += t => { if (_setSync) return; _rcHost = t.Trim(); SavePrefs(); RcUiRefresh(); };
        host.FocusExited += () => { if (_rcSrv?.Running == true) RcStart(); };
        _setRefresh.Add(() => host.Text = _rcHost ?? "");
        SRow(p, "Host name", host, "A name for this PC to show in the address instead of a number (your network must know it). With HTTPS it should match the name in the certificate.");

        SHead(p, "Encryption (HTTPS)");
        SCheck(p, "Use HTTPS", () => _rcHttps, on => { _rcHttps = on; if (_rcOn) RcStart(); RefreshSettings(); }, "Encrypts the picture, your input and the password. Needs a certificate file. Without it the connection is plain HTTP: use it only on a network you trust.");
        LineEdit FileRow(string label, Func<string> get, Action<string> set, bool key, string tip)
        {
            var hb = new HBoxContainer();
            var le = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0), PlaceholderText = key ? "only for a .pem certificate" : ".pfx / .p12 or .pem / .crt" };
            le.TextChanged += t => { if (_setSync) return; set(t.Trim()); SavePrefs(); };
            le.FocusExited += () => { if (_rcOn && _rcHttps) RcStart(); };
            var b = new Button { Text = "Browse…", FocusMode = Control.FocusModeEnum.None };
            b.Pressed += () => RcBrowseCert(key);
            hb.AddChild(le); hb.AddChild(b);
            _setRefresh.Add(() => le.Text = get() ?? "");
            SRow(p, label, hb, tip);
            return le;
        }
        FileRow("Certificate file", () => _rcCertFile, v => _rcCertFile = v, false, "A .pfx / .p12 file (certificate + key in one), or a .pem / .crt certificate with its key file below.");
        FileRow("Key file", () => _rcKeyFile, v => _rcKeyFile = v, true, "The private key (.pem / .key) that belongs to a .pem certificate. Leave empty for .pfx files.");
        var cpw = new LineEdit { Secret = true, PlaceholderText = "if the certificate or key has one" };
        cpw.TextChanged += t => { if (_setSync) return; _rcCertPw = t; SavePrefs(); };
        cpw.FocusExited += () => { if (_rcOn && _rcHttps) RcStart(); };
        _setRefresh.Add(() => cpw.Text = _rcCertPw ?? "");
        SRow(p, "Certificate password", cpw, "The password of the .pfx file or of an encrypted key.");
        var mk = SButton(p, "Make a self-signed certificate", () =>
        {
            string path = UserFile("remote_control_cert.pfx");
            string err = RcMakeSelfSigned(path, _rcCertPw);
            if (err != null) { Notify("Could not make the certificate: " + err); return; }
            _rcCertFile = path; _rcKeyFile = ""; _rcHttps = true; SavePrefs();
            RcLog("", "self-signed certificate made");
            Notify("Certificate made and HTTPS turned on.");
            if (_rcOn) RcStart();
            RefreshSettings();
        }, "Makes a certificate for this PC (its name and addresses) and turns HTTPS on. Browsers show a warning the first time because nobody vouches for it: choose Advanced ▸ Continue. The connection is still encrypted.");
        SNote(p, "Browsers warn about a self-signed certificate once per device. A certificate from a certificate authority for your own domain (for example from Let's Encrypt) has no warning.");

        SHead(p, "Viewers");
        SSpin(p, "Max viewers at once", 1, 10, 1, "", () => _rcMaxViewers, v => { _rcMaxViewers = (int)v; if (_rcSrv != null) _rcSrv.MaxConnections = Math.Max(10, _rcMaxViewers * 6 + 4); });
        SSpin(p, "Frame rate limit", 5, 30, 1, " fps", () => _rcFps, v => _rcFps = (int)v, "Pictures per second sent to the browsers at most. Lower = less work for this PC and less data. When nothing changes on screen, fewer are sent.");
        var qual = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (var n in new[] { "Automatic (follows the connection)", "Low", "Medium", "High" }) qual.AddItem(n);
        qual.ItemSelected += i => { if (_setSync) return; _rcQualityPref = (int)i; SavePrefs(); };
        _setRefresh.Add(() => qual.Selected = _rcQualityPref);
        SRow(p, "Picture quality", qual, "Highest quality the browsers get. Each browser can pick a lower one in its top bar.");
        SSpin(p, "Stay logged in for", 1, 168, 1, " h", () => _rcSessionHours, v => _rcSessionHours = (int)v, "After this the browser asks for the password again.");
        SCheck(p, "View only", () => _rcViewOnlyPref, on => _rcViewOnlyPref = on, "Browsers can watch but not click or type.");

        SHead(p, "Blocked addresses");
        SNote(p, $"{RcFailMax} wrong passwords within a minute block the device's address for {RcBlockBaseMin} minutes; each new block doubles the time (up to a day).");
        var blocks = new VBoxContainer();
        p.AddChild(blocks);
        void Blocks()
        {
            foreach (var c in blocks.GetChildren()) { blocks.RemoveChild(c); c.QueueFree(); }
            var list = RcBlockList();
            if (list.Count == 0) { var l = new Label { Text = "None", Modulate = new Color(1, 1, 1, 0.6f) }; l.AddThemeFontSizeOverride("font_size", 12); blocks.AddChild(l); return; }
            foreach (var (ip, until, nb) in list)
            {
                var hb = new HBoxContainer();
                var l = new Label { Text = $"{ip}   until {until:HH:mm}{(nb > 1 ? $"  (blocked {nb} times)" : "")}", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                l.AddThemeColorOverride("font_color", new Color(1f, 0.62f, 0.35f));
                var ub = new Button { Text = "Unblock", FocusMode = Control.FocusModeEnum.None };
                string ipc = ip; ub.Pressed += () => RcUnblock(ipc);
                hb.AddChild(l); hb.AddChild(ub); blocks.AddChild(hb);
            }
        }
        _setRefresh.Add(Blocks); _rcUi.Add(Blocks);

        SHead(p, "Connection log");
        var log = new TextEdit { Editable = false, CustomMinimumSize = new Vector2(SettingsPageW - 30, 150), WrapMode = TextEdit.LineWrappingMode.Boundary };
        log.AddThemeFontSizeOverride("font_size", 11);
        p.AddChild(log);
        void Log()
        {
            List<(DateTime t, string ip, string what)> l; lock (_rcLog) l = _rcLog.TakeLast(200).ToList();
            log.Text = l.Count == 0 ? "Nothing yet." : string.Join("\n", l.AsEnumerable().Reverse().Select(e => $"{e.t:HH:mm:ss}  {(e.ip.Length > 0 ? e.ip + "  " : "")}{e.what}"));
        }
        _setRefresh.Add(Log); _rcUi.Add(Log);
        var lrow = new HBoxContainer();
        var lf = new Button { Text = "Open the log file", FocusMode = Control.FocusModeEnum.None };
        lf.Pressed += () => { if (System.IO.File.Exists(RcLogFile)) OS.ShellOpen(RcLogFile); else Notify("No log file yet."); };
        var how = new Button { Text = "How to…", FocusMode = Control.FocusModeEnum.None };
        how.Pressed += () => HowToOpen("remote-control");
        lrow.AddChild(lf); lrow.AddChild(how);
        p.AddChild(lrow);
        SNote(p, "Safety: use a strong password, keep HTTPS on when you can, and never forward this port on your router unless you know what you are doing. A green note at the bottom right of the editor shows whenever someone is connected.");
    }

    void RcBrowseCert(bool key)
    {
        _rcDlgKey = key;
        if (_rcCertDlg == null)
        {
            _rcCertDlg = new FileDialog { ModeOverridesTitle = false, Title = "Choose the certificate", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, OkButtonText = "Use" };
            _rcCertDlg.FileSelected += f =>
            {
                if (_rcDlgKey) _rcKeyFile = f; else _rcCertFile = f;
                SavePrefs(); RefreshSettings();
                if (_rcOn && _rcHttps) RcStart();
            };
            AddChild(_rcCertDlg);
        }
        _rcCertDlg.Title = key ? "Choose the key file" : "Choose the certificate";
        _rcCertDlg.Filters = key ? new[] { "*.pem, *.key ; Private key", "* ; All files" } : new[] { "*.pfx, *.p12, *.pem, *.crt, *.cer ; Certificates", "* ; All files" };
        string cur = key ? _rcKeyFile : _rcCertFile;
        if (!string.IsNullOrEmpty(cur) && System.IO.File.Exists(cur)) _rcCertDlg.CurrentDir = System.IO.Path.GetDirectoryName(cur);
        _rcCertDlg.PopupCentered(new Vector2I(900, 600));
    }

    static ImageTexture RcQrTexture(string text)
    {
        var m = RemoteControlQr.Encode(text);
        if (m == null) return null;
        int n = m.GetLength(0), q = 4, px = 4, size = (n + q * 2) * px;
        var img = Image.CreateEmpty(size, size, false, Image.Format.Rgb8);
        img.Fill(Colors.White);
        for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
            if (m[y, x]) img.FillRect(new Rect2I((x + q) * px, (y + q) * px, px, px), Colors.Black);
        return ImageTexture.CreateFromImage(img);
    }
}
