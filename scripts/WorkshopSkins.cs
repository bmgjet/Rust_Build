using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace RustBuild;

// misc29: skin IDs show their Steam Workshop item. Every skin field (Entity Data skin, wallpaper Custom ID, Inspector / planner
// wallpaper with a custom ID, dig loot skins, save editor skins) gets a small button with the item's preview icon and name;
// clicking it opens the workshop page in the browser. Details come from the public ISteamRemoteStorage/GetPublishedFileDetails
// call (no key), else the page's og:title / og:image; fetched in the background (8 s timeout, 3 at a time, after the ID has
// stayed the same for half a second) and cached in RustBuildData/workshop_cache (<id>.txt + <id>.img), so they also show
// offline. Offline or not a workshop item: the button shows the ID only and still opens the page.
public partial class Main
{
    sealed class WsInfo { public int State; public string Title = "", Tags = ""; public Texture2D Tex; public ulong RetryMs; }   // 0 new, 1 loading, 2 ok, 3 not found, 4 offline
    sealed class WsBadge { public Button B; public Func<ulong> Id; public bool Compact; public ulong Cur, ShownKey; public ulong SinceMs; }
    readonly Dictionary<ulong, WsInfo> _ws = new();
    readonly List<WsBadge> _wsBadges = new();
    readonly ConcurrentQueue<(ulong id, int state, string title, byte[] img, string tags)> _wsDone = new();
    Godot.Timer _wsTimer;
    bool _wsForceOffline; string _wsLastOpen;
    static readonly System.Net.Http.HttpClient WsHttp = new() { Timeout = TimeSpan.FromSeconds(8) };
    static readonly SemaphoreSlim WsGate = new(3);
    static string WsDir => UserFile("workshop_cache");
    static string WsUrl(ulong id) => "https://steamcommunity.com/sharedfiles/filedetails/?id=" + id;

