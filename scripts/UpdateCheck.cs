using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Update checker: Help ▸ Check for Updates… and a background check after startup (Preferences ▸ General ▸ Updates:
// "Check for updates on startup", default on, at most once per 24 h; never in test runs: RUSTBUILD_NO_UPDATE_CHECK=1,
// RUSTBUILD_NO_TUNE=1 or a bridge port; a local address still works there for the verifier's mock).
// Asks the Rust_Build repository's update/<os>.json (raw.githubusercontent.com; the query carries the version and
// edition too, which the static file ignores), which answers JSON
// {ok, latest, current, version, file, url, page, bytes, sha256, date, notes[]}; the editor compares `version` with
// application/config/version itself (numeric parts: 0.10 > 0.9). Newer → notice + window (current vs latest, notes, size,
// date; Download opens the GitHub downloads page, Skip this version, Remind me later). Nothing is downloaded or replaced.
public partial class Main
{
    const string UpdDefaultBase = "https://raw.githubusercontent.com/bmgjet/Rust_Build/main/update/";
    const string UpdLegacyUrl = "https://bmgjet.com/rustbuild/index.php?update=1";
    const string UpdReleasesUrl = "https://github.com/bmgjet/Rust_Build/releases";
    static string UpdDefaultUrl => UpdDefaultBase + UpdOsKey + ".json";
    const long UpdIntervalS = 24 * 3600;
    static readonly Regex UpdVersionRx = new(@"^\s*v?(\d{1,9}(?:\.\d{1,9}){0,5})(-[0-9A-Za-z.]{1,20})?", RegexOptions.CultureInvariant);

    bool _updOnStart = true;
    string _updUrl = UpdDefaultUrl, _updSkip = "";
    static bool UpdLegacy(string u) => u != null && (string.Equals(u.Trim().TrimEnd('/'), UpdLegacyUrl, StringComparison.OrdinalIgnoreCase)
        || u.Trim().StartsWith("https://raw.githubusercontent.com/bmgjet/RustBuildDownloads/", StringComparison.OrdinalIgnoreCase));   // defaults of 0.x versions
    long _updLastCheck;
    bool _updBusy, _updNoShell;
    string _updLast = "", _updOpened = "";
    PanelContainer _updWin;
    Label _updTitle;
    RichTextLabel _updInfo, _updNotes;
    ScrollContainer _updNotesBox;
    Button _updBtnDownload, _updBtnSkip, _updBtnLater, _updBtnRetry, _updBtnClose;
    UpdInfo _updShown;

    sealed class UpdInfo
    {
        public string Version = "", File = "", Url = "", Page = "", Sha = "", Date = "";
        public long Bytes;
        public List<string> Notes = new();
    }

    void UpdLoadPrefs(ConfigFile cf)
    {
        _updOnStart = (bool)cf.GetValue("update", "checkOnStart", true);
        _updUrl = (string)cf.GetValue("update", "url", UpdDefaultUrl);
        if (string.IsNullOrWhiteSpace(_updUrl) || UpdLegacy(_updUrl)) _updUrl = UpdDefaultUrl;   // old website default → GitHub repo
        _updSkip = (string)cf.GetValue("update", "skipVersion", "");
        _updLastCheck = (long)cf.GetValue("update", "lastCheck", 0L);
    }

    void UpdSavePrefs(ConfigFile cf)
    {
        cf.SetValue("update", "checkOnStart", _updOnStart);
        cf.SetValue("update", "url", _updUrl ?? UpdDefaultUrl);
        cf.SetValue("update", "skipVersion", _updSkip ?? "");
        cf.SetValue("update", "lastCheck", _updLastCheck);
    }

    // Preferences ▸ General
    void UpdSettingsRows(VBoxContainer g)
    {
        SHead(g, "Updates");
        SCheck(g, "Check for updates on startup", () => _updOnStart, on => _updOnStart = on, "Once a day at most, in the background a few seconds after the editor starts. A new version shows a notice; nothing is downloaded or installed.");
        var url = new LineEdit { PlaceholderText = UpdDefaultUrl };
        url.TextChanged += t => { if (_setSync) return; _updUrl = string.IsNullOrWhiteSpace(t) ? UpdDefaultUrl : t.Trim(); SavePrefs(); };
        _setRefresh.Add(() => url.Text = _updUrl == UpdDefaultUrl ? "" : _updUrl);
        SRow(g, "Update address", url, "Leave empty for the Rust Build downloads on GitHub.");
        SButton(g, "Check for updates now…", UpdCheckManual);
    }

    // Main.Boot hook: once the start screen is up.
    void UpdateCheckBoot()
    {
        string why = UpdAutoSkipReason(false, UpdNowUnix);
        if (why != null) { GD.Print("[update] startup check skipped: " + why); return; }
        GetTree().CreateTimer(3.0).Timeout += () => _ = UpdRunAsync(false, null, null);
    }

    void UpdCheckManual() => _ = UpdRunAsync(true, null, null);

    static long UpdNowUnix => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    static bool UpdTestRun
    {
        get
        {
            string e(string n) => System.Environment.GetEnvironmentVariable(n) ?? "";
            string no = e("RUSTBUILD_NO_UPDATE_CHECK");
            return (no != "" && no != "0") || e("RUSTBUILD_NO_TUNE") == "1" || e("GODOT_BRIDGE_PORT") != "";
        }
    }

    string UpdAutoSkipReason(bool ignoreEnv, long now)
    {
        if (!_updOnStart) return "off in Preferences";
        if (!ignoreEnv && UpdTestRun) return "test run";
        if (now >= _updLastCheck && now - _updLastCheck < UpdIntervalS) return $"last check {(now - _updLastCheck) / 3600.0:0.#} h ago";
        return null;
    }

    static int UpdCompare(string a, string b)
    {
        static bool Pre(string v) => (v ?? "").Contains('-');   // pre-release: 1.0.0-beta
        static long[] Parts(string v)
        {
            var m = UpdVersionRx.Match(v ?? "");
            return m.Success ? m.Groups[1].Value.Split('.').Select(long.Parse).ToArray() : Array.Empty<long>();
        }
        var pa = Parts(a); var pb = Parts(b);
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            long x = i < pa.Length ? pa[i] : 0, y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return Pre(b).CompareTo(Pre(a));   // same numbers: 1.0.0-beta is older than 1.0.0
    }

    static string UpdOsKey => OS.GetName() switch { "Android" => "android", "Linux" or "FreeBSD" or "NetBSD" or "OpenBSD" or "BSD" => UpdArm64 ? "linuxarm64" : "linux", _ => UpdArm64 ? "winarm64" : "win64" };
    static bool UpdArm64 => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 || Engine.GetArchitectureName() == "arm64";

    static string UpdQueryUrl(string baseUrl, string current, string edition)
    {
        string u = string.IsNullOrWhiteSpace(baseUrl) ? UpdDefaultUrl : baseUrl.Trim();
        int hash = u.IndexOf('#'); if (hash >= 0) u = u[..hash];
        string sep = u.Contains('?') ? (u.EndsWith("?") || u.EndsWith("&") ? "" : "&") : "?";
        return u + sep + $"v={Uri.EscapeDataString(current)}&edition={Uri.EscapeDataString(edition.ToLowerInvariant())}&os={UpdOsKey}";
    }

    static bool UpdIsHttp(string u, out Uri uri) =>
        Uri.TryCreate(u, UriKind.Absolute, out uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    static bool UpdIsLocal(string u) => UpdIsHttp(u, out var uri) && (uri.IsLoopback || uri.Host.EndsWith(".localhost") || uri.Host.EndsWith(".test"));

    // where Download opens: the answer's `page`, else the GitHub downloads page
    string UpdDownloadPage(UpdInfo i)
    {
        if (i != null && UpdIsHttp(i.Page, out _)) return i.Page;
        return UpdReleasesUrl;
    }

    // ---------------------------------------------------------------- fetch (thread pool; touches no Godot objects)
    static async Task<(UpdInfo info, string err)> UpdFetchAsync(string url, string userAgent, int timeoutMs)
    {
        if (!UpdIsHttp(url, out _)) return (null, "the update address must start with http:// or https://");
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var http = new System.Net.Http.HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
            http.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, $"the downloads page answered {(int)resp.StatusCode} {resp.ReasonPhrase}".TrimEnd());
            if (resp.Content.Headers.ContentLength > 1 << 20) return (null, "the answer is too big to be update information");
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return UpdParse(body);
        }
        catch (OperationCanceledException) { return (null, $"no answer within {timeoutMs / 1000.0:0.#} s"); }
        catch (HttpRequestException e) { return (null, "no connection to the downloads page (" + (e.InnerException?.Message ?? e.Message).TrimEnd('.') + ")"); }
        catch (Exception e) { return (null, e.GetType().Name + ": " + e.Message); }
    }

    static (UpdInfo info, string err) UpdParse(string body)
    {
        const string bad = "the answer is not valid update information";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body ?? ""); }
        catch (JsonException) { return (null, bad); }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return (null, bad);
            string S(string k, int max = 300)
            {
                if (!r.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.String) return "";
                string s = v.GetString() ?? ""; return s.Length > max ? s[..max] : s;
            }
            if (r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
                return (null, "the downloads page says: " + (S("error") is { Length: > 0 } er ? er : "no update information"));
            var vm = UpdVersionRx.Match(S("version", 40));
            if (!vm.Success) return (null, bad + " (no version number)");
            var i = new UpdInfo { Version = vm.Groups[1].Value + vm.Groups[2].Value, File = S("file"), Url = S("url", 1000), Page = S("page", 1000), Sha = S("sha256", 80), Date = S("date", 40) };
            if (r.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out long n) && n > 0) i.Bytes = n;
            if (r.TryGetProperty("notes", out var nt))
            {
                IEnumerable<string> lines = nt.ValueKind == JsonValueKind.Array ? nt.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString())
                    : nt.ValueKind == JsonValueKind.String ? (nt.GetString() ?? "").Split('\n') : Enumerable.Empty<string>();
                i.Notes = lines.Select(l => (l ?? "").Trim()).Where(l => l.Length > 0).Select(l => l.Length > 500 ? l[..500] + "…" : l).Take(40).ToList();
            }
            return (i, null);
        }
    }

    // ---------------------------------------------------------------- check (main thread)
    async Task UpdRunAsync(bool manual, string current, string edition)
    {
        current ??= AppVersion; edition ??= Edition;
        if (_updBusy) { if (manual) UpdShowWindow(); return; }
        string url = UpdQueryUrl(_updUrl, current, edition);
        if (UpdTestRun && !UpdIsLocal(url))
        {
            GD.Print("[update] check skipped: test run (only local update addresses are asked)");
            if (manual) UpdApply(null, "update checks over the internet are off in test runs", true, current, edition);
            return;
        }
        _updBusy = true;
        if (manual) UpdShowChecking(current, edition);
        _updLastCheck = UpdNowUnix;
        SavePrefs();
        GD.Print("[update] checking " + url);
        string ua = $"RustBuild/{current} ({edition}; {OS.GetName()})";
        var (info, err) = await Task.Run(() => UpdFetchAsync(url, ua, manual ? 10000 : 6000));
        _updBusy = false;
        if (!IsInstanceValid(this)) return;
        UpdApply(info, err, manual, current, edition);
    }

    void UpdApply(UpdInfo info, string err, bool manual, string current, string edition)
    {
        if (info == null)
        {
            _updLast = "failed: " + err;
            GD.Print($"[update] couldn't check: {err}");
            if (manual) { UpdFill("Couldn't check for updates", $"Couldn't check: {err}.", null, current, edition); Notify("Couldn't check for updates: " + err, LogWarn); }
            return;
        }
        int cmp = UpdCompare(info.Version, current);
        if (cmp <= 0)
        {
            _updLast = cmp == 0 ? "uptodate " + info.Version : "ahead " + info.Version;
            GD.Print($"[update] {current} is up to date (published: {info.Version})");
            if (manual) UpdFill("You're up to date", cmp == 0 ? $"Rust Build {current} is the latest version." : $"Rust Build {current} is newer than the latest published version ({info.Version}).", null, current, edition);
            return;
        }
        GD.Print($"[update] new version {info.Version} (this is {current} {edition})");
        if (!manual && info.Version == _updSkip) { _updLast = "skipped " + info.Version; GD.Print($"[update] {info.Version} was skipped by the user"); return; }
        _updLast = "newer " + info.Version;
        UpdFill($"Rust Build {info.Version} is available", null, info, current, edition);
        Notify($"Rust Build {info.Version} is available (you have {current}). See Help ▸ Check for Updates…", LogNotice);
    }

    static string UpdEsc(string s) => (s ?? "").Replace("[", "[lb]");
    static string UpdSize(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.00} GB" : $"{b / (double)(1 << 20):0.0} MB";

    void UpdShowChecking(string current, string edition)
    {
        UpdFill("Checking for updates…", $"Checking the Rust Build downloads on GitHub for the latest version (you have {current}{UpdShown(edition)})…", null, current, edition);
        foreach (var b in new[] { _updBtnRetry, _updBtnClose }) b.Disabled = true;
        _updBtnRetry.Visible = true;
    }

    void UpdBuildWindow()
    {
        if (_updWin != null && IsInstanceValid(_updWin)) return;
        _updWin = new PanelContainer { Name = "UpdatePanel", Visible = false };
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 8);
        _updTitle = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        _updTitle.AddThemeFontSizeOverride("font_size", 17);
        _updTitle.AddThemeColorOverride("font_color", new Color(0.56f, 0.82f, 1f));
        vb.AddChild(_updTitle);
        _updInfo = new RichTextLabel { BbcodeEnabled = true, FitContent = true, ScrollActive = false, SelectionEnabled = true, CustomMinimumSize = new Vector2(420, 0) };
        _updInfo.AddThemeFontSizeOverride("normal_font_size", 15);
        _updInfo.AddThemeFontSizeOverride("bold_font_size", 15);
        vb.AddChild(_updInfo);
        _updNotesBox = new ScrollContainer { CustomMinimumSize = new Vector2(420, 190), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _updNotes = new RichTextLabel { BbcodeEnabled = true, FitContent = true, ScrollActive = false, SelectionEnabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _updNotes.AddThemeFontSizeOverride("normal_font_size", 13);
        _updNotes.AddThemeFontSizeOverride("bold_font_size", 13);
        _updNotesBox.AddChild(_updNotes);
        vb.AddChild(_updNotesBox);
        var hb = new HBoxContainer();
        hb.AddThemeConstantOverride("separation", 6);
        Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; hb.AddChild(b); return b; }
        _updBtnDownload = B("Download", "Opens the Rust Build downloads page on GitHub in your browser.", () =>
        {
            string page = UpdDownloadPage(_updShown);
            _updOpened = page;
            if (!_updNoShell) { var e = OS.ShellOpen(page); if (e != Error.Ok) Notify("Could not open " + page, LogWarn); }
            _updWin.Visible = false;
        });
        _updBtnSkip = B("Skip this version", "Don't tell me about this version again (a newer one is still shown; Check for Updates… always shows it).", () =>
        {
            if (_updShown != null) { _updSkip = _updShown.Version; SavePrefs(); GD.Print($"[update] skipping {_updSkip}"); }
            _updWin.Visible = false;
        });
        _updBtnLater = B("Remind me later", "Close; the next check (a day later, or Help ▸ Check for Updates…) shows it again.", () => _updWin.Visible = false);
        _updBtnRetry = B("Try again", "Check again now.", UpdCheckManual);
        _updBtnClose = B("Close", "", () => _updWin.Visible = false);
        vb.AddChild(hb);
        _updWin.AddChild(vb);
        MakeFloating(_updWin, "Check for Updates", 440, 0);
    }

    // title + either a plain message (msg) or the new version's details (info)
    static string UpdShown(string edition) => edition == "Free" ? "" : " " + edition;   // the normal version shows no edition name

    void UpdFill(string title, string msg, UpdInfo info, string current, string edition)
    {
        UpdBuildWindow();
        _updShown = info;
        if (ShotNoVersion)   // website pictures: no version numbers
        {
            string Hide(string t) => t == null ? null : System.Text.RegularExpressions.Regex.Replace(t, @"\s*\bv?\d+\.\d+(\.\d+)*\b", "");
            title = Hide(title); msg = Hide(msg); current = "this version";
            if (info != null) info = new UpdInfo { Version = "the new version", Date = info.Date, Notes = info.Notes?.Select(Hide).ToList(), File = Hide(info.File), Url = info.Url, Page = info.Page, Bytes = info.Bytes, Sha = info.Sha };
        }
        _updTitle.Text = title;
        var sb = new System.Text.StringBuilder();
        bool free = edition == "Free";
        if (info == null) sb.Append(UpdEsc(msg));
        else
        {
            sb.Append($"[table=2][cell][color=#9aa8b8]Your version   [/color][/cell][cell]{UpdEsc(current)}{UpdEsc(UpdShown(edition))}[/cell]");
            sb.Append($"[cell][color=#9aa8b8]Latest version   [/color][/cell][cell][b]{UpdEsc(info.Version)}[/b][/cell]");
            if (info.Date != "") sb.Append($"[cell][color=#9aa8b8]Released   [/color][/cell][cell]{UpdEsc(info.Date)}[/cell]");
            if (info.Bytes > 0 && free) sb.Append($"[cell][color=#9aa8b8]Download size   [/color][/cell][cell]{UpdSize(info.Bytes)}[/cell]");
            sb.Append("[/table]\n");
            if (free) sb.Append("[color=#c8d4e2]Download opens the Rust Build downloads page on GitHub in your browser. Extract the new zip over your Rust Build folder (your settings stay) or into a new folder.[/color]");
            else sb.Append($"[color=#e8c070]This is the {UpdEsc(edition)} edition, which is not published: get the new {UpdEsc(edition)} version the same way you got this one.[/color]");
            if (info.Version == _updSkip) sb.Append("\n[color=#9aa8b8]You skipped this version earlier.[/color]");
        }
        _updInfo.Text = sb.ToString();
        bool notes = info != null && info.Notes.Count > 0;
        _updNotesBox.Visible = notes;
        if (notes)
        {
            _updNotes.Text = $"[b]What's new in {UpdEsc(info.Version)}[/b]\n" + string.Join("\n", info.Notes.Select(n => "• " + UpdEsc(n)));
            _updNotesBox.CustomMinimumSize = new Vector2(420, Math.Min(190, 22 + 19 * info.Notes.Count * 2));
            _updNotesBox.ScrollVertical = 0;
        }
        _updBtnDownload.Visible = info != null && free;
        _updBtnSkip.Visible = _updBtnLater.Visible = info != null;
        _updBtnRetry.Visible = info == null && title.StartsWith("Couldn't");
        _updBtnClose.Visible = info == null;
        _updBtnRetry.Disabled = _updBtnClose.Disabled = false;
        UpdShowWindow();
    }

    void UpdShowWindow()
    {
        UpdBuildWindow();
        if (StartMenuVisible)   // the startup check fires while the start screen (layer 9) is up: show above it, like Preferences
        {
            if (_prefsTopLayer == null) { _prefsTopLayer = new CanvasLayer { Name = "PrefsOverStart", Layer = 11 }; AddChild(_prefsTopLayer); }
            if (_updWin.GetParent() != _prefsTopLayer) _updWin.Reparent(_prefsTopLayer, false);
        }
        bool place = !_updWin.Visible;
        _updWin.Visible = true;
        _updWin.ResetSize();   // shrink to the new content (a short message after the notes list)
        if (place)   // centred below the notices at the top of the screen
        {
            var vs = GetViewport().GetVisibleRect().Size;
            var sz = _updWin.GetCombinedMinimumSize();
            _updWin.Position = new Vector2(Mathf.Max(8f, (vs.X - Mathf.Max(sz.X, 460f)) * 0.5f), Mathf.Clamp((vs.Y - sz.Y) * 0.5f, 200f, Mathf.Max(200f, vs.Y - sz.Y - 8f)));
        }
        _updWin.MoveToFront();
    }


}
