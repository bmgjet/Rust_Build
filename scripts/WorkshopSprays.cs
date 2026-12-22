using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace RustBuild;

// spray40: the real picture of any Workshop spray (play mode spray can, Spray Decals, placed sprays). Sources, best first:
// the game's own Workshop download (<Steam>/steamapps/workshop/content/252490/<id>/_MainTex0.png = the texture the decal draws),
// our disk cache (RustBuildData/workshop_cache/<id>.full), else the item's preview picture at full size (preview_url without
// Steam's resize parameters; the game's uploader makes it from the spray picture). Fetched in the background (misc29's HTTP client
// and gate); a "loading" placeholder meanwhile; offline or no picture: a "no image" decal with the ID (offline retried after 60 s).
public partial class Main
{
    sealed class SprayPicture { public int State; public Texture2D Tex; public string Src = ""; public ulong RetryMs; }   // 1 loading, 2 ok, 3 no picture, 4 offline
    readonly Dictionary<ulong, SprayPicture> _sprayPictures = new();
    readonly ConcurrentQueue<(ulong id, int state, Image img, string src)> _workshopSpraysDone = new();
    readonly Dictionary<string, Texture2D> _workshopSpraysPh = new();
    const int WorkshopSpraysMax = 1024;   // the game's spray textures are 512–1024 px

    static string WsTags(System.Text.Json.JsonElement d)
    {
        if (!d.TryGetProperty("tags", out var t) || t.ValueKind != System.Text.Json.JsonValueKind.Array) return "";
        var l = new List<string>();
        foreach (var e in t.EnumerateArray()) if (e.TryGetProperty("tag", out var g) && g.GetString() is string s && s.Trim() is { Length: > 0 } tt && tt != "Version3" && tt != "Skin") l.Add(tt.Replace(";", " ").Replace('\n', ' '));
        return string.Join(";", l);
    }

    // the game client's Workshop download folders (Rust's Steam library first)
    List<string> WorkshopSpraysSteamDirs()
    {
        var l = new List<string>();
        void Add(string rust) { try { if (string.IsNullOrEmpty(rust)) return; var d = System.IO.Path.GetFullPath(System.IO.Path.Combine(rust, "..", "..", "workshop", "content", "252490")); if (!l.Contains(d) && System.IO.Directory.Exists(d)) l.Add(d); } catch { } }
        Add(ClientRoot);
        if (!IsAndroid) foreach (var c in PlatformClientRootCandidates()) Add(c);
        return l;
    }
    List<string> _workshopSpraysDirs;

    Texture2D WorkshopSpraysTex(ulong id, out string state)
    {
        WorkshopSpraysPump();
        ulong now = Time.GetTicksMsec();
        if (!_sprayPictures.TryGetValue(id, out var s) || (s.State == 4 && now >= s.RetryMs)) s = WorkshopSpraysStart(id);
        state = $"w40.{s.State}.{s.Tex?.GetInstanceId()}";
        return s.State == 2 && s.Tex != null ? s.Tex : WorkshopSpraysPlaceholder(id, s.State);
    }
    public int WorkshopSpraysState(ulong id) { WorkshopSpraysPump(); return _sprayPictures.TryGetValue(id, out var s) ? s.State : 0; }
    public string WorkshopSpraysSource(ulong id) => _sprayPictures.TryGetValue(id, out var s) ? s.Src : "";

    SprayPicture WorkshopSpraysStart(ulong id)
    {
        var s = _sprayPictures[id] = _sprayPictures.TryGetValue(id, out var o) ? o : new SprayPicture();
        s.State = 1;
        bool offline = _wsForceOffline; string dir = WsDir;
        var dirs = _workshopSpraysDirs ??= WorkshopSpraysSteamDirs();
        Task.Run(async () =>
        {
            (int st, byte[] data, string src) r;
            try { r = await WorkshopSpraysFetch(id, dir, dirs, offline); } catch { r = (4, null, ""); }
            Image im = null;
            if (r.data != null) { im = WorkshopSpraysDecode(r.data); if (im == null) r.st = 3; }
            _workshopSpraysDone.Enqueue((id, r.st, im, r.src));
        });
        return s;
    }

