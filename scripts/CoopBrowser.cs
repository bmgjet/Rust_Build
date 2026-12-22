using Godot;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Public co-op server browser (browser13): File ▸ Co-op ▸ Join Session… ▸ Public servers….
// Tabs Public servers (the website list) / Favorites (saved in prefs; any address, listed or not). Columns name (🔒 = password,
// ★ = favorite), description, players / limit, ping, map, version, address; click a column title to sort, search box,
// Hide full. Ping = the host's Info answer round trip (CoopAdvertise.cs), else the TCP connect time ("no info"); live
// players / limit / name from the Info answer win over the list's. Other versions are greyed and can't be joined.
// Join / double-click: locked → the normal password prompt, open → joins with the empty password.
// The join window also takes host names and "host:port" / "[IPv6]:port" (CoopBrowserSplitAddr) and has Add to favorites.
public partial class Main
{
    sealed class CoopSrv
    {
        public string Name = "", Desc = "", Host = "", Map = "", Version = "", Err = "";
        public int Port, Players = -1, Max = -1, PingMs = -1, Protocol;
        public bool Locked, Listed, Info, Pinging, Answered;
        public string Key => CoopSrvKey(Host, Port);
    }
    sealed class CoopFav { public string Host = "", Name = ""; public int Port; }

    readonly List<CoopFav> _coopFavs = new();
    readonly List<CoopSrv> _cbListed = new();
    readonly Dictionary<string, CoopSrv> _cbFavInfo = new();
    PanelContainer _cbWin; Tree _cbTree; TabBar _cbTabs; LineEdit _cbSearch, _cbFavAddr; CheckBox _cbHideFull; Label _cbStatus; Button _cbJoin, _cbFavBtn; HBoxContainer _cbFavRow;
    int _cbSortCol = 2; bool _cbSortAsc; int _cbFetchGen; bool _cbFetching; string _cbListErr = "";
    static readonly string[] CbCols = { "Name", "Description", "Players", "Ping", "Map", "Version", "Address" };

    static string CoopSrvKey(string host, int port) => $"{(host ?? "").Trim().Trim('[', ']').ToLowerInvariant()}:{port}";

    void CoopFavLoadPrefs(ConfigFile cf)
    {
        _coopFavs.Clear();
        try
        {
            using var doc = JsonDocument.Parse((string)cf.GetValue("coopserver", "favorites", "[]"));
            foreach (var e in doc.RootElement.EnumerateArray().Take(200))
            {
                string h = CoopJStr(e, "host", 253).Trim(); int port = e.TryGetProperty("port", out var pe) && pe.TryGetInt32(out int pv) ? pv : 0;
                if (h.Length > 0 && port is > 0 and < 65536 && !_coopFavs.Any(f => CoopSrvKey(f.Host, f.Port) == CoopSrvKey(h, port)))
                    _coopFavs.Add(new CoopFav { Host = h, Port = port, Name = CoopSrvClean(CoopJStr(e, "name", 80), CoopSrvNameMax) });
            }
        }
        catch (System.Exception) { }
    }

    void CoopFavSavePrefs(ConfigFile cf) =>
        cf.SetValue("coopserver", "favorites", JsonSerializer.Serialize(_coopFavs.Select(f => new Dictionary<string, object> { ["host"] = f.Host, ["port"] = f.Port, ["name"] = f.Name })));

    bool CoopFavHas(string host, int port) => _coopFavs.Any(f => CoopSrvKey(f.Host, f.Port) == CoopSrvKey(host, port));

    string CoopFavToggle(string host, int port, string name)
    {
        host = (host ?? "").Trim().Trim('[', ']');
        if (host.Length == 0 || port < 1 || port > 65535) return "Enter an address and port first.";
        var f = _coopFavs.FirstOrDefault(x => CoopSrvKey(x.Host, x.Port) == CoopSrvKey(host, port));
        if (f != null) { _coopFavs.Remove(f); SavePrefs(); CbRefreshTree(); return $"Removed {CoopHostPort(host, port)} from favorites."; }
        _coopFavs.Add(new CoopFav { Host = host, Port = port, Name = CoopSrvClean(name ?? "", CoopSrvNameMax) });
        SavePrefs(); CbRefreshTree();
        return $"Added {CoopHostPort(host, port)} to favorites.";
    }

