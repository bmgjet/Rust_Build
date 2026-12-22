using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Xml.Linq;

namespace RustBuild;

// sign47: a sign picture can come from a web link. Entity Data window ▸ Image URL: paste an http(s) link to a PNG, JPG, GIF,
// WebP or BMP and press Use. The picture is downloaded (background, 20 s, 20 MB; cached in user://sign_url_cache, so the map
// shows it offline later), then fitted / rotated like a local picture. Saved in the RustBuild data as the texture's `url`
// attribute plus the fitted frames; until the download worked the texture is a grey placeholder and only the URL is saved, and
// the RustBuildHelper plugin downloads it on the server. Signs whose entity record names image URLs (Signage.Frames) or holds
// pictures (Signage.Images) get them on open (ExtensionDataRecover.cs), stretched over the sign like the server extension does.
public partial class Main
{
    LineEdit _signImageUrl; Button _signImageUrlUse; bool _signImageUrlTickOn; double _signImageUrlNext;
    static readonly System.Net.Http.HttpClient SignImageUrlHttp = SignImageUrlMakeHttp();
    static System.Net.Http.HttpClient SignImageUrlMakeHttp()
    {
        var h = new System.Net.Http.HttpClient { Timeout = System.TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("RustBuild/" + (ProjectSettings.GetSetting("application/config/version").AsString() is string v && v.Length > 0 ? v : "1"));   // some image hosts refuse requests without one
        return h;
    }
    const int SignImageUrlMaxBytes = 20 * 1024 * 1024;
    readonly ConcurrentDictionary<string, byte[]> _signImageUrlBytes = new();
    readonly ConcurrentDictionary<string, string> _signImageUrlErr = new();
    readonly ConcurrentDictionary<string, bool> _signImageUrlBusy = new();
    readonly Dictionary<string, string> _signImageUrlFileUrl = new(System.StringComparer.OrdinalIgnoreCase);   // cache file → its URL

    static bool SignImageUrlValidUrl(string u) => System.Uri.TryCreate(u?.Trim() ?? "", System.UriKind.Absolute, out var x) && (x.Scheme == System.Uri.UriSchemeHttp || x.Scheme == System.Uri.UriSchemeHttps);
    static string SignImageUrlCacheFile(string url)
    {
        var h = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url.Trim()));
        return UserFile(System.IO.Path.Combine("sign_url_cache", System.Convert.ToHexString(h).ToLowerInvariant() + ".img"));
    }
    static byte[] SignImageUrlPlaceholder(int w, int h)
    {
        var img = Image.CreateEmpty(System.Math.Max(1, w), System.Math.Max(1, h), false, Image.Format.Rgba8);
        img.Fill(new Color(0.22f, 0.24f, 0.28f));
        return img.SavePngToBuffer();
    }

    // Hook (ExtTextureFrom): the texture's URL; a URL without stored frames waits for its download.
    static void SignImageUrlFromXml(XElement e, ExtTexture t)
    {
        t.Url = ((string)e.Attribute("url") ?? "").Trim();
        if (t.Frames.Count == 0 && SignImageUrlValidUrl(t.Url) && t.W > 0 && t.H > 0) { t.Pending = true; t.Frames.Add(new ExtFrame { Png = SignImageUrlPlaceholder(t.W, t.H) }); }
    }

    ExtTexture SignImageUrlTexture(string url, int w, int h, string fit, float rot, out string err)
    {
        err = null;
        if (_signImageUrlBytes.TryGetValue(url, out var b))
        {
            var t = ExtImportImage(b, url, w, h, fit, out err, rot);
            if (t != null) { t.Url = url; t.Source = url; return t; }
            return null;
        }
        SignImageUrlFetch(url);
        return new ExtTexture { Source = url, Url = url, Fit = fit, W = w, H = h, Rot = ExtRotNorm(rot), Pending = true, Frames = new List<ExtFrame> { new ExtFrame { Png = SignImageUrlPlaceholder(w, h) } } };
    }

    void SignImageUrlFetch(string url)
    {
        if (_signImageUrlBytes.ContainsKey(url) || _signImageUrlErr.ContainsKey(url) || !_signImageUrlBusy.TryAdd(url, true)) return;
        SignImageUrlEnsureTick();
        string file = SignImageUrlCacheFile(url);
        System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                byte[] data;
                if (System.IO.File.Exists(file)) data = System.IO.File.ReadAllBytes(file);
                else
                {
                    using var resp = await SignImageUrlHttp.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
                    if (!resp.IsSuccessStatusCode) throw new System.Exception($"the server answered {(int)resp.StatusCode} {resp.ReasonPhrase}");
                    if (resp.Content.Headers.ContentLength > SignImageUrlMaxBytes) throw new System.Exception("the file is larger than 20 MB");
                    if (resp.Content.Headers.ContentType?.MediaType is string mt && mt.StartsWith("text/")) throw new System.Exception($"the link gives a web page ({mt}), not a picture");
                    data = await resp.Content.ReadAsByteArrayAsync();
                    if (data.Length > SignImageUrlMaxBytes) throw new System.Exception("the file is larger than 20 MB");
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file));
                    System.IO.File.WriteAllBytes(file, data);
                }
                _signImageUrlBytes[url] = data;
            }
            catch (System.Exception ex) { _signImageUrlErr[url] = ex is System.Threading.Tasks.TaskCanceledException ? "no answer within 20 s" : ex.Message; }
            finally { _signImageUrlBusy.TryRemove(url, out _); }
        });
    }

    void SignImageUrlEnsureTick() { if (_signImageUrlTickOn) return; _signImageUrlTickOn = true; GetTree().ProcessFrame += SignImageUrlTick; }

    // pending textures get their downloaded picture (also after undo / redo: the bytes stay in memory)
    void SignImageUrlTick()
    {
        if (!IsInsideTree()) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _signImageUrlNext) return;
        _signImageUrlNext = now + 0.25;
        foreach (var kv in _ext.ToList())
        {
            bool changed = false;
            foreach (var t in kv.Value.Textures)
            {
                if (!t.Pending || !SignImageUrlValidUrl(t.Url)) continue;
                if (_signImageUrlBytes.TryGetValue(t.Url, out var b))
                {
                    var nt = ExtImportImage(b, t.Url, t.W, t.H, t.Fit, out string err, t.Rot);
                    if (nt == null) { _signImageUrlErr[t.Url] = "not a PNG, JPG, GIF, WebP or BMP picture"; _signImageUrlBytes.TryRemove(t.Url, out _); GD.Print($"[signurl] {t.Url}: {err}"); continue; }
                    t.Frames = nt.Frames; t.Pending = false; changed = true;
                    GD.Print($"[signurl] image URL downloaded: {t.Url} → slot {t.Slot}, {t.Frames.Count} frame(s) {t.W}x{t.H}");
                }
                else if (!_signImageUrlErr.ContainsKey(t.Url)) SignImageUrlFetch(t.Url);
            }
            if (changed) { ExtApplyPreview(kv.Key); if (kv.Key == _extWinFor) ExtWinRefresh(); }
        }
        if (_extWin != null && _extWin.Visible && _extWinFor != null && _ext.TryGetValue(_extWinFor, out var r) && r.Tex(ExtWinSlot()) is ExtTexture wt && wt.Pending) SignImageUrlInfo(wt);
    }

    // Hook (BuildExtWindow, after the rotation row): Image URL row.
    void SignImageUrlRow(VBoxContainer box)
    {
        var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6);
        r.AddChild(new Label { Text = "Image URL" });
        _signImageUrl = new LineEdit { Name = "SignImageUrl", PlaceholderText = "https://… (PNG, JPG, GIF, WebP)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Paste a web link to a picture and press Use: it is downloaded, fitted to the sign and shown here. The link is saved with the map, so the server can download the picture too." };
        _signImageUrl.TextSubmitted += t => SignImageUrlApply();
        r.AddChild(_signImageUrl);
        _signImageUrlUse = new Button { Text = "Use", TooltipText = "Put the picture from this link on the sign (Ctrl+Z to undo)" };
        _signImageUrlUse.Pressed += SignImageUrlApply;
        r.AddChild(_signImageUrlUse);
        box.AddChild(r);
    }
    void SignImageUrlApply() { if (_extWinFor != null) ExtImgMsg(SignImageUrlSetUrl(_extWinFor, ExtWinSlot(), _signImageUrl?.Text ?? "")); }

    // The Use path (also the bridge's): one undo step; the picture follows when the download is done.
    string SignImageUrlSetUrl(Inst ins, int slot, string url)
    {
        url = (url ?? "").Trim();
        var pi = PaintableInfo(InstPath(ins));
        if (pi == null || !IsExtInst(ins)) return "Select a sign first.";
        if (!SignImageUrlValidUrl(url)) return "That is not a web link (it must start with http:// or https://).";
        _signImageUrlErr.TryRemove(url, out _);
        string fit = ExtFits[System.Math.Clamp(_extFit?.Selected ?? 0, 0, ExtFits.Length - 1)];
        slot = System.Math.Clamp(slot, 0, pi.Sources.Count - 1);
        var t = SignImageUrlTexture(url, pi.W, pi.H, fit, ExtWinRot(), out string err);
        if (t == null) return "Could not use this picture: " + err;
        t.Slot = slot;
        ExtEdit(ins, "sign image URL", r => { r.Textures.RemoveAll(x => x.Slot == slot); r.Textures.Add(t); });
        SignImageUrlEnsureTick();
        GD.Print($"[signurl] image URL {url} → {System.IO.Path.GetFileName(InstPath(ins))} slot {slot} ({(t.Pending ? "downloading" : $"{t.Frames.Count} frame(s)")})");
        return t.Pending ? "Downloading the picture…" : $"Picture from the link: {t.W}×{t.H}.";
    }

    // Hook (ExtSetImageFromFile): a re-import of a downloaded picture (new fit / rotation) keeps its URL.
    void SignImageUrlKeepUrl(string file, ExtTexture t)
    {
        if (t != null && file != null && _signImageUrlFileUrl.TryGetValue(System.IO.Path.GetFullPath(file), out var url)) { t.Url = url; t.Source = url; }
    }

    // Hook (ExtWinRefresh, after the image info): URL field, download state; fit / rotation re-import from the cached file.
    void SignImageUrlSync(ExtTexture t)
    {
        if (_signImageUrl == null) return;
        _signImageUrl.Text = t?.Url ?? "";
        if (t == null || !SignImageUrlValidUrl(t.Url)) return;
        string file = System.IO.Path.GetFullPath(SignImageUrlCacheFile(t.Url));
        if (System.IO.File.Exists(file)) { _signImageUrlFileUrl[file] = t.Url; _extLastFile = file; _extLastFileFor = _extWinFor; _extLastFileSlot = ExtWinSlot(); }
        if (t.Pending) SignImageUrlInfo(t);
    }
    void SignImageUrlInfo(ExtTexture t)
    {
        if (_extImgInfo == null) return;
        _extImgInfo.Text = _signImageUrlErr.TryGetValue(t.Url, out var e) ? $"Could not download the picture ({e}). The link is kept; the server tries again when it starts." : $"Downloading {t.Url}…";
    }

    // Recovered sign records (ExtensionDataRecover.cs): pictures in the record, else image URLs, per texture.
    bool SignImageUrlApplyRecord(Inst ins, string[] urls, byte[][] images)
    {
        var pi = PaintableInfo(InstPath(ins));
        if (pi == null) return false;
        _ext.TryGetValue(ins, out var rec);
        rec = rec?.Clone() ?? new ExtRec();
        bool any = false;
        for (int s = 0; s < pi.Sources.Count; s++)
        {
            if (rec.Tex(s) != null) continue;
            ExtTexture t = null;
            byte[] b = images != null && s < images.Length ? images[s] : null;
            string u = urls != null && s < urls.Length ? urls[s]?.Trim() : null;
            if (b != null && b.Length > 0) { t = ExtImportImage(b, "picture", pi.W, pi.H, "stretch", out string err); if (t == null) GD.Print($"[signurl] stored picture of slot {s} not used: {err}"); }
            if (t == null && SignImageUrlValidUrl(u)) t = SignImageUrlTexture(u, pi.W, pi.H, "stretch", 0f, out _);
            if (t == null) continue;
            t.Slot = s; rec.Textures.Add(t); any = true;
        }
        if (!any) return false;
        _ext[ins] = rec;
        ExtApplyPreview(ins);
        SignImageUrlEnsureTick();
        return true;
    }
}
