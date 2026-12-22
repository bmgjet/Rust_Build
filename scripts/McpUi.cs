using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant UI (Mcp.cs): Preferences ▸ AI Assistant (enable, port, token, read-only, confirmations, ready-to-copy client
// configs) and the activity log window (every request: time, command, arguments, result, duration).
public partial class Main
{
    sealed class McpLogEntry { public DateTime Time; public string Tool, Args, Result; public double Ms; public bool Error; }
    readonly List<McpLogEntry> _mcpLog = new();
    volatile bool _mcpLogDirty;
    PanelContainer _mcpLogWin; ItemList _mcpLogList; TextEdit _mcpLogDetail; Label _mcpLogHead;
    readonly List<Action> _mcpUiRefresh = new();

    void McpLogAdd(string tool, string args, string result, double ms, bool error)
    {
        var e = new McpLogEntry { Time = DateTime.Now, Tool = tool, Args = args?.Length > 4000 ? args.Substring(0, 4000) + "…" : args, Result = result, Ms = ms, Error = error };
        lock (_mcpLog) { _mcpLog.Add(e); if (_mcpLog.Count > 1000) _mcpLog.RemoveRange(0, 200); }
        _mcpLogDirty = true;
        string a = args ?? ""; if (a.Length > 160) a = a.Substring(0, 160) + "…";
        string r = result ?? ""; if (r.Length > 200) r = r.Substring(0, 200) + "…";
        GD.Print($"[mcp] {tool} {a} → {(error ? "ERROR " : "")}{r} ({ms:F0} ms)");
    }

    void McpUiRefresh()
    {
        if (!IsInsideTree()) return;
        foreach (var r in _mcpUiRefresh) try { r(); } catch { }
        _mcpLogDirty = true;
    }

    // ---------------------------------------------------------------- client configs
    string McpUrl => $"http://{McpHostForClients}:{_mcpPort}/mcp";   // this computer's network address when other computers may connect
    static readonly string[] McpClientNames = { "HTTP client (JSON config)", "stdio client (JSON config)", "stdio client (command line)" };
    string McpClientConfig(int which) => which switch
    {
        1 => "{\n  \"mcpServers\": {\n    \"rust-build\": {\n      \"command\": \"npx\",\n      \"args\": [\"-y\", \"mcp-remote\", \"" + McpUrl + "\", " + (_mcpRemote ? "\"--allow-http\", " : "") + "\"--header\", \"Authorization:${RB_AUTH}\"],\n      \"env\": { \"RB_AUTH\": \"Bearer " + _mcpToken + "\" }\n    }\n  }\n}",
        0 => "{\n  \"mcpServers\": {\n    \"rust-build\": {\n      \"type\": \"http\",\n      \"url\": \"" + McpUrl + "\",\n      \"headers\": { \"Authorization\": \"Bearer " + _mcpToken + "\" }\n    }\n  }\n}",
        _ => $"npx -y mcp-remote {McpUrl}{(_mcpRemote ? " --allow-http" : "")} --header \"Authorization:Bearer {_mcpToken}\"",   // mcp-remote refuses plain http to other hosts without --allow-http
    };
    static string McpClientHint(int which) => which switch
    {
        1 => "For clients that start local (stdio) servers from a JSON config file: merge this into it and restart the client. Needs Node.js (npx).",
        0 => "For clients that speak Streamable HTTP: server URL and the Authorization header.",
        _ => "For clients that only start local (stdio) servers: use this command line as the server command. Needs Node.js (npx).",
    };

    // ---------------------------------------------------------------- preferences page
    void McpSettingsPage(TabContainer tabs)
    {
        var p = SettingsPage(tabs, "AI Assistant");
        SHead(p, "AI assistant connection (MCP)");
        SNote(p, "Let an AI assistant build and edit maps in this editor through the Model Context Protocol. By default only this computer (127.0.0.1) can connect, and every request needs the token below.");
        SCheck(p, "Allow AI assistants to connect", () => _mcpEnabled, on => { _mcpEnabled = on; McpApplyEnabled(); }, "Off by default. When on, the editor listens on the port below (this computer only).");
        SSpin(p, "Port", 1024, 65535, 1, "", () => _mcpPort, v => { _mcpPort = (int)v; McpApplyEnabled(); }, "Default 28160.");
        SCheck(p, "Allow other computers to connect", () => _mcpRemote, on => { _mcpRemote = on; _mcpFails.Clear(); McpApplyEnabled(); RefreshSettings(); },
            "Listen on all network connections, so an assistant running on another computer can connect (the token is still required). Windows may ask to allow Rust Build through the firewall.");
        var allow = new LineEdit { Text = _mcpAllowFrom, PlaceholderText = "any address (e.g. 192.168.1.20, 192.168.1.0/24)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        allow.TextChanged += t => { _mcpAllowFrom = t.Trim(); SavePrefs(); };
        SRow(p, "Allowed addresses", allow, "Only these addresses may connect from other computers (comma separated; ranges like 192.168.1.0/24). Empty = any address with the token. 10 wrong tokens from one address block it for 10 minutes.");
        _setRefresh.Add(() => { allow.Editable = _mcpRemote; allow.Modulate = new Color(1, 1, 1, _mcpRemote ? 1f : 0.5f); });
        var rwarn = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(SettingsPageW - 30, 0), Text = "Other computers can connect. The connection is plain HTTP, so the token can be read by anyone on the same network: use it only on a network you trust (home or LAN), limit the allowed addresses, or reach the editor through a VPN / SSH tunnel. Never forward this port on your router." };
        rwarn.AddThemeFontSizeOverride("font_size", 12);
        rwarn.AddThemeColorOverride("font_color", new Color(1f, 0.62f, 0.35f));
        p.AddChild(rwarn);
        void RWarn() => rwarn.Visible = _mcpRemote;
        _setRefresh.Add(RWarn); _mcpUiRefresh.Add(RWarn);
        var st = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(SettingsPageW - 30, 0) };
        st.AddThemeFontSizeOverride("font_size", 12);
        p.AddChild(st);
        void StatusText() { st.Text = "Status: " + _mcpState; st.Modulate = _mcpSrv?.Running == true ? new Color(0.6f, 1f, 0.65f) : _mcpState.StartsWith("Could") ? new Color(1f, 0.6f, 0.5f) : new Color(1, 1, 1, 0.7f); }
        _setRefresh.Add(StatusText); _mcpUiRefresh.Add(StatusText);

        var tokRow = new HBoxContainer();
        var tok = new LineEdit { Editable = false, Secret = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0) };
        var show = new Button { Text = "Show", ToggleMode = true, FocusMode = Control.FocusModeEnum.None };
        show.Toggled += on => { tok.Secret = !on; show.Text = on ? "Hide" : "Show"; };
        var copy = new Button { Text = "Copy", FocusMode = Control.FocusModeEnum.None };
        copy.Pressed += () => { DisplayServer.ClipboardSet(_mcpToken); Notify("Token copied."); };
        var regen = new Button { Text = "New token", FocusMode = Control.FocusModeEnum.None, TooltipText = "Make a new token: connected assistants must be set up again with the new one." };
        regen.Pressed += () => { _mcpToken = McpNewToken(); _mcpSessions.Clear(); SavePrefs(); RefreshSettings(); Notify("New AI assistant token made: update your assistant's settings."); };
        tokRow.AddChild(tok); tokRow.AddChild(show); tokRow.AddChild(copy); tokRow.AddChild(regen);
        SRow(p, "Token", tokRow, "The password an assistant sends with every request.");
        _setRefresh.Add(() => tok.Text = _mcpToken);

        SHead(p, "Safety");
        SCheck(p, "Read-only (look, don't change)", () => _mcpReadOnly, on => { _mcpReadOnly = on; McpUiRefresh(); }, "Assistants can read the map, take pictures and run checks, but every edit is refused.");
        SCheck(p, "Ask before big changes", () => _mcpConfirm, on => _mcpConfirm = on, "New / open / generate a map and deleting more than 100 prefabs wait for you to click Allow here.");
        SCheck(p, "Always allow (never ask)", () => _mcpAlwaysAllow, on => { _mcpAlwaysAllow = on; McpUiRefresh(); }, "Every command runs without asking, including new / open / generate map and deleting many prefabs.");
        var warn = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(SettingsPageW - 30, 0), Text = "Warning: Always allow is on: the assistant can replace the open map, open other maps and delete many prefabs without asking. Unsaved work can be lost. Undo and the activity log still work." };
        warn.AddThemeFontSizeOverride("font_size", 12);
        warn.AddThemeColorOverride("font_color", new Color(1f, 0.62f, 0.35f));
        p.AddChild(warn);
        void Warn() => warn.Visible = _mcpAlwaysAllow;
        _setRefresh.Add(Warn); _mcpUiRefresh.Add(Warn);
        SNote(p, "Every assistant command is one step in Edit ▸ Undo. Co-op viewers can't edit through an assistant either.");

        SHead(p, "Connect an assistant");
        var pick = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (var n in McpClientNames) pick.AddItem(n);
        SRow(p, "Client", pick);
        var hint = SNote(p, "");
        var snip = new TextEdit { Editable = false, CustomMinimumSize = new Vector2(SettingsPageW - 30, 120), WrapMode = TextEdit.LineWrappingMode.Boundary };
        snip.AddThemeFontSizeOverride("font_size", 11);
        p.AddChild(snip);
        void Snip() { int i = Math.Max(0, pick.Selected); snip.Text = McpClientConfig(i); hint.Text = McpClientHint(i); }
        pick.ItemSelected += _ => Snip();
        _setRefresh.Add(Snip);
        var row = new HBoxContainer();
        var cp = new Button { Text = "Copy", FocusMode = Control.FocusModeEnum.None };
        cp.Pressed += () => { DisplayServer.ClipboardSet(McpClientConfig(Math.Max(0, pick.Selected))); Notify(McpClientNames[Math.Max(0, pick.Selected)] + " setup copied."); };
        var log = new Button { Text = "Activity log…", FocusMode = Control.FocusModeEnum.None };
        log.Pressed += () => ToggleMcpLogWindow(true);
        var how = new Button { Text = "How to…", FocusMode = Control.FocusModeEnum.None };
        how.Pressed += () => HowToOpen("ai-assistant");
        row.AddChild(cp); row.AddChild(log); row.AddChild(how);
        p.AddChild(row);
    }

    // ---------------------------------------------------------------- activity log window
    void ToggleMcpLogWindow(bool show)
    {
        if (_mcpLogWin == null) BuildMcpLogWindow();
        _mcpLogWin.Visible = show || !_mcpLogWin.Visible;
        if (_mcpLogWin.Visible) { _mcpLogWin.MoveToFront(); _mcpLogDirty = true; McpLogWinTick(); }
    }

    void BuildMcpLogWindow()
    {
        float w = Mathf.Min(760, MaxWinW()), h = Mathf.Min(560, MaxWinH() - 20);
        var vs = GetViewport().GetVisibleRect().Size;
        _mcpLogWin = new PanelContainer { Name = "McpActivityWindow", Position = new Vector2(Mathf.Max(20, (vs.X - w) * 0.5f), 100), Visible = false, Size = new Vector2(w, h) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        _mcpLogWin.AddChild(vb);
        var top = new HBoxContainer();
        _mcpLogHead = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        vb.AddChild(_mcpLogHead);   // its own row: the buttons left too little room
        var copy = new Button { Text = "Copy all", FocusMode = Control.FocusModeEnum.None };
        copy.Pressed += () =>
        {
            var sb = new StringBuilder();
            lock (_mcpLog) foreach (var e in _mcpLog) sb.Append($"{e.Time:HH:mm:ss} {e.Tool} {e.Args} → {(e.Error ? "ERROR " : "")}{e.Result} ({e.Ms:F0} ms)\n");
            DisplayServer.ClipboardSet(sb.ToString());
        };
        var clear = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None };
        clear.Pressed += () => { lock (_mcpLog) _mcpLog.Clear(); _mcpLogDirty = true; };
        var set = new Button { Text = "Settings…", FocusMode = Control.FocusModeEnum.None };
        set.Pressed += () => OpenSettings("AI Assistant");
        top.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }); top.AddChild(copy); top.AddChild(clear); top.AddChild(set);
        vb.AddChild(top);
        var split = new VSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(split);
        _mcpLogList = new ItemList { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(300, 200), SelectMode = ItemList.SelectModeEnum.Single };
        _mcpLogList.AddThemeFontSizeOverride("font_size", 12);
        _mcpLogList.ItemSelected += ix =>
        {
            McpLogEntry e; lock (_mcpLog) e = ix >= 0 && ix < _mcpLog.Count ? _mcpLog[(int)ix] : null;
            if (e != null) _mcpLogDetail.Text = $"{e.Time:yyyy-MM-dd HH:mm:ss}  {e.Tool}  ({e.Ms:F0} ms){(e.Error ? "  ERROR" : "")}\n\nArguments:\n{McpPretty(e.Args)}\n\nResult:\n{McpPretty(e.Result)}";
        };
        split.AddChild(_mcpLogList);
        _mcpLogDetail = new TextEdit { Editable = false, CustomMinimumSize = new Vector2(300, 150), WrapMode = TextEdit.LineWrappingMode.Boundary };
        _mcpLogDetail.AddThemeFontSizeOverride("font_size", 12);
        split.AddChild(_mcpLogDetail);
        MakeFloating(_mcpLogWin, "AI Assistant Activity", (int)w, (int)h);
        _mcpLogWin.Size = new Vector2(w, h);
    }

    static string McpPretty(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s[0] != '{' && s[0] != '[') return s;
        try { return JsonNode.Parse(s.TrimEnd('…'))?.ToJsonString(McpJsonPretty) ?? s; } catch { return s; }
    }

    void McpLogWinTick()
    {
        if (!_mcpLogDirty || _mcpLogWin == null || !_mcpLogWin.Visible) return;
        _mcpLogDirty = false;
        List<McpLogEntry> copy; lock (_mcpLog) copy = _mcpLog.ToList();
        int sel = _mcpLogList.GetSelectedItems().Length > 0 ? _mcpLogList.GetSelectedItems()[0] : -1;
        _mcpLogList.Clear();
        foreach (var e in copy)
        {
            string r = e.Result ?? ""; if (r.Length > 90) r = r.Substring(0, 90) + "…";
            int i = _mcpLogList.AddItem($"{e.Time:HH:mm:ss}  {e.Tool,-22} {(e.Ms > 0 ? $"{e.Ms,6:F0} ms  " : "")}{r.Replace('\n', ' ')}");
            if (e.Error) _mcpLogList.SetItemCustomFgColor(i, new Color(1f, 0.55f, 0.5f));
        }
        if (sel >= 0 && sel < _mcpLogList.ItemCount) _mcpLogList.Select(sel);
        else if (_mcpLogList.ItemCount > 0) _mcpLogList.EnsureCurrentIsVisible();
        if (_mcpLogList.ItemCount > 0 && sel < 0) _mcpLogList.EnsureCurrentIsVisible();
        _mcpLogHead.Text = $"{_mcpState}  ·  {copy.Count} entries{(_mcpReadOnly ? "  ·  read-only" : "")}{(_mcpAlwaysAllow ? "  ·  always allow" : "")}";
    }
}