    // "host:port" / "[coopbrowser]:port" typed into the host field → host + port fields (a bare IPv6 address stays as it is)
    static void CoopBrowserSplitAddr(LineEdit host, LineEdit port)
    {
        string t = (host.Text ?? "").Trim();
        var m = System.Text.RegularExpressions.Regex.Match(t, @"^\[([0-9A-Fa-f:.%a-zA-Z]+)\](?::(\d{1,5}))?$");
        if (m.Success) { host.Text = m.Groups[1].Value; if (m.Groups[2].Success) port.Text = m.Groups[2].Value; return; }
        m = System.Text.RegularExpressions.Regex.Match(t, @"^([^:\s]+):(\d{1,5})$");
        if (m.Success) { host.Text = m.Groups[1].Value; port.Text = m.Groups[2].Value; return; }
        host.Text = t;
    }

    // Coop.cs BuildCoopPanel hook: join window extras
    void CoopBrowserJoinUi(VBoxContainer joinBox, LineEdit joinPort)
    {
        if (_coopHostEdit.GetParent()?.GetChild(0) is Label l) l.Text = "Host";
        _coopHostEdit.PlaceholderText = "IP address or host name";
        _coopHostEdit.TooltipText = "The host's IP address (IPv4 or IPv6) or host name; host:port works too.";
        var row = new HBoxContainer();
        var pub = new Button { Text = "Public servers…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Browse the public server list and your favorites" };
        pub.Pressed += () => OpenCoopBrowser(0);
        var fav = new Button { Text = "Add to favorites", TooltipText = "Save this host and port in the Favorites of the server browser" };
        fav.Pressed += () =>
        {
            CoopBrowserSplitAddr(_coopHostEdit, joinPort);
            int.TryParse(joinPort.Text.Trim(), out int port);
            CoopStatus(CoopFavToggle(_coopHostEdit.Text, port, ""));
            fav.Text = CoopFavHas(_coopHostEdit.Text, port) ? "Remove favorite" : "Add to favorites";
        };
        void Upd(string _) { int.TryParse(joinPort.Text.Trim(), out int p); fav.Text = CoopFavHas(_coopHostEdit.Text.Trim(), p) ? "Remove favorite" : "Add to favorites"; }
        _coopHostEdit.TextChanged += Upd; joinPort.TextChanged += Upd;
        row.AddChild(pub); row.AddChild(fav);
        joinBox.AddChild(row);
    }

    // ---------------------------------------------------------------- window
    public void OpenCoopBrowser(int tab)
    {
        if (_cbWin == null) BuildCoopBrowser();
        _cbWin.Visible = true; _cbWin.MoveToFront();
        _cbTabs.CurrentTab = tab;
        CbUpdateFavRow();
        CbRefresh();
    }