    // digits at the end (a pasted workshop link works too)
    static ulong WsParse(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s ?? "", @"(\d{1,20})\s*$");
        return m.Success && ulong.TryParse(m.Groups[1].Value, out var v) ? v : 0;
    }

    // A badge button that follows idOf() (0 hides it). compact = icon only (tables).
    Button WorkshopSkinsWsBadge(Func<ulong> idOf, bool compact)
    {
        var b = new Button { Flat = true, Visible = false, FocusMode = Control.FocusModeEnum.None, ClipText = true, Alignment = HorizontalAlignment.Left,
            ExpandIcon = false, CustomMinimumSize = compact ? new Vector2(26, 26) : new Vector2(0, 44), MouseDefaultCursorShape = Control.CursorShape.PointingHand };
        b.AddThemeConstantOverride("icon_max_width", compact ? 22 : 40);
        if (!compact) b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var w = new WsBadge { B = b, Id = idOf, Compact = compact };
        b.Pressed += () => { if (w.Cur != 0) WorkshopSkinsWsOpen(w.Cur); };
        _wsBadges.Add(w);
        WsEnsureTimer();
        return b;
    }

    // Puts a compact badge right after a skin LineEdit (wrapped in an HBox at the same place, so grids keep their columns).
    void WsWatchEdit(LineEdit le, bool compact)
    {
        var parent = le.GetParent();
        if (parent == null) return;
        int ix = le.GetIndex();
        var hb = new HBoxContainer { SizeFlagsHorizontal = le.SizeFlagsHorizontal, SizeFlagsVertical = le.SizeFlagsVertical };
        hb.AddThemeConstantOverride("separation", 2);
        parent.RemoveChild(le);
        hb.AddChild(le);
        le.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        if (compact && le.CustomMinimumSize.X > 60) { hb.CustomMinimumSize = le.CustomMinimumSize; le.CustomMinimumSize = new Vector2(le.CustomMinimumSize.X - 28, le.CustomMinimumSize.Y); }
        hb.AddChild(WorkshopSkinsWsBadge(() => WsParse(le.Text), compact));
        parent.AddChild(hb);
        parent.MoveChild(hb, ix);
    }

    void WorkshopSkinsWsOpen(ulong id)
    {
        _wsLastOpen = WsUrl(id);
        if (_wsForceOffline) return;   // verifier: don't open a browser
        OS.ShellOpen(_wsLastOpen);
    }

    void WsEnsureTimer()
    {
        if (_wsTimer != null) return;
        _wsTimer = new Godot.Timer { Name = "WorkshopBadges", WaitTime = 0.25, Autostart = true };
        _wsTimer.Timeout += WsTick;
        AddChild(_wsTimer);
    }

    void WsTick()
    {
        while (_wsDone.TryDequeue(out var d)) WsApply(d.id, d.state, d.title, d.img, d.tags);
        ulong now = Time.GetTicksMsec();
        for (int i = _wsBadges.Count - 1; i >= 0; i--)
        {
            var w = _wsBadges[i];
            if (!GodotObject.IsInstanceValid(w.B)) { _wsBadges.RemoveAt(i); continue; }
            if (w.B.GetParent() is Control pc && !pc.IsVisibleInTree()) continue;
            ulong id = 0;
            try { id = w.Id(); } catch { }
            if (id != w.Cur) { w.Cur = id; w.SinceMs = now; }
            if (id != 0 && now >= w.SinceMs + 500) WsRequest(id);
            WsShow(w);
        }
    }

    void WsShow(WsBadge w)
    {
        ulong id = w.Cur;
        _ws.TryGetValue(id, out var info);
        ulong key = id * 8 + (ulong)(info?.State ?? 0) + (info?.Tex != null ? 5ul : 0ul);
        if (key == w.ShownKey && w.B.Visible == (id != 0)) return;
        w.ShownKey = key;
        w.B.Visible = id != 0;
        if (id == 0) return;
        int st = info?.State ?? 0;
        w.B.Icon = info?.Tex;
        string title = st == 2 && info.Title != "" ? info.Title : $"Workshop item {id}";
        string note = st switch { 0 or 1 => "looking it up…", 3 => "not a Steam Workshop item (a game skin ID or a typo?)", 4 => "offline: no details", _ => "" };
        if (w.Compact) w.B.Text = info?.Tex != null ? "" : st == 1 || st == 0 ? "…" : "↗";
        else w.B.Text = st == 2 ? title : $"{id}  ({note})";
        w.B.TooltipText = $"{title}\n{(note != "" ? note + "\n" : "")}Click to open the Steam Workshop page:\n{WsUrl(id)}";
    }

    // ---------------------------------------------------------------- fetching
    void WsRequest(ulong id)
    {
        if (id == 0) return;
        if (_ws.TryGetValue(id, out var info) && (info.State is 1 or 2 or 3 || (info.State == 4 && Time.GetTicksMsec() < info.RetryMs))) return;
        info ??= _ws[id] = new WsInfo();
        info.State = 1;
        bool offline = _wsForceOffline; string dir = WsDir;
        Task.Run(async () =>
        {
            var r = await WsFetch(id, dir, offline);
            _wsDone.Enqueue((id, r.state, r.title, r.img, r.tags));
        });
    }

    void WsApply(ulong id, int state, string title, byte[] img, string tags = "")
    {
        if (!_ws.TryGetValue(id, out var info)) info = _ws[id] = new WsInfo();
        info.State = state; info.Title = title ?? ""; info.Tags = tags ?? "";
        if (state == 4) info.RetryMs = Time.GetTicksMsec() + 60000;
        if (img != null && img.Length > 8)
        {
            var im = new Image();
            Error e = img[0] == 0xFF && img[1] == 0xD8 ? im.LoadJpgFromBuffer(img) : img[0] == 0x89 && img[1] == 0x50 ? im.LoadPngFromBuffer(img)
                : img[0] == 'R' && img[1] == 'I' && img[8] == 'W' ? im.LoadWebpFromBuffer(img) : Error.FileUnrecognized;
            if (e == Error.Ok && !im.IsEmpty())
            {
                int s = Math.Max(im.GetWidth(), im.GetHeight());
                if (s > 64) im.Resize(Math.Max(1, im.GetWidth() * 64 / s), Math.Max(1, im.GetHeight() * 64 / s), Image.Interpolation.Bilinear);
                info.Tex = ImageTexture.CreateFromImage(im);
            }
        }
        GD.Print($"[workshop] {id}: {(state == 2 ? "\"" + info.Title + "\"" + (info.Tex != null ? " + icon" : "") : state == 3 ? "not a workshop item" : "offline")}");
    }

    static async Task<(int state, string title, byte[] img, string tags)> WsFetch(ulong id, string dir, bool offline)
    {
        string txt = System.IO.Path.Combine(dir, id + ".txt"), imf = System.IO.Path.Combine(dir, id + ".img");
        // disk cache (a "not found" answer is kept for a week)
        try
        {
            if (System.IO.File.Exists(txt))
            {
                var lines = System.IO.File.ReadAllLines(txt);
                if (lines.Length > 0 && lines[0] == "ok" && (lines.Length > 2 || offline)) return (2, lines.Length > 1 ? lines[1] : "", System.IO.File.Exists(imf) ? System.IO.File.ReadAllBytes(imf) : null, lines.Length > 2 ? lines[2] : "");   // spray40: entries without the tags line are refreshed once online
                if (lines.Length > 0 && lines[0] == "nf" && (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(txt)).TotalDays < 7) return (3, "", null, "");
            }
        }
        catch { }
        if (offline) return (4, "", null, "");
        await WsGate.WaitAsync();
        try
        {
            string title = null, preview = null, tags = ""; bool notFound = false, answered = false;
            try
            {
                using var form = new System.Net.Http.FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("itemcount", "1"), new KeyValuePair<string, string>("publishedfileids[0]", id.ToString()) });
                using var resp = await WsHttp.PostAsync("https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/", form);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    var d = doc.RootElement.GetProperty("response").GetProperty("publishedfiledetails")[0];
                    answered = true;
                    if (d.TryGetProperty("result", out var res) && res.GetInt32() == 1)
                    {
                        title = d.TryGetProperty("title", out var t) ? t.GetString() : "";
                        preview = d.TryGetProperty("preview_url", out var pu) ? pu.GetString() : null;
                        tags = WsTags(d);   // WorkshopSprays.cs
                    }
                    else notFound = true;
                }
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or System.Net.Sockets.SocketException) { return (4, "", null, ""); }
            catch { }
            if (!answered)
            {
                // the page itself: og:title / og:image (an unknown id shows Steam's error page without them)
                try
                {
                    string html = await WsHttp.GetStringAsync(WsUrl(id));
                    var mt = System.Text.RegularExpressions.Regex.Match(html, "<meta property=\"og:title\" content=\"([^\"]*)\"");
                    var mi = System.Text.RegularExpressions.Regex.Match(html, "<meta property=\"og:image\" content=\"([^\"]*)\"");
                    if (mt.Success && mi.Success) { title = System.Net.WebUtility.HtmlDecode(mt.Groups[1].Value); preview = System.Net.WebUtility.HtmlDecode(mi.Groups[1].Value); if (title.StartsWith("Steam Workshop::")) title = title[16..]; }
                    else notFound = true;
                }
                catch { return (4, "", null, ""); }
            }
            System.IO.Directory.CreateDirectory(dir);
            if (notFound || title == null) { try { System.IO.File.WriteAllText(txt, "nf\n"); } catch { } return (3, "", null, ""); }
            byte[] img = null;
            if (!string.IsNullOrEmpty(preview))
            {
                try
                {
                    string u = preview.Contains("steamusercontent.com") || preview.Contains("steamuserimages") ? preview.Split('?')[0] + "?imw=128&imh=128&ima=fit&impolicy=Letterbox&imcolor=%23000000&letterbox=false" : preview;
                    img = await WsHttp.GetByteArrayAsync(u);
                    if (img.Length > 2_000_000) img = null;
                }
                catch { img = null; }
            }
            title = (title ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
            try
            {
                if (img != null) System.IO.File.WriteAllBytes(imf, img);
                System.IO.File.WriteAllText(txt, "ok\n" + title + "\n" + tags + "\n");
            }
            catch { }
            return (2, title, img, tags);
        }
        finally { WsGate.Release(); }
    }

    // ---------------------------------------------------------------- hooks
    HBoxContainer WsRowBadge(HBoxContainer row, Func<ulong> idOf) { row.AddChild(WorkshopSkinsWsBadge(idOf, true)); return row; }
    long WsWpId(OptionButton o, int cat) { long v = o != null && o.Selected >= 0 ? BsMeta(o) : 0; return v > 0 && !BsKnownWp(cat, v) ? v : 0; }
}