    void WorkshopSpraysPump()
    {
        while (_workshopSpraysDone.TryDequeue(out var d))
        {
            if (!_sprayPictures.TryGetValue(d.id, out var s)) s = _sprayPictures[d.id] = new SprayPicture();
            s.State = d.state; s.Src = d.src ?? "";
            if (d.img != null) s.Tex = ImageTexture.CreateFromImage(d.img);
            if (d.state == 4) s.RetryMs = Time.GetTicksMsec() + 60000;
            GD.Print($"[sprays] {d.id}: " + (d.state == 2 ? $"{d.img?.GetWidth()}x{d.img?.GetHeight()} from {s.Src}" : d.state == 3 ? "no picture" : "offline"));
            SprGhostMat();
        }
    }

    static Image WorkshopSpraysDecode(byte[] img)
    {
        try
        {
            if (img == null || img.Length < 12) return null;
            var im = new Image();
            Error e = img[0] == 0xFF && img[1] == 0xD8 ? im.LoadJpgFromBuffer(img) : img[0] == 0x89 && img[1] == 0x50 ? im.LoadPngFromBuffer(img)
                : img[0] == 'R' && img[1] == 'I' && img[8] == 'W' ? im.LoadWebpFromBuffer(img) : Error.FileUnrecognized;
            if (e != Error.Ok || im.IsEmpty()) return null;
            if (im.IsCompressed()) im.Decompress();
            im.Convert(Image.Format.Rgba8);
            int m = Math.Max(im.GetWidth(), im.GetHeight());
            if (m > WorkshopSpraysMax) im.Resize(Math.Max(1, im.GetWidth() * WorkshopSpraysMax / m), Math.Max(1, im.GetHeight() * WorkshopSpraysMax / m), Image.Interpolation.Lanczos);
            im.GenerateMipmaps();
            return im;
        }
        catch { return null; }
    }