    void BuildCoopBrowser()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        float w = Mathf.Min(MaxWinW(), 900), h = Mathf.Min(520, MaxWinH() - 20);
        _cbWin = new PanelContainer { Name = "CoopBrowser", Position = new Vector2(Mathf.Max(20, (vs.X - w) * 0.5f), 110), Visible = false, Size = new Vector2(w, h) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        _cbWin.AddChild(vb);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 8);
        _cbTabs = new TabBar { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _cbTabs.AddTab("Public servers"); _cbTabs.AddTab("Favorites");
        _cbTabs.TabChanged += _ => { CbUpdateFavRow(); CbRefresh(); };
        top.AddChild(_cbTabs);
        _cbSearch = new LineEdit { PlaceholderText = "Search name, description, map…", CustomMinimumSize = new Vector2(220, 0), ClearButtonEnabled = true };
        _cbSearch.TextChanged += _ => CbRefreshTree();
        top.AddChild(_cbSearch);
        _cbHideFull = new CheckBox { Text = "Hide full" };
        _cbHideFull.Toggled += _ => CbRefreshTree();
        top.AddChild(_cbHideFull);
        var refresh = new Button { Text = "Refresh", TooltipText = "Load the list again and ping every server" };
        refresh.Pressed += CbRefresh;
        top.AddChild(refresh);
        vb.AddChild(top);
        _cbFavRow = new HBoxContainer(); _cbFavRow.AddThemeConstantOverride("separation", 6);
        _cbFavRow.AddChild(new Label { Text = "Add address:" });
        _cbFavAddr = new LineEdit { PlaceholderText = $"host or IP, optionally :port (default {_coopPrefPort})", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var addBtn = new Button { Text = "Add" };
        void AddAddr()
        {
            var hl = new LineEdit { Text = _cbFavAddr.Text }; var pl = new LineEdit { Text = _coopPrefPort.ToString() };
            CoopBrowserSplitAddr(hl, pl);
            int.TryParse(pl.Text, out int port);
            string host = hl.Text.Trim(); hl.Free(); pl.Free();
            if (host.Length == 0 || CoopFavHas(host, port)) { _cbStatus.Text = host.Length == 0 ? "Enter a host name or IP address." : "Already a favorite."; return; }
            _cbStatus.Text = CoopFavToggle(host, port, "");
            _cbFavAddr.Text = "";
            CbPingFavorites();
        }
        addBtn.Pressed += AddAddr; _cbFavAddr.TextSubmitted += _ => AddAddr();
        _cbFavRow.AddChild(_cbFavAddr); _cbFavRow.AddChild(addBtn);
        vb.AddChild(_cbFavRow);
        _cbTree = new Tree { HideRoot = true, Columns = CbCols.Length, ColumnTitlesVisible = true, SelectMode = Tree.SelectModeEnum.Row, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(600, 240) };
        int[] widths = { 140, 150, 60, 60, 100, 55, 140 };
        for (int c = 0; c < CbCols.Length; c++)
        {
            _cbTree.SetColumnTitleAlignment(c, HorizontalAlignment.Left);
            _cbTree.SetColumnCustomMinimumWidth(c, widths[c]);
            _cbTree.SetColumnExpand(c, c is 0 or 1);
            _cbTree.SetColumnClipContent(c, true);
        }
        _cbTree.ColumnTitleClicked += (col, btn) => { if (btn != (long)MouseButton.Left) return; if (_cbSortCol == (int)col) _cbSortAsc = !_cbSortAsc; else { _cbSortCol = (int)col; _cbSortAsc = col is 0 or 1 or 4 or 6 or 3; } CbRefreshTree(); };
        _cbTree.ItemActivated += CbJoinSelected;
        _cbTree.ItemSelected += CbUpdateButtons;
        vb.AddChild(_cbTree);
        var bottom = new HBoxContainer(); bottom.AddThemeConstantOverride("separation", 8);
        _cbStatus = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        bottom.AddChild(_cbStatus);
        _cbFavBtn = new Button { Text = "Add to favorites" };
        _cbFavBtn.Pressed += () => { var s = CbSelected(); if (s == null) return; _cbStatus.Text = CoopFavToggle(s.Host, s.Port, s.Name); CbUpdateButtons(); };
        bottom.AddChild(_cbFavBtn);
        _cbJoin = new Button { Text = "Join", CustomMinimumSize = new Vector2(90, 0) };
        _cbJoin.Pressed += CbJoinSelected;
        bottom.AddChild(_cbJoin);
        vb.AddChild(bottom);
        MakeFloating(_cbWin, "Co-op Server Browser", (int)w, (int)h);
        CbUpdateButtons();
    }

    void CbUpdateFavRow() { if (_cbFavRow != null) _cbFavRow.Visible = _cbTabs.CurrentTab == 1; }

    void CbRefresh()
    {
        if (_cbTabs.CurrentTab == 0) _ = CbFetchList(); else CbPingFavorites();
        CbRefreshTree();
    }

    async Task CbFetchList()
    {
        if (_cbFetching) return;
        string url = CoopListUrl, why = CoopWebBlocked(url);
        int gen = ++_cbFetchGen;
        if (why != null) { _cbListErr = "Couldn't load the list: " + why + "."; CbRefreshTree(); return; }
        _cbFetching = true; _cbListErr = ""; CbRefreshTree();
        var (j, err) = await Task.Run(() => CoopWebAsync(CoopUrlQuery(url, "list=1"), null, 10000));
        _cbFetching = false;
        if (!IsInstanceValid(this) || gen != _cbFetchGen) return;
        if (err != null) { _cbListErr = "Couldn't load the list: " + err + "."; CbRefreshTree(); return; }
        _cbListed.Clear();
        if (j.TryGetProperty("servers", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var e in arr.EnumerateArray().Take(1000))
            {
                int I(string k) => e.TryGetProperty(k, out var v) && v.TryGetInt32(out int n) ? n : -1;
                var s = new CoopSrv
                {
                    Name = CoopSrvClean(CoopJStr(e, "name", 200), CoopSrvNameMax), Desc = CoopSrvClean(CoopJStr(e, "desc", 400), CoopSrvDescMax),
                    Host = CoopJStr(e, "host", 253).Trim(), Port = I("port"), Players = I("players"), Max = I("max"),
                    Version = CoopSrvClean(CoopJStr(e, "version", 20), 20), Map = CoopSrvClean(CoopJStr(e, "map", 120), 60),
                    Locked = e.TryGetProperty("locked", out var lk) && lk.ValueKind == JsonValueKind.True, Listed = true,
                };
                if (s.Host.Length > 0 && s.Port is > 0 and < 65536 && !_cbListed.Any(x => x.Key == s.Key)) _cbListed.Add(s);
            }
        CbRefreshTree();
        foreach (var s in _cbListed) _ = CbPing(s, gen);
    }

    void CbPingFavorites()
    {
        int gen = ++_cbFetchGen;
        foreach (var f in _coopFavs)
        {
            if (!_cbFavInfo.TryGetValue(CoopSrvKey(f.Host, f.Port), out var s)) _cbFavInfo[CoopSrvKey(f.Host, f.Port)] = s = new CoopSrv { Host = f.Host, Port = f.Port, Name = f.Name };
            _ = CbPing(s, gen);
        }
        CbRefreshTree();
    }

    static readonly SemaphoreSlim CbPingSlots = new(8);

    async Task CbPing(CoopSrv s, int gen)
    {
        if (s.Pinging) return;
        s.Pinging = true; CbRefreshTree();
        var r = await Task.Run(async () => { await CbPingSlots.WaitAsync(); try { return await CoopQueryAsync(s.Host, s.Port, 4000); } finally { CbPingSlots.Release(); } });
        s.Pinging = false; s.Answered = true;
        if (!IsInstanceValid(this)) return;
        s.PingMs = r.PingMs; s.Err = r.Err; s.Info = r.Info;
        if (r.Info)
        {
            s.Name = r.Name.Length > 0 ? r.Name : s.Name; s.Desc = r.Desc; s.Players = r.Players; s.Max = r.Max; s.Version = r.Version; s.Protocol = r.Protocol; s.Locked = r.Locked; s.Map = r.Map;
            var fav = _coopFavs.FirstOrDefault(f => CoopSrvKey(f.Host, f.Port) == s.Key);
            if (fav != null && fav.Name != s.Name && s.Name.Length > 0) { fav.Name = s.Name; SavePrefs(); }
        }
        CbRefreshTree();
    }

    // ---------------------------------------------------------------- info query (thread pool; no Godot objects)
    // Info frame to host:port; ping = round trip of the answer, else the TCP connect time (older hosts drop the query).
    static async Task<CoopSrv> CoopQueryAsync(string host, int port, int timeoutMs)
    {
        var s = new CoopSrv { Host = host, Port = port };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            string h = (host ?? "").Trim().Trim('[', ']');
            System.Net.IPAddress[] addrs = System.Net.IPAddress.TryParse(h, out var ipa) ? new[] { ipa } : await System.Net.Dns.GetHostAddressesAsync(h, cts.Token).ConfigureAwait(false);
            if (addrs.Length == 0) { s.Err = "host not found"; return s; }
            System.Exception last = null;
            foreach (var a in addrs.OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).Take(4))
            {
                using var tcp = new System.Net.Sockets.TcpClient(a.AddressFamily) { NoDelay = true };
                long c0 = sw.ElapsedTicks;
                try { await tcp.ConnectAsync(a, port, cts.Token).ConfigureAwait(false); }
                catch (System.Net.Sockets.SocketException e) { last = e; continue; }
                double connectMs = (sw.ElapsedTicks - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                s.PingMs = (int)System.Math.Round(connectMs); s.Err = "no info";
                var ns = tcp.GetStream();
                long t0 = sw.ElapsedTicks;
                var req = Frame(CoopMsg.Info, System.BitConverter.GetBytes((double)t0));
                await ns.WriteAsync(req, cts.Token).ConfigureAwait(false);
                var head = new byte[4];
                if (!await CbReadAll(ns, head, cts.Token)) return s;
                int len = System.BitConverter.ToInt32(head, 0);
                if (len < 2 || len > 4096) return s;
                var body = new byte[len];
                if (!await CbReadAll(ns, body, cts.Token)) return s;
                double rtt = (sw.ElapsedTicks - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (body[0] != (byte)CoopMsg.Info) return s;
                using var r = new BinaryReader(new MemoryStream(body, 1, len - 1));
                if (r.ReadByte() != 1) return s;
                r.ReadDouble();
                s.Name = CoopSrvClean(r.ReadString(), CoopSrvNameMax); s.Desc = CoopSrvClean(r.ReadString(), CoopSrvDescMax);
                s.Players = r.ReadInt32(); s.Max = r.ReadInt32(); s.Version = CoopSrvClean(r.ReadString(), 20); s.Protocol = r.ReadInt32(); s.Locked = r.ReadBoolean();
                s.Map = CoopSrvClean(r.ReadString(), 60);
                s.Info = true; s.Err = ""; s.PingMs = (int)System.Math.Max(1, System.Math.Round(rtt));
                return s;
            }
            s.Err = last is System.Net.Sockets.SocketException se ? (se.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused ? "refused" : se.SocketErrorCode.ToString()) : "no answer";
        }
        catch (System.OperationCanceledException) { if (s.Err == "") s.Err = "no answer"; }
        catch (System.Net.Sockets.SocketException e) { if (s.PingMs < 0) s.Err = e.SocketErrorCode == System.Net.Sockets.SocketError.HostNotFound ? "host not found" : e.SocketErrorCode.ToString(); }
        catch (System.Exception e) { if (s.PingMs < 0) s.Err = e.GetType().Name; }
        return s;
    }

    static async Task<bool> CbReadAll(System.Net.Sockets.NetworkStream ns, byte[] buf, CancellationToken ct)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int n;
            try { n = await ns.ReadAsync(buf.AsMemory(got), ct).ConfigureAwait(false); } catch (IOException) { return false; }
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    // ---------------------------------------------------------------- tree
    List<CoopSrv> CbRows()
    {
        IEnumerable<CoopSrv> rows = _cbTabs.CurrentTab == 0 ? _cbListed
            : _coopFavs.Select(f => _cbListed.FirstOrDefault(x => x.Key == CoopSrvKey(f.Host, f.Port) && x.Answered)
                ?? (_cbFavInfo.TryGetValue(CoopSrvKey(f.Host, f.Port), out var s) ? s : new CoopSrv { Host = f.Host, Port = f.Port, Name = f.Name }));
        string q = (_cbSearch?.Text ?? "").Trim();
        if (q.Length > 0) rows = rows.Where(s => $"{s.Name}\n{s.Desc}\n{s.Map}\n{s.Host}:{s.Port}".Contains(q, System.StringComparison.OrdinalIgnoreCase));
        if (_cbHideFull?.ButtonPressed == true) rows = rows.Where(s => s.Max <= 0 || s.Players < s.Max);
        System.Func<CoopSrv, object> key = _cbSortCol switch
        {
            0 => s => s.Name.ToLowerInvariant(), 1 => s => s.Desc.ToLowerInvariant(), 2 => s => s.Players, 3 => s => s.PingMs < 0 ? int.MaxValue : s.PingMs,
            4 => s => s.Map.ToLowerInvariant(), 5 => s => s.Version, _ => s => s.Key,
        };
        var list = rows.ToList();
        list = (_cbSortAsc ? list.OrderBy(key) : list.OrderByDescending(key)).ThenBy(s => s.Name.ToLowerInvariant()).ToList();
        return list;
    }

    bool CbOtherVersion(CoopSrv s) => (s.Info && s.Protocol != CoopProtocol) || (s.Version.Length > 0 && UpdCompare(s.Version, CoopVersionNumber) != 0);

    void CbRefreshTree()
    {
        if (_cbTree == null || !IsInstanceValid(_cbTree) || !_cbWin.Visible) return;
        string sel = CbSelected()?.Key;
        _cbTree.Clear();
        var root = _cbTree.CreateItem();
        for (int c = 0; c < CbCols.Length; c++) _cbTree.SetColumnTitle(c, CbCols[c] + (c == _cbSortCol ? (_cbSortAsc ? " ▲" : " ▼") : ""));
        var rows = CbRows();
        foreach (var s in rows)
        {
            var it = _cbTree.CreateItem(root);
            bool fav = CoopFavHas(s.Host, s.Port), other = CbOtherVersion(s);
            it.SetText(0, (s.Locked ? "🔒 " : "") + (fav ? "★ " : "") + (s.Name.Length > 0 ? s.Name : "(unnamed)"));
            it.SetText(1, s.Desc);
            it.SetText(2, s.Max > 0 ? $"{System.Math.Max(0, s.Players)} / {s.Max}" : "–");
            it.SetText(3, s.Pinging ? "…" : s.PingMs >= 0 ? $"{s.PingMs} ms" + (s.Info ? "" : "*") : s.Answered ? (s.Err.Length > 0 ? s.Err : "no answer") : "–");
            it.SetText(4, s.Map); it.SetText(5, s.Version); it.SetText(6, CoopHostPort(s.Host, s.Port));
            it.SetMetadata(0, s.Key);
            it.SetTooltipText(0, $"{s.Name}\n{CoopHostPort(s.Host, s.Port)}" + (s.Locked ? "\nPassword needed" : "\nNo password") + (other ? $"\nNeeds Rust Build {s.Version} (this is {CoopVersionNumber})" : ""));
            it.SetTooltipText(3, s.Info ? "Round trip of the server's answer" : s.PingMs >= 0 ? "* TCP connect time (the server didn't answer the info request)" : s.Err);
            if (other || (s.Answered && s.PingMs < 0)) for (int c = 0; c < CbCols.Length; c++) it.SetCustomColor(c, new Color(0.55f, 0.57f, 0.6f));
            if (s.Key == sel) it.Select(0);
        }
        int n = rows.Count;
        _cbStatus.Text = _cbTabs.CurrentTab == 0
            ? (_cbFetching ? "Loading the public server list…" : _cbListErr.Length > 0 ? _cbListErr : $"{n} server(s)" + (n != _cbListed.Count ? $" shown of {_cbListed.Count}" : "") + ". Double-click to join.")
            : (_coopFavs.Count == 0 ? "No favorites yet: add an address above, or select a public server and click Add to favorites." : $"{n} favorite(s). Double-click to join.");
        CbUpdateButtons();
    }

    CoopSrv CbSelected()
    {
        var it = _cbTree?.GetSelected();
        if (it == null) return null;
        string k = it.GetMetadata(0).AsString();
        return CbRows().FirstOrDefault(s => s.Key == k);
    }

    void CbUpdateButtons()
    {
        if (_cbJoin == null) return;
        var s = CbSelected();
        _cbJoin.Disabled = s == null || CbOtherVersion(s);
        _cbFavBtn.Disabled = s == null;
        _cbFavBtn.Text = s != null && CoopFavHas(s.Host, s.Port) ? "Remove from favorites" : "Add to favorites";
    }

    void CbJoinSelected()
    {
        var s = CbSelected();
        if (s == null) return;
        if (CbOtherVersion(s)) { _cbStatus.Text = $"That server runs Rust Build {s.Version}; this is {CoopVersionNumber}. Both need the same version."; return; }
        if (s.Info && s.Max > 0 && s.Players >= s.Max) { _cbStatus.Text = "That server is full. Try again later."; return; }
        AskUnsaved("Join a session", () => CoopBrowserJoin(s.Host, s.Port, s.Info && !s.Locked));
    }

    void CoopBrowserJoin(string host, int port, bool open)
    {
        _cbWin.Visible = false;
        if (open) _coopAutoPass = "";   // no password: the empty one answers the challenge
        string name = _coopNameEdit != null ? _coopNameEdit.Text : _coopName;
        CoopJoin(host.Trim('[', ']'), port, name);
        ShowCoopPanel(2);
    }
}
