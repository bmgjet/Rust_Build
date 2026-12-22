using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NV = System.Numerics.Vector3;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Relay Server (admin) windows: the start screen button, the Connect window (profiles, RCON + relay receiver settings)
// and the admin workspace (Overview, Players, Console, Chat, Server, Events, Entities, Log). Logic: RelayServer.cs.
public partial class Main
{
    static readonly CultureInfo RlInv = CultureInfo.InvariantCulture;
    PanelContainer _rlConnWin, _rlWin;
    bool _rlFromStart, _rlShowBots;

    // start screen (Main.EnsureStartMenu hook)
    Button RelayStartButton()
    {
        var b = new Button { Text = "Relay Server (admin)…", CustomMinimumSize = new Vector2(0, 34), TooltipText = "Watch and control a running Rust server: its map, players and entities live, console, chat, kick / ban / give / teleport, server settings." };
        b.Pressed += () => { HideStartMenu(); RelayShowConnect(); _rlFromStart = true; };
        return b;
    }

    // File menu / start screen: the Connect window, or the workspace when already connected
    public void RelayOpen() { if (_rlActive) RelayShowWindow(); else RelayShowConnect(); }

    // ------------------------------------------------------------------ connect window
    OptionButton _rlcProfile, _rlcBind, _rlcAddrPick; LineEdit _rlcName, _rlcHost, _rlcPass, _rlcToken, _rlcPublic; SpinBox _rlcPort, _rlcListen;
    CheckBox _rlcRemember, _rlcSecure, _rlcUseRelay, _rlcOnly, _rlcAuto, _rlcEncrypt; Label _rlcStatus; Button _rlcConnect;

    void RelayShowConnect()
    {
        RelayLoadCfg();
        if (_rlConnWin == null) RelayBuildConnect();
        RelayFillProfiles(_rlCfg.Last);
        _rlcStatus.Text = ""; _rlcConnect.Disabled = false;
        var vs = GetViewport().GetVisibleRect().Size;
        _rlConnWin.Position = new Vector2(Mathf.Max(8, (vs.X - 640) / 2), Mathf.Max(48, (vs.Y - 640) / 2));
        _rlConnWin.Visible = true; _rlConnWin.MoveToFront();
    }