    static async Task<(int state, byte[] data, string src)> WorkshopSpraysFetch(ulong id, string dir, List<string> steamDirs, bool offline)
    {
        // 1. the game's Workshop download: the decal's own texture
        foreach (var sd in steamDirs)
        {
            try
            {
                string f = System.IO.Path.Combine(sd, id.ToString(), "_MainTex0.png");
                if (System.IO.File.Exists(f)) return (2, System.IO.File.ReadAllBytes(f), "game");
            }
            catch { }
        }
        string full = System.IO.Path.Combine(dir, id + ".full"), nf = System.IO.Path.Combine(dir, id + ".fullnf");
        // 2. disk cache
        try
        {
            if (System.IO.File.Exists(full)) return (2, System.IO.File.ReadAllBytes(full), "cache");
            if (System.IO.File.Exists(nf) && (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(nf)).TotalDays < 7) return (3, null, "");
        }
        catch { }
        if (offline) return (4, null, "");
        // 3. the Workshop item's preview picture, full size
        await WsGate.WaitAsync();
        try
        {
            string preview = null; bool answered = false, notFound = false;
            try
            {
                using var form = new System.Net.Http.FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("itemcount", "1"), new KeyValuePair<string, string>("publishedfileids[0]", id.ToString()) });
                using var resp = await WsHttp.PostAsync("https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/", form);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    var d = doc.RootElement.GetProperty("response").GetProperty("publishedfiledetails")[0];
                    answered = true;
                    // a Workshop item of another game is not a Rust spray
                    if (d.TryGetProperty("result", out var res) && res.GetInt32() == 1 && (!d.TryGetProperty("consumer_app_id", out var app) || app.GetInt64() == 252490)) preview = d.TryGetProperty("preview_url", out var pu) ? pu.GetString() : null;
                    else notFound = true;
                }
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or System.Net.Sockets.SocketException) { return (4, null, ""); }
            catch { }
            if (!answered)
            {
                try
                {
                    string html = await WsHttp.GetStringAsync(WsUrl(id));
                    var mi = System.Text.RegularExpressions.Regex.Match(html, "<meta property=\"og:image\" content=\"([^\"]*)\"");
                    if (mi.Success) preview = System.Net.WebUtility.HtmlDecode(mi.Groups[1].Value); else notFound = true;
                }
                catch { return (4, null, ""); }
            }
            System.IO.Directory.CreateDirectory(dir);
            if (notFound || string.IsNullOrEmpty(preview)) { try { System.IO.File.WriteAllText(nf, "no picture\n"); } catch { } return (3, null, ""); }
            // Steam's image server returns the original upload when the resize parameters are left off
            string u = preview.Contains("steamusercontent.com") || preview.Contains("steamuserimages") ? preview.Split('?')[0] : preview;
            byte[] img;
            try { img = await WsHttp.GetByteArrayAsync(u); }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or System.Net.Sockets.SocketException) { return (4, null, ""); }
            if (img == null || img.Length < 12 || img.Length > 12_000_000) { try { System.IO.File.WriteAllText(nf, "no picture\n"); } catch { } return (3, null, ""); }
            try { System.IO.File.WriteAllBytes(full, img); } catch { }
            return (2, img, "workshop");
        }
        finally { WsGate.Release(); }
    }

    // ---------------------------------------------------------------- placeholder decals (loading / no image + the ID)
    Texture2D WorkshopSpraysPlaceholder(ulong id, int state)
    {
        string key = (state is 0 or 1 ? "L" : state == 4 ? "O" : "N") + id;
        if (_workshopSpraysPh.TryGetValue(key, out var t)) return t;
        const int S = 256;
        var im = Image.CreateEmpty(S, S, false, Image.Format.Rgba8);
        var bg = new Color(0.08f, 0.08f, 0.09f, 0.6f); var fg = state is 0 or 1 ? new Color(0.95f, 0.85f, 0.4f) : new Color(0.95f, 0.95f, 0.95f);
        for (int y = 12; y < S - 12; y++) for (int x = 12; x < S - 12; x++)
            {
                bool edge = x < 18 || y < 18 || x >= S - 18 || y >= S - 18;
                bool dash = ((x + y) / 14) % 2 == 0;
                im.SetPixel(x, y, edge ? (dash ? fg : bg) : bg);
            }
        string big = state is 0 or 1 ? "LOADING" : "NO IMAGE";
        string small = state is 0 or 1 ? "WORKSHOP" : state == 4 ? "OFFLINE" : "NOT FOUND";
        WorkshopSpraysText(im, big, 74, 5, fg);
        WorkshopSpraysText(im, id.ToString(), 128, Math.Clamp(200 / Math.Max(1, id.ToString().Length * 6), 2, 5), fg);
        WorkshopSpraysText(im, small, 176, 3, new Color(fg, 0.8f));
        im.GenerateMipmaps();
        return _workshopSpraysPh[key] = ImageTexture.CreateFromImage(im);
    }

    static readonly Dictionary<char, string> WorkshopSpraysFont = new()
    {
        ['0'] = "01110100011001110101110011000101110", ['1'] = "00100011000010000100001000010001110", ['2'] = "01110100010000100010001000100011111",
        ['3'] = "11111000100010000010000011000101110", ['4'] = "00010001100101010010111110001000010", ['5'] = "11111100001111000001000011000101110",
        ['6'] = "00110010001000011110100011000101110", ['7'] = "11111000010001000100010000100001000", ['8'] = "01110100011000101110100011000101110",
        ['9'] = "01110100011000101111000010001001100", ['A'] = "01110100011000111111100011000110001", ['D'] = "11100100101000110001100011001011100",
        ['E'] = "11111100001000011110100001000011111", ['F'] = "11111100001000011110100001000010000", ['G'] = "01110100011000010111100011000101111",
        ['H'] = "10001100011000111111100011000110001", ['I'] = "01110001000010000100001000010001110", ['K'] = "10001100101010011000101001001010001",
        ['L'] = "10000100001000010000100001000011111", ['M'] = "10001110111010110101100011000110001", ['N'] = "10001100011100110101100111000110001",
        ['O'] = "01110100011000110001100011000101110", ['P'] = "11110100011000111110100001000010000", ['R'] = "11110100011000111110101001001010001",
        ['S'] = "01111100001000001110000010000111110", ['T'] = "11111001000010000100001000010000100", ['U'] = "10001100011000110001100011000101110",
        ['W'] = "10001100011000110101101011010101010", [' '] = "00000000000000000000000000000000000",
    };
    static void WorkshopSpraysText(Image im, string s, int cy, int sc, Color c)
    {
        int w = s.Length * 6 * sc - sc, x0 = (im.GetWidth() - w) / 2, y0 = cy - 7 * sc / 2;
        for (int i = 0; i < s.Length; i++)
        {
            if (!WorkshopSpraysFont.TryGetValue(s[i], out var g)) continue;
            for (int r = 0; r < 7; r++) for (int k = 0; k < 5; k++)
                    if (g[r * 5 + k] == '1') im.FillRect(new Rect2I(x0 + i * 6 * sc + k * sc, y0 + r * sc, sc, sc), c);
        }
    }
}