    void RelayBuildConnect()
    {
        _rlConnWin = new PanelContainer { Name = "RelayConnectWindow", Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        _rlConnWin.AddChild(vb);
        MakeFloating(_rlConnWin, "Relay Server — Connect", 640, 0);
        _rlConnWin.VisibilityChanged += () => { if (!_rlConnWin.Visible && _rlFromStart && !_rlActive && string.IsNullOrEmpty(MapFile)) { _rlFromStart = false; ShowStartMenu(); } };
        var intro = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(610, 0), Modulate = new Color(1, 1, 1, 0.75f),
            Text = "Control a running Rust server. RCON (the server's web console) carries every command. The Rust Relay sends this editor the server's map and everything happening in the world live; this editor receives it on the port below." };
        vb.AddChild(intro);
        // profile
        var pr = new HBoxContainer(); pr.AddThemeConstantOverride("separation", 6);
        pr.AddChild(new Label { Text = "Profile" });
        _rlcProfile = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rlcProfile.ItemSelected += ix => RelayFillProfiles(_rlcProfile.GetItemText((int)ix));
        pr.AddChild(_rlcProfile);
        var nw = new Button { Text = "New" }; nw.Pressed += () => { RelayFillForm(new RelayProfile { Name = "Server " + (_rlCfg.Profiles.Count + 1), Token = "" }, "", RelayCrypto.NewToken()); _rlcProfile.Select(-1); };
        pr.AddChild(nw);
        var del = new Button { Text = "Delete" };
        del.Pressed += () => { var n = _rlcName.Text.Trim(); _rlCfg.Profiles.RemoveAll(p => p.Name == n); RelaySaveCfg(); RelayFillProfiles(""); };
        pr.AddChild(del);
        vb.AddChild(pr);
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 10); g.AddThemeConstantOverride("v_separation", 5);
        void Row(string label, Control c, string tip = "") { g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; if (tip.Length > 0) c.TooltipText = tip; g.AddChild(c); }
        _rlcName = new LineEdit { PlaceholderText = "Name of this profile" };
        Row("Name", _rlcName);
        g.AddChild(SectionLabel("Server control (RCON)")); g.AddChild(new Control());
        var hr = new HBoxContainer();
        _rlcHost = new LineEdit { PlaceholderText = "server address", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rlcHost.TextChanged += t => { if (_rlcBind != null && t.Trim().Length > 0) _rlcBind.Select(RelayIsLocalHost(t.Trim()) ? 1 : 0); };   // a server on this PC: listen on this PC only
        hr.AddChild(_rlcHost); hr.AddChild(new Label { Text = "Port" });
        _rlcPort = new SpinBox { MinValue = 1, MaxValue = 65535, Value = 28016 }; hr.AddChild(_rlcPort);
        Row("Address", hr, "The server's address and its RCON port (rcon.port; the server needs rcon.web 1 and an rcon.password). Leave the address empty to only watch through the relay.");
        var pw = new HBoxContainer();
        _rlcPass = new LineEdit { Secret = true, PlaceholderText = "rcon.password", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        pw.AddChild(_rlcPass);
        _rlcRemember = new CheckBox { Text = "Remember", TooltipText = "Keep the password, encrypted for your user account on this PC." }; pw.AddChild(_rlcRemember);
        _rlcSecure = new CheckBox { Text = "Secure (wss)", TooltipText = "The server has an RCON certificate (rcon.ssl)." }; pw.AddChild(_rlcSecure);
        Row("Password", pw, "Five wrong passwords make the server refuse this PC for 5 minutes.");
        g.AddChild(SectionLabel("Live view (Rust Relay)")); g.AddChild(new Control());
        _rlcUseRelay = new CheckBox { Text = "Receive the server's relay on this PC", ButtonPressed = true };
        Row("", _rlcUseRelay);
        var lr = new HBoxContainer();
        _rlcBind = new OptionButton(); _rlcBind.AddItem("All network adapters"); _rlcBind.AddItem("This PC only (127.0.0.1)");
        lr.AddChild(_rlcBind); lr.AddChild(new Label { Text = "Port" });
        _rlcListen = new SpinBox { MinValue = 1, MaxValue = 65535, Value = 28090 }; lr.AddChild(_rlcListen);
        Row("Listen on", lr, "The server connects to this port. A server on another PC needs this port open in this PC's firewall (or a port forward).");
        var tr = new HBoxContainer();
        _rlcToken = new LineEdit { Secret = true, Editable = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "relay token" };
        tr.AddChild(_rlcToken);
        var show = new Button { Text = "Show", ToggleMode = true }; show.Toggled += on => _rlcToken.Secret = !on; tr.AddChild(show);
        var newTok = new Button { Text = "New" }; newTok.Pressed += () => _rlcToken.Text = RelayCrypto.NewToken(); tr.AddChild(newTok);
        Row("Token", tr, "The secret the server must send with everything it relays (relay.cfg_server_auth_token). Anyone with it can feed this window data — keep it private.");
        var ar = new HBoxContainer();
        _rlcPublic = new LineEdit { PlaceholderText = "automatic", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ar.AddChild(_rlcPublic);
        _rlcAddrPick = new OptionButton { TooltipText = "Addresses of this PC" };
        _rlcAddrPick.ItemSelected += ix => _rlcPublic.Text = _rlcAddrPick.GetItemText((int)ix);
        ar.AddChild(_rlcAddrPick);
        Row("Server reaches this PC at", ar, "The address the server uses to send to this PC (this PC's LAN / public address, or the forwarded address). Automatic: 127.0.0.1 for a server on this PC, else this PC's first network address.");
        _rlcOnly = new CheckBox { Text = "Only accept the relay from the server's address", ButtonPressed = true };
        Row("", _rlcOnly);
        _rlcAuto = new CheckBox { Text = "Point the server's relay at this PC when connecting (needs RCON)", ButtonPressed = true };
        Row("", _rlcAuto);
        _rlcEncrypt = new CheckBox { Text = "Encrypt all relay traffic (costs the server CPU; chat and console are always encrypted)" };
        Row("", _rlcEncrypt);
        vb.AddChild(g);
        _rlcStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(610, 0) };
        _rlcStatus.AddThemeColorOverride("font_color", new Color(1f, 0.55f, 0.45f));
        vb.AddChild(_rlcStatus);
        var br = new HBoxContainer(); br.AddThemeConstantOverride("separation", 8);
        var copy = new Button { Text = "Copy server setup commands", TooltipText = "The relay.* commands to paste into the server console (or its startup config) when the editor can't send them over RCON." };
        copy.Pressed += () => { var p = RelayFormProfile(); DisplayServer.ClipboardSet(RelaySetupText(p, _rlcToken.Text.Trim())); _rlcStatus.AddThemeColorOverride("font_color", new Color(0.6f, 0.9f, 0.6f)); _rlcStatus.Text = "Copied: relay.cfg_server_url, relay.cfg_server_auth_token, relay.cfg_fakeplayer, relay.restart (the token is in it — paste it only into your server)."; };
        br.AddChild(copy);
        br.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _rlcConnect = new Button { Text = "Connect", CustomMinimumSize = new Vector2(110, 32) };
        _rlcConnect.Pressed += () => _ = RelayConnectPressed();
        br.AddChild(_rlcConnect);
        var cancel = new Button { Text = "Cancel", CustomMinimumSize = new Vector2(90, 32) };
        cancel.Pressed += () => _rlConnWin.Visible = false;
        br.AddChild(cancel);
        vb.AddChild(br);
    }

    string RelaySetupText(RelayProfile p, string token)
    {
        var a = string.IsNullOrWhiteSpace(p.PublicAddress) ? (RelayIsLocalHost(p.RconHost) ? "127.0.0.1" : RelayLocalAddresses().First()) : p.PublicAddress.Trim();
        return $"relay.cfg_server_url \"http://{a}:{p.ListenPort}\"\nrelay.cfg_server_auth_token \"{token}\"\nrelay.cfg_fakeplayer true\nrelay.cfg_sendconsoledata true\nrelay.cfg_encryptpackets {(p.EncryptAll ? "true" : "false")}\nrelay.restart\n";
    }

    void RelayFillProfiles(string select)
    {
        _rlcProfile.Clear();
        foreach (var p in _rlCfg.Profiles) _rlcProfile.AddItem(p.Name);
        var prof = _rlCfg.Profiles.FirstOrDefault(p => p.Name == select) ?? _rlCfg.Profiles.FirstOrDefault();
        if (prof == null) { RelayFillForm(new RelayProfile(), "", RelayCrypto.NewToken()); return; }
        _rlcProfile.Select(_rlCfg.Profiles.IndexOf(prof));
        RelayFillForm(prof, RelaySecret(prof.RconPass), RelaySecret(prof.Token) is { Length: > 0 } t ? t : RelayCrypto.NewToken());
    }

    void RelayFillForm(RelayProfile p, string pass, string token)
    {
        _rlcName.Text = p.Name; _rlcHost.Text = p.RconHost; _rlcPort.Value = p.RconPort; _rlcPass.Text = pass; _rlcRemember.ButtonPressed = p.RememberPass; _rlcSecure.ButtonPressed = p.RconSecure;
        _rlcUseRelay.ButtonPressed = p.UseRelay; _rlcBind.Select(p.Bind == "127.0.0.1" ? 1 : 0); _rlcListen.Value = p.ListenPort; _rlcToken.Text = token; _rlcPublic.Text = p.PublicAddress;
        _rlcOnly.ButtonPressed = p.OnlyServer; _rlcAuto.ButtonPressed = p.AutoSetup; _rlcEncrypt.ButtonPressed = p.EncryptAll;
        _rlcAddrPick.Clear(); foreach (var a in RelayLocalAddresses()) _rlcAddrPick.AddItem(a); _rlcAddrPick.Select(-1);
    }

    RelayProfile RelayFormProfile() => new()
    {
        Name = string.IsNullOrWhiteSpace(_rlcName.Text) ? "My server" : _rlcName.Text.Trim(), RconHost = _rlcHost.Text.Trim(), RconPort = (int)_rlcPort.Value, RconSecure = _rlcSecure.ButtonPressed,
        RememberPass = _rlcRemember.ButtonPressed, UseRelay = _rlcUseRelay.ButtonPressed, Bind = _rlcBind.Selected == 1 ? "127.0.0.1" : "0.0.0.0", ListenPort = (int)_rlcListen.Value,
        PublicAddress = _rlcPublic.Text.Trim(), OnlyServer = _rlcOnly.ButtonPressed, AutoSetup = _rlcAuto.ButtonPressed, EncryptAll = _rlcEncrypt.ButtonPressed,
    };

    async System.Threading.Tasks.Task RelayConnectPressed()
    {
        var p = RelayFormProfile();
        string pass = _rlcPass.Text, token = _rlcToken.Text.Trim();
        // save the profile (secrets encrypted, the password only when "Remember" is on)
        p.RconPass = p.RememberPass && pass.Length > 0 ? RelayProtect(pass) : "";
        p.Token = token.Length > 0 ? RelayProtect(token) : "";
        _rlCfg.Profiles.RemoveAll(x => x.Name == p.Name); _rlCfg.Profiles.Add(p); _rlCfg.Last = p.Name; RelaySaveCfg();
        _rlcConnect.Disabled = true;
        _rlcStatus.AddThemeColorOverride("font_color", new Color(0.75f, 0.82f, 0.92f)); _rlcStatus.Text = "Connecting…";
        string err;
        try { err = await RelayConnect(p, pass, token); }
        catch (Exception e) { err = e.GetBaseException().Message; }
        _rlcConnect.Disabled = false;
        if (!_rlActive) { _rlcStatus.AddThemeColorOverride("font_color", new Color(1f, 0.55f, 0.45f)); _rlcStatus.Text = "Not connected: " + err; return; }
        _rlFromStart = false;
        _rlConnWin.Visible = false;
        RelayShowWindow();
        if (err.Length > 0) Notify("Relay Server: " + err, LogWarn);
    }

    // ------------------------------------------------------------------ workspace
    TabContainer _rlTabs; Label _rlOverview, _rlMapLbl, _rlSelInfo, _rlEntInfo; Tree _rlPlayerTree, _rlConvarTree, _rlEventTree, _rlEntTree, _rlEntFields, _rlLogTree;
    RichTextLabel _rlConsoleBox, _rlChatBox; LineEdit _rlConsoleIn, _rlChatIn, _rlPlayerFilter, _rlConvarFilter, _rlEntFilter; OptionButton _rlEventFilter, _rlCamOpt;
    CheckBox _rlConfirmChk, _rlAutoMapChk, _rlViewChk, _rlNpcChk, _rlResChk, _rlRelayConChk;
    Button _rlOpenMapBtn, _rlSavBtn;
    readonly List<string> _rlHistory = new(); int _rlHistIx = -1;
    int _rlConsoleShown, _rlChatShown, _rlEventShown = -1, _rlLogShown = -1, _rlPlayersShown = -1, _rlConvarShown = -1;
    double _rlUiNext; ulong _rlSelSteam; ulong _rlSelEnt;

    void RelayShowWindow()
    {
        if (_rlWin == null) RelayBuildWindow();
        HideStartMenu();
        _rlWin.Visible = true; _rlWin.MoveToFront();
        RelayUiRefreshAll();
    }
    public void RelayToggleWindow() { if (!_rlActive) { RelayShowConnect(); return; } if (_rlWin == null) RelayBuildWindow(); _rlWin.Visible = !_rlWin.Visible; }

    void RelayUiRefreshAll() { _rlConsoleShown = _rlChatShown = 0; _rlEventShown = _rlLogShown = _rlPlayersShown = _rlConvarShown = -1; if (_rlConsoleBox != null) { _rlConsoleBox.Clear(); _rlChatBox.Clear(); } _rlUiNext = 0; if (_rlConfirmChk != null) { _rlConfirmChk.SetPressedNoSignal(_rlCfg?.Confirm ?? true); _rlAutoMapChk.SetPressedNoSignal(_rlCfg?.AutoOpenMap ?? true); } }

    static Tree RlTree(string[] cols, int[] widths)
    {
        var t = new Tree { Columns = cols.Length, ColumnTitlesVisible = true, HideRoot = true, SelectMode = Tree.SelectModeEnum.Row, SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        for (int i = 0; i < cols.Length; i++) { t.SetColumnTitle(i, cols[i]); t.SetColumnExpand(i, widths[i] == 0); if (widths[i] > 0) t.SetColumnCustomMinimumWidth(i, widths[i]); }
        t.CreateItem();
        return t;
    }
    static Button RlBtn(Container parent, string text, string tip, Action a)
    {
        var b = new Button { Text = text, TooltipText = tip, FocusMode = Control.FocusModeEnum.None };
        b.Pressed += a; parent.AddChild(b); return b;
    }
    static RichTextLabel RlLogBox() => new() { ScrollFollowing = true, SelectionEnabled = true, ContextMenuEnabled = true, BbcodeEnabled = false, SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 300) };

    void RelayBuildWindow()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _rlWin = new PanelContainer { Name = "RelayWindow", Position = new Vector2(Mathf.Max(8, vs.X - 930), 56), Visible = false, CustomMinimumSize = new Vector2(900, 560) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; _rlWin.AddChild(vb);
        MakeFloating(_rlWin, "Relay Server (admin)", 900, 560);
        _rlTabs = new TabContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(880, 500) };
        vb.AddChild(_rlTabs);
        _rlTabs.TabChanged += tabIx => { _rlUiNext = 0; if (_rlTabs.GetTabTitle(_rlTabs.CurrentTab) == "Server" && _rlConvars.Count == 0) _ = RelayLoadConvars(); };

        // --- Overview
        var ov = new VBoxContainer { Name = "Overview" }; ov.AddThemeConstantOverride("separation", 6); _rlTabs.AddChild(ov);
        _rlOverview = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(860, 0) };
        ov.AddChild(_rlOverview);
        ov.AddChild(new HSeparator());
        _rlMapLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(860, 0) };
        ov.AddChild(_rlMapLbl);
        var mr = new HFlowContainer(); mr.AddThemeConstantOverride("h_separation", 6);
        _rlOpenMapBtn = RlBtn(mr, "Open the server's map", "Open the map file the server sent through the relay.", () => AskUnsaved("Open the server's map", () => _ = RelayOpenMap(_rlMapPath)));
        RlBtn(mr, "Pick a .map…", "Open a map file yourself (the one the server runs).", RelayPickMap);
        RlBtn(mr, "Generate the procedural map", "Generate the server's procedural map from its world size and seed (RCON).", () => _ = RelayProcMap());
        _rlSavBtn = RlBtn(mr, "Open the world save", "Open the save snapshot the server sent (all entities) in the Server Save editor.", () => { if (_rlSavPath.Length > 0) SavOpenFile(_rlSavPath); });
        ov.AddChild(mr);
        ov.AddChild(new HSeparator());
        var lv = new HFlowContainer(); lv.AddThemeConstantOverride("h_separation", 10);
        _rlViewChk = new CheckBox { Text = "Show the live world", ButtonPressed = true, TooltipText = "Draw the server's entities and players over the map." };
        _rlViewChk.Toggled += on => _rlView = on; lv.AddChild(_rlViewChk);
        _rlNpcChk = new CheckBox { Text = "NPCs", ButtonPressed = true }; _rlNpcChk.Toggled += on => _rlShowNpcs = on; lv.AddChild(_rlNpcChk);
        _rlResChk = new CheckBox { Text = "Trees / ores", ButtonPressed = false, TooltipText = "Trees, ores and collectables the server spawned (many models)." }; _rlResChk.Toggled += on => _rlShowRes = on; lv.AddChild(_rlResChk);
        RlBtn(lv, "Labels…", "Which names are shown over players, NPCs, animals, ores, loot and vehicles, and up to what distance (also View ▸ Overlays ▸ Relay / Demo Player Labels).", DemLabelOpenSettings);   // DemoLabels.cs
        lv.AddChild(new Label { Text = "Camera" });
        _rlCamOpt = new OptionButton(); _rlCamOpt.AddItem("Free"); _rlCamOpt.AddItem("Follow the selected player"); _rlCamOpt.AddItem("Their eyes (first person)");
        _rlCamOpt.ItemSelected += ix => RelaySetCam((int)ix); lv.AddChild(_rlCamOpt);
        ov.AddChild(lv);
        var st = new HFlowContainer(); st.AddThemeConstantOverride("h_separation", 10);
        _rlConfirmChk = new CheckBox { Text = "Ask before changing the server", ButtonPressed = true, TooltipText = "Every command that changes the server asks first. Everything is written to the admin log either way." };
        _rlConfirmChk.Toggled += on => { RelayLoadCfg(); _rlCfg.Confirm = on; RelaySaveCfg(); };
        st.AddChild(_rlConfirmChk);
        _rlAutoMapChk = new CheckBox { Text = "Open the server's map when it arrives", ButtonPressed = true };
        _rlAutoMapChk.Toggled += on => { RelayLoadCfg(); _rlCfg.AutoOpenMap = on; RelaySaveCfg(); };
        st.AddChild(_rlAutoMapChk);
        _rlRelayConChk = new CheckBox { Text = "Relay console traffic in the Console tab" };
        _rlRelayConChk.Toggled += on => _rlShowRelayConsole = on; st.AddChild(_rlRelayConChk);
        ov.AddChild(st);
        var cr = new HFlowContainer(); cr.AddThemeConstantOverride("h_separation", 6);
        RlBtn(cr, "Point the server's relay here", "Set relay.cfg_server_url / token / fake player on the server over RCON and restart its relay.", () => RelaySetupServerRelay(true));
        RlBtn(cr, "Relay status", "relay.status on the server", () => RelayAdmin("Relay status", "relay.status", r => { RelayConsole(r); _rlTabs.CurrentTab = 2; }, changes: false));
        RlBtn(cr, "Reconnect", "Reconnect RCON / restart the receiver", () => _ = RelayReconnect());
        RlBtn(cr, "Disconnect", "Stop watching this server", () =>
        {
            bool stop = _rlProf?.StopRelayOnDisconnect == true && _rlRcon?.Online == true && _rlRecv != null;
            if (stop) RelayConfirm("Disconnect and stop the server's relay (relay.shutdown) so it stops sending to this PC", new[] { "relay.shutdown" }, () => { RelayDisconnect(true); _rlWin.Visible = false; });
            else { RelayDisconnect(false); _rlWin.Visible = false; }
        });
        ov.AddChild(cr);

        // --- Players
        var pv = new VBoxContainer { Name = "Players" }; _rlTabs.AddChild(pv);
        var pf = new HBoxContainer();
        _rlPlayerFilter = new LineEdit { PlaceholderText = "search name / SteamID", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rlPlayerFilter.TextChanged += _ => _rlPlayersShown = -1; pf.AddChild(_rlPlayerFilter);
        var bots = new CheckBox { Text = "Bots / NPCs", TooltipText = "Also list server bots and NPC players (scientists…)." };
        bots.Toggled += on => { _rlShowBots = on; _rlPlayersShown = -1; }; pf.AddChild(bots);
        _rlSelInfo = new Label { CustomMinimumSize = new Vector2(380, 0), ClipText = true }; pf.AddChild(_rlSelInfo);
        pv.AddChild(pf);
        _rlPlayerTree = RlTree(new[] { "Player", "SteamID", "State", "HP", "Ping", "Online", "Team", "Address" }, new[] { 0, 175, 110, 44, 48, 70, 50, 130 });
        _rlPlayerTree.ItemSelected += () => { var it = _rlPlayerTree.GetSelected(); if (it != null) { _rlSelSteam = ulong.Parse(it.GetMetadata(0).AsString()); RelayAfterSelect(); } };
        _rlPlayerTree.ItemActivated += () => RelayGoToPlayer(_rlSelSteam);
        pv.AddChild(_rlPlayerTree);
        var pa = new HFlowContainer(); pa.AddThemeConstantOverride("h_separation", 4); pa.AddThemeConstantOverride("v_separation", 4);
        RlBtn(pa, "Go to", "Fly the camera to the player", () => RelayGoToPlayer(_rlSelSteam));
        RlBtn(pa, "Follow", "Third-person camera on the player", () => { RelaySetCam(1); _rlCamOpt.Select(1); });
        RlBtn(pa, "Kick…", "Kick the player (with a reason)", () => RelayPlayerForm("kick"));
        RlBtn(pa, "Ban…", "Ban the player (reason, duration)", () => RelayPlayerForm("ban"));
        RlBtn(pa, "Mute…", "Mute the player's chat", () => RelayPlayerForm("mute"));
        RlBtn(pa, "Unmute", "Let the player chat again", () => RelayPlayerCmd("Unmute", "unmute"));
        RlBtn(pa, "Set health…", "Set the player's health", () => RelayPlayerForm("health"));
        RlBtn(pa, "Revive", "Stand a wounded player back up", () => RelayPlayerCmd("Revive", "recoverplayer"));
        RlBtn(pa, "Wound", "Put the player in the wounded state", () => RelayPlayerCmd("Wound", "injureplayer"));
        RlBtn(pa, "Kill", "Kill the player", () => RelayPlayerCmd("Kill", "killplayer"));
        RlBtn(pa, "Give item…", "Give the player an item", () => RelayPlayerForm("give"));
        RlBtn(pa, "Teleport to player…", "Move the selected player to another player", () => RelayPlayerForm("teleport"));
        RlBtn(pa, "Bans…", "Banned players (unban)", RelayShowBans);
        RlBtn(pa, "Copy SteamID", "", () => { if (_rlSelSteam != 0) DisplayServer.ClipboardSet(_rlSelSteam.ToString(RlInv)); });
        pv.AddChild(pa);

        // --- Console
        var cv = new VBoxContainer { Name = "Console" }; _rlTabs.AddChild(cv);
        _rlConsoleBox = RlLogBox(); cv.AddChild(_rlConsoleBox);
        var ci = new HBoxContainer();
        _rlConsoleIn = new LineEdit { PlaceholderText = "server command (Up / Down: history) — commands that change the server ask first", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rlConsoleIn.TextSubmitted += _ => RelayConsoleSend();
        _rlConsoleIn.GuiInput += ev =>
        {
            if (ev is not InputEventKey k || !k.Pressed || _rlHistory.Count == 0) return;
            if (k.Keycode == Key.Up) { _rlHistIx = _rlHistIx < 0 ? _rlHistory.Count - 1 : Math.Max(0, _rlHistIx - 1); _rlConsoleIn.Text = _rlHistory[_rlHistIx]; _rlConsoleIn.CaretColumn = _rlConsoleIn.Text.Length; _rlConsoleIn.AcceptEvent(); }
            else if (k.Keycode == Key.Down) { if (_rlHistIx >= 0) _rlHistIx++; if (_rlHistIx >= _rlHistory.Count || _rlHistIx < 0) { _rlHistIx = -1; _rlConsoleIn.Text = ""; } else _rlConsoleIn.Text = _rlHistory[_rlHistIx]; _rlConsoleIn.CaretColumn = _rlConsoleIn.Text.Length; _rlConsoleIn.AcceptEvent(); }
        };
        ci.AddChild(_rlConsoleIn);
        RlBtn(ci, "Send", "", RelayConsoleSend);
        RlBtn(ci, "Clear", "", () => { _rlConsole.Clear(); _rlConsoleBox.Clear(); _rlConsoleShown = 0; });
        cv.AddChild(ci);

        // --- Chat
        var hv = new VBoxContainer { Name = "Chat" }; _rlTabs.AddChild(hv);
        _rlChatBox = RlLogBox(); hv.AddChild(_rlChatBox);
        var hi = new HBoxContainer();
        _rlChatIn = new LineEdit { PlaceholderText = "say to everyone (as SERVER)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rlChatIn.TextSubmitted += _ => RelaySay();
        hi.AddChild(_rlChatIn);
        RlBtn(hi, "Say", "global.say", RelaySay);
        hv.AddChild(hi);

        // --- Server
        var sv = new VBoxContainer { Name = "Server" }; _rlTabs.AddChild(sv);
        var sf = new HBoxContainer();
        _rlConvarFilter = new LineEdit { PlaceholderText = "search settings (e.g. server., decay, env.time)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rlConvarFilter.TextChanged += _ => _rlConvarShown = -1; sf.AddChild(_rlConvarFilter);
        RlBtn(sf, "Refresh", "Read every server setting again (find .)", () => _ = RelayLoadConvars());
        sv.AddChild(sf);
        _rlConvarTree = RlTree(new[] { "Setting", "Value", "What it does" }, new[] { 320, 150, 0 });
        _rlConvarTree.ItemActivated += () => { var it = _rlConvarTree.GetSelected(); if (it != null) RelayConvarForm(it.GetText(0), it.GetText(1)); };
        sv.AddChild(_rlConvarTree);
        var sa = new HFlowContainer(); sa.AddThemeConstantOverride("h_separation", 4);
        RlBtn(sa, "Change…", "Change the selected setting (or double-click it)", () => { var it = _rlConvarTree.GetSelected(); if (it != null) RelayConvarForm(it.GetText(0), it.GetText(1)); });
        RlBtn(sa, "Save the world", "server.save", () => RelayAdmin("Save the world now", "server.save"));
        RlBtn(sa, "Keep settings after a restart", "server.writecfg — writes the changed settings to the server's cfg", () => RelayAdmin("Write the server settings to its config file (they survive a restart)", "server.writecfg"));
        RlBtn(sa, "Set time of day…", "env.time", () => RelayForm("Time of day", new[] { ("Hour (0–24)", "12") }, v => { if (float.TryParse(v[0], NumberStyles.Float, RlInv, out var h)) RelayAdminNow($"Set the time of day to {h:0.##}", "env.time " + h.ToString("0.##", RlInv)); }, "Set"));
        RlBtn(sa, "Restart the relay", "relay.restart", () => RelayAdmin("Restart the server's relay", "relay.restart"));
        sv.AddChild(sa);

        // --- Events
        var ev = new VBoxContainer { Name = "Events" }; _rlTabs.AddChild(ev);
        var ef = new HBoxContainer();
        ef.AddChild(new Label { Text = "Show" });
        _rlEventFilter = new OptionButton(); foreach (var f in new[] { "Everything", "Players (join / leave / deaths)", "Deaths and explosions", "Admin, security and errors", "Relay" }) _rlEventFilter.AddItem(f);
        _rlEventFilter.ItemSelected += _ => _rlEventShown = -1; ef.AddChild(_rlEventFilter);
        ef.AddChild(new Label { Text = "  double-click: fly there", Modulate = new Color(1, 1, 1, 0.55f) });
        ev.AddChild(ef);
        _rlEventTree = RlTree(new[] { "Time", "Kind", "Event" }, new[] { 84, 80, 0 });
        _rlEventTree.ItemActivated += () => { var it = _rlEventTree.GetSelected(); if (it == null) return; int i = it.GetMetadata(0).AsInt32(); if (i >= 0 && i < _rlEvents.Count && _rlEvents[i].HasPos) FocusEntity(DG(_rlEvents[i].Pos), 25f); };
        ev.AddChild(_rlEventTree);

        // --- Entities
        var env = new VBoxContainer { Name = "Entities" }; _rlTabs.AddChild(env);
        var enf = new HBoxContainer();
        _rlEntFilter = new LineEdit { PlaceholderText = "search prefab name, entity id or owner SteamID (empty: nearest to the camera)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rlEntFilter.TextSubmitted += _ => RelayFillEntities(); enf.AddChild(_rlEntFilter);
        RlBtn(enf, "Search", "", RelayFillEntities);
        env.AddChild(enf);
        var esp = new HSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _rlEntTree = RlTree(new[] { "Entity", "Id", "Owner", "Dist" }, new[] { 0, 70, 110, 56 });
        _rlEntTree.CustomMinimumSize = new Vector2(480, 0);
        _rlEntTree.ItemSelected += () => { var it = _rlEntTree.GetSelected(); if (it != null) { _rlSelEnt = ulong.Parse(it.GetMetadata(0).AsString()); RelayShowEntity(); } };
        _rlEntTree.ItemActivated += () => RelayGoToEntity(_rlSelEnt);
        esp.AddChild(_rlEntTree);
        var einsp = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rlEntInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        einsp.AddChild(_rlEntInfo);
        _rlEntFields = RlTree(new[] { "Field", "Value" }, new[] { 0, 170 });
        einsp.AddChild(_rlEntFields);
        esp.AddChild(einsp);
        env.AddChild(esp);
        var ea = new HFlowContainer(); ea.AddThemeConstantOverride("h_separation", 4);
        RlBtn(ea, "Go to", "", () => RelayGoToEntity(_rlSelEnt));
        RlBtn(ea, "Who owns it", "entid who", () => RelayEntCmd("who", false));
        RlBtn(ea, "Authorised", "entid auth — who is authorised (cupboards, locks, turrets)", () => RelayEntCmd("auth", false));
        RlBtn(ea, "Lock", "", () => RelayEntCmd("lock", true));
        RlBtn(ea, "Unlock", "", () => RelayEntCmd("unlock", true));
        RlBtn(ea, "Open", "", () => RelayEntCmd("open", true));
        RlBtn(ea, "Close", "", () => RelayEntCmd("close", true));
        RlBtn(ea, "Repair", "", () => RelayEntCmd("repair", true));
        RlBtn(ea, "Upgrade", "one building grade up", () => RelayEntCmd("upgrade", true));
        RlBtn(ea, "Downgrade", "one building grade down", () => RelayEntCmd("downgrade", true));
        RlBtn(ea, "Remove", "entid kill — removes the entity from the server", () => RelayEntCmd("kill", true));
        env.AddChild(ea);

        // --- Log
        var lgv = new VBoxContainer { Name = "Admin log" }; _rlTabs.AddChild(lgv);
        lgv.AddChild(new Label { Text = "Everything this window changed on the server (also written to relay_admin.log in the Rust Build data folder).", Modulate = new Color(1, 1, 1, 0.65f) });
        _rlLogTree = RlTree(new[] { "Time", "Action", "Command", "Result" }, new[] { 84, 0, 220, 220 });
        lgv.AddChild(_rlLogTree);
    }

    // ------------------------------------------------------------------ refresh
    void RelayUiTick(double now)
    {
        if (_rlWin == null || !_rlWin.Visible || now < _rlUiNext) return;
        _rlUiNext = now + 0.5;
        string tab = _rlTabs.GetTabTitle(_rlTabs.CurrentTab);
        switch (tab)
        {
            case "Overview": RelayFillOverview(); break;
            case "Players": RelayFillPlayers(); break;
            case "Console": RelayAppend(_rlConsoleBox, _rlConsole, ref _rlConsoleShown); break;
            case "Chat": RelayAppend(_rlChatBox, _rlChat, ref _rlChatShown); break;
            case "Server": if (_rlConvarShown != _rlConvarVer) RelayFillConvars(); break;
            case "Events": if (_rlEventShown != _rlEventVer) RelayFillEvents(); break;
            case "Admin log": if (_rlLogShown != _rlLogVer) RelayFillLog(); break;
        }
    }

    static void RelayAppend(RichTextLabel box, List<string> lines, ref int shown)
    {
        if (shown > lines.Count) { box.Clear(); shown = 0; }
        for (; shown < lines.Count; shown++) box.AddText(lines[shown] + "\n");
        if (box.GetLineCount() > 4000) { box.Clear(); foreach (var l in lines.Skip(Math.Max(0, lines.Count - 2000))) box.AddText(l + "\n"); shown = lines.Count; }
    }

    long _rlLastPk, _rlLastBytes; double _rlLastRateAt; float _rlPkRate, _rlKbRate;
    void RelayFillOverview()
    {
        var sb = new System.Text.StringBuilder();
        double now = Time.GetTicksMsec() / 1000.0;
        var rc = _rlRcon; var rv = _rlRecv; var lv = _rlLive;
        sb.Append("RCON: ");
        if (rc == null) sb.Append("not used");
        else sb.Append(rc.State switch { RelayRcon.St.Online => $"connected to {rc.Host}:{rc.Port} for {(DateTime.Now - rc.OnlineSince):hh\\:mm\\:ss} ({rc.Sent} commands)", RelayRcon.St.Connecting => "connecting…", RelayRcon.St.Failed => "NOT CONNECTED — " + rc.LastError + (rc.AuthRefused ? "" : " (retrying)"), _ => "off" });
        sb.Append('\n').Append("Relay: ");
        if (rv == null) sb.Append("not used");
        else
        {
            if (now - _rlLastRateAt >= 1) { double dt = _rlLastRateAt > 0 ? now - _rlLastRateAt : 1; _rlPkRate = (float)((rv.Packets - _rlLastPk) / dt); _rlKbRate = (float)((rv.Bytes - _rlLastBytes) / dt / 1024); _rlLastPk = rv.Packets; _rlLastBytes = rv.Bytes; _rlLastRateAt = now; }
            sb.Append(!rv.Listening ? "receiver stopped — " + rv.ListenError : rv.WsOpen ? $"live stream from {rv.Peer}{(rv.Hostname.Length > 0 ? $" ({rv.Hostname})" : "")}: {_rlPkRate:0} packets/s, {_rlKbRate:0.0} KB/s" : $"waiting for the server on port {rv.Port} (it connects when its relay starts: relay.restart)");
            sb.Append($"\n  {(rv.HasKey ? "key exchanged — console / chat decrypted" : "no key exchange yet")}{(rv.Encrypted ? ", all packets encrypted" : "")} · {rv.Packets:N0} packets · {rv.Uploads} uploads · {rv.AuthFails} refused (wrong token){(rv.DecryptFails > 0 ? $" · {rv.DecryptFails} could not be decrypted" : "")}{(rv.WipeId.Length > 0 ? $" · wipe {rv.WipeId}" : "")}");
        }
        if (lv != null) sb.Append($"\nLive world: {lv.D.Ents.Count(e => e.Open):N0} entities{(lv.BaseCount > 0 ? $" ({lv.BaseCount:N0} from the save snapshot, {lv.D.Ents.Count(e => e.Snaps > 0):N0} seen live)" : "")}, {lv.D.Players.Count(p => !p.Npc && p.Ent.Open && !RelayLive.IsRelayBot(p))} players ({lv.D.Players.Count(p => !p.Npc && p.Ent.Open && p.Sleeping(lv.NowMs))} sleeping), {lv.D.Players.Count(p => p.Npc && p.Ent.Open)} NPCs{(lv.Queue.Count > 1000 ? $" · catching up ({lv.Queue.Count:N0} updates queued)" : "")}{(lv.BadPackets > 0 ? $" · {lv.BadPackets} unreadable ({lv.FirstError})" : "")}");
        if (_rlInfo.Count > 0)
        {
            string I(string k) => _rlInfo.TryGetValue(k, out var v) ? v : "?";
            sb.Append($"\n\nServer: {I("Hostname")}\n  {I("Players")} / {I("MaxPlayers")} players, {I("Queued")} queued, {I("Joining")} joining · {I("Framerate")} fps · {I("EntityCount")} entities · map {I("Map")} · up {TimeSpan.FromSeconds(double.TryParse(I("Uptime"), NumberStyles.Float, RlInv, out var up) ? up : 0):d\\.hh\\:mm} · game time {I("GameTime")}");
        }
        _rlOverview.Text = sb.ToString();
        _rlMapLbl.Text = (_rlMapPath.Length > 0 ? $"Server map: {System.IO.Path.GetFileName(_rlMapPath)}{(string.Equals(MapFile, _rlMapPath, StringComparison.OrdinalIgnoreCase) ? " (open)" : "")}" : "The server's map has not arrived yet (it is sent when the server's relay starts).")
            + (string.IsNullOrEmpty(MapFile) ? "" : $"\nOpen in the editor: {System.IO.Path.GetFileName(MapFile)}") + (_rlSavPath.Length > 0 ? "\nWorld save snapshot received." : "");
        _rlOpenMapBtn.Disabled = _rlMapPath.Length == 0 || _rlMapLoading;
        _rlSavBtn.Disabled = _rlSavPath.Length == 0;
    }

    // players: RCON's playerlist (online: ping, address…) merged with the relay's players (also sleepers)
    sealed class RlRow { public ulong Steam; public string Name = "", State = "", Addr = ""; public float Hp = -1; public int Ping = -1, Online = -1; public ulong Team; public DemPlayer P; }
    List<RlRow> RelayRows()
    {
        var rows = new Dictionary<ulong, RlRow>();
        var lv = _rlLive;
        if (lv != null)
            foreach (var p in lv.D.Players)
            {
                if ((p.Npc && !_rlShowBots) || !p.Ent.Open || RelayLive.IsRelayBot(p) || p.SteamId == 0) continue;
                int t = lv.NowMs;
                rows[p.SteamId] = new RlRow { Steam = p.SteamId, Name = p.Name, P = p, Hp = p.Health.Count > 0 ? p.Health.V[^1] : -1, Team = p.Team.At(t, 0), State = p.IsDead(t) ? "dead" : p.Wounded(t) ? "wounded" : p.Sleeping(t) ? "sleeping" : "in the world" };
            }
        foreach (var rp in _rlPlayers.Values)
        {
            if (!rows.TryGetValue(rp.Steam, out var r)) rows[rp.Steam] = r = new RlRow { Steam = rp.Steam, Name = rp.Name, State = "online" };
            r.Name = rp.Name.Length > 0 ? rp.Name : r.Name; r.Ping = rp.Ping; r.Online = rp.Connected; r.Addr = rp.Address; if (rp.Health >= 0) r.Hp = rp.Health; r.Team = rp.Team != 0 ? rp.Team : r.Team;
            if (r.State is "in the world" or "sleeping") r.State = "online";
        }
        return rows.Values.OrderBy(r => r.State == "sleeping" ? 1 : 0).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    void RelayFillPlayers()
    {
        var rows = RelayRows();
        string f = _rlPlayerFilter.Text.Trim();
        if (f.Length > 0) rows = rows.Where(r => r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Steam.ToString(RlInv).Contains(f)).ToList();
        var root = _rlPlayerTree.GetRoot();
        var items = new List<TreeItem>(); for (var it = root.GetFirstChild(); it != null; it = it.GetNext()) items.Add(it);
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var it = i < items.Count ? items[i] : _rlPlayerTree.CreateItem(root);
            it.SetText(0, r.Name); it.SetText(1, r.Steam.ToString(RlInv)); it.SetMetadata(0, r.Steam.ToString(RlInv));
            it.SetText(2, r.State); it.SetText(3, r.Hp >= 0 ? Mathf.CeilToInt(r.Hp).ToString(RlInv) : ""); it.SetText(4, r.Ping >= 0 ? r.Ping.ToString(RlInv) : "");
            it.SetText(5, r.Online >= 0 ? TimeSpan.FromSeconds(r.Online).ToString(r.Online >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : ""); it.SetText(6, r.Team != 0 ? r.Team.ToString(RlInv) : ""); it.SetText(7, r.Addr);
            var col = r.State is "online" or "in the world" ? new Color(0.9f, 0.95f, 1f) : r.State == "sleeping" ? new Color(0.6f, 0.62f, 0.68f) : new Color(1f, 0.6f, 0.5f);
            for (int c = 0; c < 8; c++) it.SetCustomColor(c, col);
            if (r.Steam == _rlSelSteam && !it.IsSelected(0)) it.Select(0);
        }
        for (int i = rows.Count; i < items.Count; i++) items[i].Free();
        RelayAfterSelect();
    }

    void RelayAfterSelect()
    {
        var r = RelayRows().FirstOrDefault(x => x.Steam == _rlSelSteam);
        _rlSelInfo.Text = r == null ? "  (no player selected)" : $"  {r.Name} · {r.State}{(r.P != null && r.P.Ent.Xf.Count > 0 ? $" · at {RelayGrid(_rlLive.WorldPos(r.P.Ent))}" : "")}";
        if (_rlViewOwned && _dem != null && r?.P != null && _dem.Watch != r.P.Ix) { _dem.Watch = r.P.Ix; if (_dem.Cam != DemCamFree) DemCamBlendStart(); }
    }

    // map grid label like the game's map (A0 top-left, 146.3 m cells)
    string RelayGrid(NV u)
    {
        int size = _heightSize > 0 ? _heightSize : 4000;
        float cell = 146.3f; int cells = Mathf.Max(1, Mathf.FloorToInt(size / cell));
        float x = u.X + size / 2f, z = size / 2f - u.Z;
        int cx = Mathf.Clamp(Mathf.FloorToInt(x / (size / (float)cells)), 0, cells - 1), cz = Mathf.Clamp(Mathf.FloorToInt(z / (size / (float)cells)), 0, cells - 1);
        string col = cx < 26 ? ((char)('A' + cx)).ToString() : $"{(char)('A' + cx / 26 - 1)}{(char)('A' + cx % 26)}";
        return $"{col}{cz} ({u.X:0}, {u.Z:0})";
    }

    void RelayGoToPlayer(ulong steam)
    {
        var lv = _rlLive;
        if (lv != null && lv.D.BySteam.TryGetValue(steam, out var p) && p.Ent.Xf.Count > 0) { FocusEntity(DG(lv.WorldPos(p.Ent)) + Vector3.Up, 12f); return; }
        if (_rlPlayers.TryGetValue(steam, out var rp) && rp.Pos != default) { FocusEntity(DG(rp.Pos) + Vector3.Up, 12f); return; }
        Notify("That player's position is not known yet.", LogWarn);
    }

    void RelaySetCam(int mode)
    {
        if (!_rlViewOwned || _dem == null) { if (mode != 0) Notify("The live view needs the server's map open and the relay connected.", LogWarn); return; }
        if (mode != 0)
        {
            if (_rlLive == null || !_rlLive.D.BySteam.TryGetValue(_rlSelSteam, out var p)) { Notify("Select a player in the Players tab first.", LogWarn); _rlCamOpt?.Select(0); return; }
            _dem.Watch = p.Ix;
        }
        DemSetCam(mode == 0 ? DemCamFree : mode == 1 ? DemCamFollow : DemCamFirst);
    }

    // ------------------------------------------------------------------ player actions
    string RelaySelName() => RelayRows().FirstOrDefault(r => r.Steam == _rlSelSteam)?.Name ?? _rlSelSteam.ToString(RlInv);
    bool RelayNeedPlayer() { if (_rlSelSteam != 0) return true; Notify("Select a player first.", LogWarn); return false; }

    void RelayPlayerCmd(string what, string cmd)
    {
        if (!RelayNeedPlayer()) return;
        RelayAdmin($"{what} {RelaySelName()} ({_rlSelSteam})", $"{cmd} {_rlSelSteam}", _ => _rlNextPoll = 0);
    }

    void RelayPlayerForm(string kind)
    {
        if (!RelayNeedPlayer()) return;
        string name = RelaySelName(), id = _rlSelSteam.ToString(RlInv);
        switch (kind)
        {
            case "kick":
                RelayForm($"Kick {name}", new[] { ("Reason", "Kicked by an admin"), ("Silent (no chat message)", "no|yes") }, v =>
                    RelayAdminNow($"Kick {name} ({id}): {v[0]}", $"{(v[1] == "yes" ? "skick" : "kick")} {id} {RelayRcon.Q(v[0])}", _ => _rlNextPoll = 0), "Kick");
                break;
            case "ban":
                RelayForm($"Ban {name}", new[] { ("Reason", "Banned by an admin"), ("How long", "permanent|1 hour|1 day|1 week|30 days") }, v =>
                {
                    string dur = v[1] switch { "1 hour" => " 1h", "1 day" => " 1d", "1 week" => " 1w", "30 days" => " 30d", _ => "" };
                    RelayAdminNow($"Ban {name} ({id}) {v[1]}: {v[0]}", $"banid {id} {RelayRcon.Q(name)} {RelayRcon.Q(v[0])}{dur}", _ => _rlNextPoll = 0);
                }, "Ban");
                break;
            case "mute":
                RelayForm($"Mute {name}", new[] { ("How long", "permanent|10 minutes|1 hour|1 day") }, v =>
                {
                    string dur = v[0] switch { "10 minutes" => " 10m", "1 hour" => " 1h", "1 day" => " 1d", _ => "" };
                    RelayAdminNow($"Mute {name} ({id}) {v[0]}", $"mute {id}{dur}", null);
                }, "Mute");
                break;
            case "health":
                RelayForm($"Set health of {name}", new[] { ("Health (1–100)", "100") }, v =>
                {
                    if (!float.TryParse(v[0], NumberStyles.Float, RlInv, out var h) || h < 0 || h > 1000) { Notify("Enter a number.", LogWarn); return; }
                    RelayAdminNow($"Set the health of {name} ({id}) to {h:0}", $"debug.sethealth {h.ToString("0.#", RlInv)} {id}", _ => _rlNextPoll = 0);
                }, "Set");
                break;
            case "give":
                var items = RustBuild.Save.SaveItemTable.All.Select(i => i.Short).OrderBy(s => s).ToArray();
                RelayForm($"Give {name} an item", new[] { ("Item (short name)", "item:" + string.Join("|", items)), ("Amount", "1") }, v =>
                {
                    if (!int.TryParse(v[1], out var n) || n < 1 || n > 1_000_000) { Notify("Enter an amount.", LogWarn); return; }
                    string item = v[0].Trim();
                    if (item.Length == 0 || item.Any(c => char.IsWhiteSpace(c) || c == '"')) { Notify("Enter an item short name (e.g. wood, rifle.ak).", LogWarn); return; }
                    RelayAdminNow($"Give {name} ({id}) {n} × {item}", $"inventory.giveto {id} {item} {n}", null);
                }, "Give");
                break;
            case "teleport":
                var others = RelayRows().Where(r => r.Steam != _rlSelSteam && r.State != "dead").ToList();
                if (others.Count == 0) { Notify("No other player to teleport to.", LogWarn); return; }
                RelayForm($"Teleport {name} to another player", new[] { ("To", string.Join("|", others.Select(o => $"{o.Name} [{o.Steam}]"))) }, v =>
                {
                    var m = System.Text.RegularExpressions.Regex.Match(v[0], @"\[(\d+)\]$");
                    if (!m.Success) return;
                    RelayAdminNow($"Teleport {name} ({id}) to {v[0]}", $"teleport {id} {m.Groups[1].Value}", null);
                }, "Teleport");
                break;
        }
    }

    void RelayShowBans()
    {
        if (_rlRcon?.Online != true) { Notify("RCON is not connected.", LogWarn); return; }
        RelayAdmin("List bans", "bans", res =>
        {
            var d = new AcceptDialog { Title = "Banned players", OkButtonText = "Close" };
            var vb = new VBoxContainer { CustomMinimumSize = new Vector2(620, 360) };
            var t = RlTree(new[] { "Name", "SteamID", "Reason", "Until" }, new[] { 0, 150, 200, 120 });
            vb.AddChild(t);
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(res);
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    var it = t.CreateItem(t.GetRoot());
                    string sid = JStr(e, "steamid");
                    long exp = (long)JNum(e, "expiry", -1);
                    it.SetText(0, JStr(e, "username")); it.SetText(1, sid); it.SetText(2, JStr(e, "notes")); it.SetText(3, exp > 0 ? DateTimeOffset.FromUnixTimeSeconds(exp).LocalDateTime.ToString("yyyy-MM-dd HH:mm", RlInv) : "permanent");
                    it.SetMetadata(0, sid);
                }
            }
            catch { vb.AddChild(new Label { Text = res, AutowrapMode = TextServer.AutowrapMode.WordSmart }); }
            var un = new Button { Text = "Unban the selected player" };
            un.Pressed += () => { var it = t.GetSelected(); if (it == null) return; string sid = it.GetMetadata(0).AsString(); if (!ulong.TryParse(sid, out _)) return; d.Hide(); RelayAdmin($"Unban {it.GetText(0)} ({sid})", $"unban {sid}"); };
            vb.AddChild(un);
            d.AddChild(vb);
            AddChild(d);
            d.Confirmed += () => d.QueueFree(); d.Canceled += () => d.QueueFree();
            d.PopupCentered(new Vector2I(660, 440));
        }, changes: false);
    }

    // small input dialog: fields (label, default). A default "a|b|c" is a choice; "item:a|b|…" an editable list with suggestions.
    void RelayForm(string title, (string label, string def)[] fields, Action<string[]> ok, string okText)
    {
        var d = new ConfirmationDialog { Title = title, OkButtonText = okText };
        var g = new GridContainer { Columns = 2, CustomMinimumSize = new Vector2(440, 0) }; g.AddThemeConstantOverride("h_separation", 10);
        var getters = new List<Func<string>>();
        foreach (var (label, def) in fields)
        {
            g.AddChild(new Label { Text = label });
            if (def.StartsWith("item:"))
            {
                var opts = def[5..].Split('|');
                var vb = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                var le = new LineEdit { PlaceholderText = "type to search, e.g. wood, rifle.ak", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                var list = new ItemList { CustomMinimumSize = new Vector2(0, 160) };
                void Fill() { list.Clear(); foreach (var o in opts.Where(o => o.Contains(le.Text.Trim(), StringComparison.OrdinalIgnoreCase)).Take(300)) list.AddItem(o); }
                le.TextChanged += _ => Fill(); list.ItemSelected += ix => le.Text = list.GetItemText((int)ix);
                Fill();
                vb.AddChild(le); vb.AddChild(list); g.AddChild(vb);
                getters.Add(() => le.Text);
            }
            else if (def.Contains('|'))
            {
                var ob = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                foreach (var o in def.Split('|')) ob.AddItem(o);
                g.AddChild(ob); getters.Add(() => ob.GetItemText(ob.Selected));
            }
            else { var le = new LineEdit { Text = def, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SelectAllOnFocus = true }; g.AddChild(le); getters.Add(() => le.Text); }
        }
        var vbox = new VBoxContainer(); vbox.AddChild(g);
        vbox.AddChild(new Label { Text = $"Server: {_rlProf?.RconHost}:{_rlProf?.RconPort} — the change is written to the admin log.", Modulate = new Color(1, 1, 1, 0.6f) });
        d.AddChild(vbox);
        d.Confirmed += () => { ok(getters.Select(x => x()).ToArray()); d.QueueFree(); };
        d.Canceled += () => d.QueueFree();
        AddChild(d);
        d.PopupCentered(new Vector2I(500, 0));
    }

    // RelayAdmin overload for forms: the form itself was the confirmation
    void RelayAdminNow(string what, string cmd, Action<string> done = null)
    {
        if (_rlRcon?.Online != true) { Notify("RCON is not connected — server commands are not available.", LogWarn); return; }
        _ = RelayRun(what, cmd, done, true);
    }

    void RelayConsoleSend()
    {
        string cmd = _rlConsoleIn.Text.Trim();
        if (cmd.Length == 0) return;
        if (_rlHistory.Count == 0 || _rlHistory[^1] != cmd) _rlHistory.Add(cmd);
        if (_rlHistory.Count > 200) _rlHistory.RemoveAt(0);
        _rlHistIx = -1; _rlConsoleIn.Text = "";
        bool ro = RelayIsReadOnly(cmd);
        if (ro) { RelayConsole("> " + RelayMask(cmd)); RelayAdmin(cmd, cmd, r => RelayConsole(RelayMask(r)), changes: false); }
        else RelayAdmin("Console command", cmd);
    }

    void RelaySay()
    {
        string s = _rlChatIn.Text.Trim();
        if (s.Length == 0) return;
        _rlChatIn.Text = "";
        RelayAdmin($"Say to everyone: {s}", "global.say " + RelayRcon.Plain(s));   // say prints the whole line as written: no quotes
    }

    // ------------------------------------------------------------------ server settings
    void RelayFillConvars()
    {
        _rlConvarShown = _rlConvarVer;
        var root = _rlConvarTree.GetRoot();
        foreach (var c in root.GetChildren()) c.Free();
        string f = _rlConvarFilter.Text.Trim();
        int n = 0;
        foreach (var c in _rlConvars)
        {
            if (f.Length > 0 && !c.Name.Contains(f, StringComparison.OrdinalIgnoreCase) && !c.Help.Contains(f, StringComparison.OrdinalIgnoreCase)) continue;
            var it = _rlConvarTree.CreateItem(root);
            it.SetText(0, c.Name); it.SetText(1, c.Value); it.SetText(2, c.Help); it.SetTooltipText(2, c.Help);
            if (++n >= 1500) break;
        }
        if (_rlConvars.Count == 0) { var it = _rlConvarTree.CreateItem(root); it.SetText(0, _rlRcon?.Online == true ? "(reading the server's settings…)" : "(needs RCON)"); }
    }

    void RelayConvarForm(string name, string value)
    {
        if (string.IsNullOrEmpty(name) || name.StartsWith("(")) return;
        var cv = _rlConvars.FirstOrDefault(c => c.Name == name);
        RelayForm($"Change {name}", new[] { ("New value", value.Trim('"')) }, v =>
            RelayAdminNow($"Set {name} from {value} to {v[0]}", $"{name} {RelayRcon.Q(v[0])}", r => { if (cv != null) { var m = System.Text.RegularExpressions.Regex.Match(r ?? "", @"^\S+:\s*(.*)$"); cv.Value = m.Success ? m.Groups[1].Value.Trim().Trim('"') : v[0]; _rlConvarVer++; } }), "Set");
    }

    // ------------------------------------------------------------------ events / log
    void RelayFillEvents()
    {
        _rlEventShown = _rlEventVer;
        var root = _rlEventTree.GetRoot();
        foreach (var c in root.GetChildren()) c.Free();
        int f = _rlEventFilter.Selected;
        int n = 0;
        for (int i = _rlEvents.Count - 1; i >= 0 && n < 800; i--)
        {
            var e = _rlEvents[i];
            bool show = f switch
            {
                1 => e.Kind is "player" or "join" or "leave" or "death" or "respawn" or "wounded",
                2 => e.Kind is "death" or "explosion" or "wounded",
                3 => e.Kind is "admin" or "security" or "error" or "warning",
                4 => e.Kind is "relay" or "map",
                _ => true,
            };
            if (!show) continue;
            var it = _rlEventTree.CreateItem(root);
            it.SetText(0, e.At.ToString("HH:mm:ss", RlInv)); it.SetText(1, e.Kind); it.SetText(2, RelayMask(e.Text) + (e.HasPos ? $"  — {RelayGrid(e.Pos)}" : "")); it.SetMetadata(0, i);
            var col = e.Kind switch { "death" => new Color(1f, 0.5f, 0.45f), "explosion" => new Color(1f, 0.75f, 0.4f), "security" or "error" => new Color(1f, 0.4f, 0.4f), "warning" => new Color(1f, 0.85f, 0.4f), "join" or "player" => new Color(0.6f, 0.9f, 0.6f), _ => new Color(0.85f, 0.88f, 0.95f) };
            it.SetCustomColor(1, col); it.SetCustomColor(2, col);
            n++;
        }
    }
    void RelayFillLog()
    {
        _rlLogShown = _rlLogVer;
        var root = _rlLogTree.GetRoot();
        foreach (var c in root.GetChildren()) c.Free();
        for (int i = _rlLog.Count - 1; i >= 0 && i >= _rlLog.Count - 800; i--)
        {
            var e = _rlLog[i];
            var it = _rlLogTree.CreateItem(root);
            it.SetText(0, e.At.ToString("HH:mm:ss", RlInv)); it.SetText(1, e.What); it.SetText(2, e.Cmd); it.SetText(3, e.Result);
            it.SetTooltipText(1, e.What); it.SetTooltipText(3, e.Result);
            if (!e.Ok) for (int c = 0; c < 4; c++) it.SetCustomColor(c, new Color(1f, 0.6f, 0.5f));
        }
    }

    // ------------------------------------------------------------------ entities
    void RelayFillEntities()
    {
        var root = _rlEntTree.GetRoot();
        foreach (var c in root.GetChildren()) c.Free();
        var lv = _rlLive;
        if (lv == null) return;
        string f = _rlEntFilter.Text.Trim();
        var cam = _cam != null ? DU(_cam.GlobalPosition) : default;
        ulong.TryParse(f, out var fid);
        var list = lv.D.Ents.Where(e => e.Open && e.Xf.Count > 0 && (f.Length == 0 || e.Uid == fid || e.Owner == fid || e.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || (e.Player?.Name.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)))
            .Select(e => (e, d: NV.Distance(lv.WorldPos(e), cam))).OrderBy(x => x.d).Take(400);
        foreach (var (e, d) in list)
        {
            var it = _rlEntTree.CreateItem(root);
            it.SetText(0, e.Player != null ? $"{e.Player.Name} (player)" : DemoFile.Pretty(e.Name.Length > 0 ? e.Name : $"prefab {e.Prefab}"));
            it.SetText(1, e.Uid.ToString(RlInv)); it.SetText(2, e.Owner != 0 ? RelayOwnerName(e.Owner) : ""); it.SetText(3, $"{d:0} m");
            it.SetMetadata(0, e.Uid.ToString(RlInv));
        }
    }
    string RelayOwnerName(ulong id) => _rlLive != null && _rlLive.D.BySteam.TryGetValue(id, out var p) ? $"{p.Name}" : id.ToString(RlInv);

    void RelayShowEntity()
    {
        var root = _rlEntFields.GetRoot();
        foreach (var c in root.GetChildren()) c.Free();
        var lv = _rlLive;
        if (lv == null || !lv.D.ByUid.TryGetValue(_rlSelEnt, out var e)) { _rlEntInfo.Text = ""; return; }
        var pos = lv.WorldPos(e);
        lv.Flags.TryGetValue(e.Uid, out var fl);
        _rlEntInfo.Text = $"{(e.Path.Length > 0 ? e.Path : $"prefab {e.Prefab} (not in this game's prefab list)")}\nid {e.Uid} · {e.Kind} · at {RelayGrid(pos)} height {pos.Y:0.0}{(e.Owner != 0 ? $" · owner {RelayOwnerName(e.Owner)} ({e.Owner})" : "")}{(fl != 0 ? $" · flags {fl}" : "")}";
        if (!lv.Raw.TryGetValue(e.Uid, out var raw)) return;
        try
        {
            var msg = RustBuild.Save.PbMessage.Parse(raw, 0, raw.Length, RustBuild.Save.SaveSchema.Entity);
            RelayAddFields(_rlEntFields, root, msg, 0);
        }
        catch (Exception ex) { var it = _rlEntFields.CreateItem(root); it.SetText(0, "could not read: " + ex.Message); }
    }
    void RelayAddFields(Tree t, TreeItem parent, RustBuild.Save.PbMessage m, int depth)
    {
        foreach (var f in m.Fields)
        {
            var it = t.CreateItem(parent);
            it.SetText(0, f.Name);
            if (f.IsMessage && depth < 8) { it.SetText(1, f.Display()); it.Collapsed = depth >= 1; var sub = f.Msg; if (sub != null) RelayAddFields(t, it, sub, depth + 1); }
            else { var s = f.Display(); it.SetText(1, s); it.SetTooltipText(1, s); }
        }
    }
    void RelayGoToEntity(ulong uid)
    {
        if (_rlLive == null || !_rlLive.D.ByUid.TryGetValue(uid, out var e) || e.Xf.Count == 0) return;
        FocusEntity(DG(_rlLive.WorldPos(e)), 15f);
    }
    void RelayEntCmd(string op, bool changes)
    {
        if (_rlSelEnt == 0) { Notify("Select an entity first.", LogWarn); return; }
        string name = _rlLive != null && _rlLive.D.ByUid.TryGetValue(_rlSelEnt, out var e) ? DemoFile.Pretty(e.Name) : "entity";
        if (_rlLive != null && _rlLive.D.ByUid.TryGetValue(_rlSelEnt, out var pe) && pe.Player != null) { Notify("The server does not run entity commands on players — use the Players tab.", LogWarn); return; }
        string what = op switch { "kill" => "Remove", "who" => "Who owns", "auth" => "Who is authorised on", _ => char.ToUpper(op[0]) + op[1..] };
        RelayAdmin($"{what} {name} ({_rlSelEnt})", $"entid {op} {_rlSelEnt}", r => { if (!changes) { RelayConsole($"> entid {op} {_rlSelEnt}"); RelayConsole(r); _rlEntInfo.Text += "\n" + (string.IsNullOrWhiteSpace(r) ? "(no answer)" : r.Trim()); } }, changes);
    }

    FileDialog _rlMapDlg;
    void RelayPickMap()
    {
        if (_rlMapDlg == null)
        {
            _rlMapDlg = new FileDialog { ModeOverridesTitle = false, Title = "Open the server's map", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Filters = new[] { "*.map ; Rust map" } };
            _rlMapDlg.FileSelected += p => AskUnsaved("Open the server's map", () => _ = RelayOpenMap(p));
            AddChild(_rlMapDlg);
        }
        _rlMapDlg.PopupCentered(new Vector2I(900, 600));
    }
}
