using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// Boombox radio stations (batch 23). A placed boombox (DeployableBoomBox: boombox.deployed / boombox.deployed.static /
// boombox.static) gets a station: one of the game's built-in stations (RadioPlaylist assets in
// assets/prefabs/voiceaudio/boombox/sound/builtinplaylists, LocalName + Url, the list BoomBox.IsStationValid accepts) or a
// custom stream / mp3 link (http / https), a volume (DeployableBoomBox.Volume 0.2–1 in 0.2 steps) and a power mode:
// "Needs IO power" (the game's rule: plays while slot 0 gets ConsumptionAmount = 10 power) or "Always powered" (the
// Reserved8 flag the game sets on static boomboxes, BoomBox.IsPowered). Static prefabs default to always powered.
// Saved in the RustBuild data blob as <boombox id index x y z prefab url name vol power="io|always"/>; RustBuildHelper sets
// the radio (CurrentRadioIp), volume and power on the server like bmgjet's Stations plugin. Undo, co-op item kind "boombox".
// Selecting a boombox opens a small Boombox window (and the Inspector section); a label over each boombox shows its setting.
// Play mode / IO sim: playing = not stopped (E) and (always powered or powered); speakers wired after a playing boombox
// play it too (ConnectedSpeaker.GetConnectionSource). The nearest playing boombox plays its station: built-in stations play
// their playlist tracks from the game files, mp3 links / mp3 streams are downloaded on a worker (first few MB of a
// stream); everything else only shows the label.
public partial class Main
{
    sealed class BbSet
    {
        public Inst I; public string Net;
        public string Url = "", Name = ""; public float Vol = 1f; public bool Always;
        public BbSet Clone() => (BbSet)MemberwiseClone();
        public bool Same(BbSet o) => o != null && I == o.I && Net == o.Net && Url == o.Url && Name == o.Name && Vol == o.Vol && Always == o.Always;
    }
    sealed class BbStation { public string Name, Url; public List<(int fid, long pid, SerializedFile sf)> Tracks = new(); }
    readonly List<BbSet> _bbSets = new();
    readonly Dictionary<string, (int kind, bool stat)> _bbKindCache = new();
    List<BbStation> _bbStations;
    const float BbPower = 10f;

    void BoomboxMapReset() { _bbSets.Clear(); BbAudioStop(); foreach (var l in _bbLabels.Values) if (GodotObject.IsInstanceValid(l)) l.QueueFree(); _bbLabels.Clear(); }

    // 1 = boombox, 2 = connected speaker, 0 = other; stat = DeployableBoomBox.IsStatic (the game keeps it powered)
    (int kind, bool stat) BbKindOfPath(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return (0, false);
        if (_bbKindCache.TryGetValue(path, out var k)) return k;
        k = (0, false);
        try
        {
            var go = ResolveDataGo(path);
            if (go != null)
            {
                go.EnsureLinks();
                foreach (var cp in go.m_Components)
                    if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms))
                    {
                        if (ms.m_ClassName == "DeployableBoomBox")
                        {
                            bool st = false;
                            try { if (mb.ToType() is System.Collections.IDictionary t && t.Contains("IsStatic")) st = Convert.ToBoolean(t["IsStatic"]); } catch { }
                            k = (1, st); break;
                        }
                        if (ms.m_ClassName == "ConnectedSpeaker") { k = (2, false); break; }
                    }
            }
        }
        catch { }
        return _bbKindCache[path] = k;
    }
    int BbKind(Inst ins) => InstAlive(ins) ? BbKindOfPath(InstPath(ins)).kind : 0;
    bool BbStatic(Inst ins) => InstAlive(ins) && BbKindOfPath(InstPath(ins)).stat;
    static string BbNice(string path) => System.IO.Path.GetFileNameWithoutExtension(path ?? "?");

    void BbResolve(BbSet s) { if (s.I == null && s.Net != null) s.I = instances.FirstOrDefault(i => i.NetId == s.Net && InstAlive(i)) ?? instances.FirstOrDefault(i => i.NetId == s.Net); }
    BbSet BbOf(Inst ins) { if (ins == null) return null; foreach (var s in _bbSets) { BbResolve(s); if (s.I == ins) return s; } return null; }
    // the setting in effect (defaults for an unset boombox)
    BbSet BbEff(Inst ins) => BbOf(ins) ?? new BbSet { I = ins, Always = BbStatic(ins) };

    // ---------------------------------------------------------------- stations (the game's built-in list)
    List<BbStation> BbStations()
    {
        if (_bbStations != null) return _bbStations;
        var l = new List<BbStation>();
        try
        {
            if (bundles != null)
                foreach (var key in bundles.AllKeys.Where(k => k.Contains("/boombox/sound/builtinplaylists/")).OrderBy(k => k).ToList())
                {
                    if (!bundles.TryResolve(key, out var sf, out var pid)) continue;
                    if (sf.assetsManager.LoadObjectByPathID(sf, pid) is not MonoBehaviour mb || mb.ToType() is not System.Collections.IDictionary t) continue;
                    var st = new BbStation { Name = t["LocalName"] as string ?? BbNice(key), Url = t["Url"] as string ?? "" };
                    if (t["Playlist"] is System.Collections.IList pl)
                        foreach (var o in pl) if (o is System.Collections.IDictionary pp) st.Tracks.Add((Convert.ToInt32(pp["m_FileID"]), Convert.ToInt64(pp["m_PathID"]), mb.assetsFile));
                    if (st.Url.Length > 0 && !l.Any(x => x.Url == st.Url)) l.Add(st);
                }
        }
        catch (Exception ex) { GD.PrintErr("[boombox] station list: " + ex.Message); }
        if (l.Count == 0) foreach (var (n, u) in BbKnownStations) l.Add(new BbStation { Name = n, Url = u });
        GD.Print($"[boombox] {l.Count} built-in station(s): {string.Join(", ", l.Select(s => $"{s.Name}={s.Url} ({s.Tracks.Count} tracks)"))}");
        return _bbStations = l;
    }
    // used only when the game files are not loaded (same values as the RadioPlaylist assets)
    static readonly (string, string)[] BbKnownStations = { ("Air Wolf 24/7", "airwolf24x7.facepunch.com"), ("Chippy Radio", "chippyradio.facepunch.com"), ("Fishing VIllage 24/7", "fishingvillage24x7.facepunch.com"), ("Rust Radio", "rustradio.facepunch.com"), ("Sonis Radio", "sonisradio.facepunch.com") };

    BbStation BbStationOf(string url) => string.IsNullOrEmpty(url) ? null : BbStations().FirstOrDefault(s => string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase));
    string BbDisplay(BbSet s) => s == null || s.Url.Length == 0 ? "game default station" : BbStationOf(s.Url)?.Name ?? (s.Name.Length > 0 ? s.Name : BbShortUrl(s.Url));
    static string BbShortUrl(string u) { if (Uri.TryCreate(u, UriKind.Absolute, out var x)) { var f = System.IO.Path.GetFileName(x.AbsolutePath); return x.Host + (f.Length > 0 ? "/…/" + f : ""); } return u; }

    // custom links: absolute http / https URL with a host
    static string BbCheckUrl(string u)
    {
        u = (u ?? "").Trim();
        if (u.Length == 0) return "enter a link";
        if (!Uri.TryCreate(u, UriKind.Absolute, out var x) || (x.Scheme != Uri.UriSchemeHttp && x.Scheme != Uri.UriSchemeHttps)) return "the link must start with http:// or https://";
        if (string.IsNullOrEmpty(x.Host) || u.Any(char.IsWhiteSpace)) return "not a valid link";
        return null;
    }

    // ---------------------------------------------------------------- editing (undoable)
    sealed class BbOp : IUndoable
    {
        readonly Main m; readonly List<BbSet> before, after; readonly string label;
        public string Label => label;
        public BbOp(Main m, List<BbSet> b, List<BbSet> a, string label) { this.m = m; before = b; after = a; this.label = label; }
        public void DoUndo() => m.BbSetAll(before);
        public void DoRedo() => m.BbSetAll(after);
    }
    void BbSetAll(List<BbSet> l) { _bbSets.Clear(); _bbSets.AddRange(l.Select(x => x.Clone())); }
    bool BbEdit(string label, Action<List<BbSet>> change)
    {
        foreach (var s in _bbSets) BbResolve(s);
        var before = _bbSets.Select(x => x.Clone()).ToList();
        var after = _bbSets.Select(x => x.Clone()).ToList();
        change(after);
        if (before.Count == after.Count && before.Zip(after).All(p => p.First.Same(p.Second))) return false;
        BbSetAll(after);
        Push(new BbOp(this, before, after.Select(x => x.Clone()).ToList(), label));
        return true;
    }
    // changes one boombox's setting (creates it from the defaults); a setting equal to the defaults is removed
    string BbChange(Inst ins, string label, Action<BbSet> change)
    {
        if (BbKind(ins) != 1) return "fail not a boombox";
        BbEdit(label, L =>
        {
            var cur = L.FirstOrDefault(s => s.I == ins);
            var s = cur ?? new BbSet { I = ins, Always = BbStatic(ins) };
            change(s);
            bool def = s.Url.Length == 0 && s.Vol >= 0.999f && s.Always == BbStatic(ins);
            if (cur == null && !def) L.Add(s);
            else if (cur != null && def) L.Remove(cur);
        });
        return "ok";
    }
    string BbSetStation(Inst ins, string url, string name) => BbChange(ins, "Boombox station", s => { s.Url = (url ?? "").Trim(); s.Name = BbStationOf(s.Url) != null ? "" : (name ?? "").Trim(); });
    string BbSetCustom(Inst ins, string url)
    {
        var why = BbCheckUrl(url);
        if (why != null) { _bbMsg = why; _bbMsgOk = false; return "fail " + why; }
        _bbMsg = ""; return BbSetStation(ins, url.Trim(), "");
    }
    string BbSetVol(Inst ins, float v) => BbChange(ins, "Boombox volume", s => s.Vol = Mathf.Clamp(Mathf.Round(v / 0.2f) * 0.2f, 0.2f, 1f));
    string BbSetAlways(Inst ins, bool on) => BbChange(ins, on ? "Boombox always powered" : "Boombox needs IO power", s => s.Always = on);

    // ---------------------------------------------------------------- UI (Inspector section + Boombox window share one builder)
    sealed class BbUi
    {
        public VBoxContainer Box; public Label Status, Msg, Test; public OptionButton Station, Vol; public LineEdit Url; public Button Apply, TestBtn, Preview;
        public CheckBox Io, Always; public string Sig; public Inst For;
    }
    BbUi _bbInsp, _bbWin;
    CanvasLayer _bbWinLayer; PanelContainer _bbWinPanel; Label _bbWinTitle;
    Inst _bbSelSeen; bool _bbSelSet, _bbUiSetting, _bbMsgOk = true; string _bbMsg = "";
    bool _bbBuilt;

    BbUi BbBuildUi(VBoxContainer parent, float width)
    {
        var u = new BbUi { Box = new VBoxContainer() };
        u.Box.AddThemeConstantOverride("separation", 4);
        parent.AddChild(u.Box);
        u.Status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(width, 0) };
        u.Status.AddThemeFontSizeOverride("font_size", 13);
        u.Box.AddChild(u.Status);
        HBoxContainer Row() { var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6); u.Box.AddChild(r); return r; }
        var r1 = Row();
        r1.AddChild(new Label { Text = "Station", CustomMinimumSize = new Vector2(62, 0) });
        u.Station = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "The game's built-in radio stations, or a link of your own" };
        u.Station.ItemSelected += idx => BbStationPicked(u, (int)idx);
        r1.AddChild(u.Station);
        var r2 = Row();
        r2.AddChild(new Label { Text = "Link", CustomMinimumSize = new Vector2(62, 0) });
        u.Url = new LineEdit { PlaceholderText = "https://…/song.mp3 or a stream", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "A custom internet radio stream or mp3 link (http:// or https://). Enter applies it." };
        u.Url.TextSubmitted += _ => BbApplyUrl(u);
        r2.AddChild(u.Url);
        u.Apply = new Button { Text = "Set", FocusMode = Control.FocusModeEnum.None, TooltipText = "Use this link" };
        u.Apply.Pressed += () => BbApplyUrl(u);
        r2.AddChild(u.Apply);
        var r3 = Row();
        u.TestBtn = new Button { Text = "Test link", FocusMode = Control.FocusModeEnum.None, TooltipText = "Check that the link answers (in the background)" };
        u.TestBtn.Pressed += () => { var s = BbEff(u.For); string url = u.Url.Text.Trim().Length > 0 ? u.Url.Text.Trim() : s.Url; var why = BbCheckUrl(url); if (why != null) { _bbMsg = why; _bbMsgOk = false; } else BbReachStart(url, true); };
        r3.AddChild(u.TestBtn);
        u.Preview = new Button { Text = "▶ Listen", FocusMode = Control.FocusModeEnum.None, TooltipText = "Play the station here in the editor (built-in stations and mp3 links)" };
        u.Preview.Pressed += () => { if (_bbAudioFor == u.For && _bbAudioPreview) BbAudioStop(); else BbAudioStart(u.For, true); };
        r3.AddChild(u.Preview);
        u.Test = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        u.Test.AddThemeFontSizeOverride("font_size", 12);
        r3.AddChild(u.Test);
        var r4 = Row();
        r4.AddChild(new Label { Text = "Volume", CustomMinimumSize = new Vector2(62, 0) });
        u.Vol = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Boombox volume (the game's steps: 20–100 %)" };
        for (int i = 1; i <= 5; i++) u.Vol.AddItem($"{i * 20} %", i);
        u.Vol.ItemSelected += idx => { if (!_bbUiSetting) BbSetVol(u.For, (idx + 1) * 0.2f); };
        r4.AddChild(u.Vol);
        var r5 = Row();
        var grp = new ButtonGroup();
        u.Io = new CheckBox { Text = "Needs IO power", ButtonGroup = grp, FocusMode = Control.FocusModeEnum.None, TooltipText = "Plays while it gets 10 power on its power input (wire it in the IO editor), like a boombox players place" };
        u.Always = new CheckBox { Text = "Always powered", ButtonGroup = grp, FocusMode = Control.FocusModeEnum.None, TooltipText = "Plays without power, like the game's static boomboxes" };
        u.Io.Toggled += on => { if (on && !_bbUiSetting) BbSetAlways(u.For, false); };
        u.Always.Toggled += on => { if (on && !_bbUiSetting) BbSetAlways(u.For, true); };
        r5.AddChild(u.Io); r5.AddChild(u.Always);
        u.Msg = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(width, 0) };
        u.Msg.AddThemeFontSizeOverride("font_size", 12);
        u.Box.AddChild(u.Msg);
        return u;
    }

    void BbStationPicked(BbUi u, int idx)
    {
        if (_bbUiSetting || u.For == null) return;
        var sts = BbStations();
        int id = u.Station.GetItemId(idx);
        if (id == 0) BbSetStation(u.For, "", "");
        else if (id >= 1 && id <= sts.Count) BbSetStation(u.For, sts[id - 1].Url, "");
        else { _bbMsg = "type the link below and press Enter"; _bbMsgOk = true; u.Url.GrabFocus(); u.Sig = null; }
    }
    void BbApplyUrl(BbUi u) { if (!_bbUiSetting && u.For != null) { var r = BbSetCustom(u.For, u.Url.Text); if (r == "ok") BbReachStart(u.Url.Text.Trim(), false); } }

    // Hook (UiStartAndCamera.cs, Inspector content box)
    void BuildBoomboxRow(VBoxContainer vb)
    {
        var box = new VBoxContainer { Name = "BoomboxSection", Visible = false };
        box.AddThemeConstantOverride("separation", 4);
        var head = new Label { Text = "Boombox" };
        head.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1f));
        box.AddChild(head);
        vb.AddChild(box);
        _bbInsp = BbBuildUi(box, InspW - 24);
        _bbInsp.Box = box;
        if (!_bbBuilt) { _bbBuilt = true; GetTree().ProcessFrame += BbTick; }
    }

    void BbWinBuild()
    {
        _bbWinLayer = new CanvasLayer { Name = "BoomboxWin", Layer = 6 };
        AddChild(_bbWinLayer);
        _bbWinPanel = new PanelContainer { Name = "BoomboxWindow", Visible = false, MouseFilter = Control.MouseFilterEnum.Stop };
        _bbWinPanel.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.11f, 0.12f, 0.13f, 0.97f), BorderColor = new Color(0.33f, 0.4f, 0.48f), BorderWidthBottom = 2, BorderWidthTop = 2, BorderWidthLeft = 2, BorderWidthRight = 2,
            CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6, CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, ContentMarginLeft = 12, ContentMarginRight = 12, ContentMarginTop = 8, ContentMarginBottom = 10 });
        _bbWinLayer.AddChild(_bbWinPanel);
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        _bbWinPanel.AddChild(vb);
        var top = new HBoxContainer();
        _bbWinTitle = new Label { Text = "Boombox", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; _bbWinTitle.AddThemeFontSizeOverride("font_size", 17);
        top.AddChild(_bbWinTitle);
        var x = new Button { Text = "✕", FocusMode = Control.FocusModeEnum.None, Flat = true, TooltipText = "Close (the Inspector has the same settings)" }; x.Pressed += BbWinClose;
        top.AddChild(x);
        vb.AddChild(top);
        _bbWin = BbBuildUi(vb, 330);
        // drag by the title row
        Vector2? drag = null;
        top.GuiInput += e =>
        {
            if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left) drag = mb.Pressed ? mb.GlobalPosition - _bbWinPanel.Position : null;
            else if (e is InputEventMouseMotion mm && drag != null) _bbWinPanel.Position = mm.GlobalPosition - drag.Value;
        };
    }
    void BbWinOpen(Inst ins)
    {
        if (_bbWinPanel == null) BbWinBuild();
        _bbWin.For = ins; _bbWin.Sig = null; _bbMsg = "";
        _bbWinTitle.Text = "Boombox — " + BbNice(InstPath(ins));
        _bbWinLayer.Visible = true;
        bool was = _bbWinPanel.Visible;
        _bbWinPanel.Visible = true;
        BbUiRefresh(_bbWin, ins);
        _bbWinPanel.ResetSize();
        if (!was)
        {
            var vs = GetViewport().GetVisibleRect().Size;
            _bbWinPanel.Position = new Vector2(Mathf.Clamp(vs.X * 0.5f + 260, 8, vs.X - _bbWinPanel.Size.X - 8), Mathf.Clamp(vs.Y * 0.5f - _bbWinPanel.Size.Y / 2, 40, vs.Y - _bbWinPanel.Size.Y - 8));
        }
    }
    void BbWinClose() { if (_bbWinPanel != null) _bbWinPanel.Visible = false; if (_bbWin != null) _bbWin.For = null; }

    void BbUiRefresh(BbUi u, Inst ins)
    {
        if (u == null) return;
        u.For = ins;
        if (ins == null) return;
        var s = BbEff(ins); var set = BbOf(ins);
        var sts = BbStations();
        string reach = s.Url.Length > 0 && _bbReach.TryGetValue(s.Url, out var rr) ? rr.msg : "";
        string sig = $"{ins.GetHashCode()}|{s.Url}|{s.Name}|{s.Vol}|{s.Always}|{set != null}|{sts.Count}|{_bbMsg}|{reach}|{_bbAudioFor == ins && _bbAudioPreview}|{_bbAudioState}";
        if (sig == u.Sig) return;
        u.Sig = sig;
        _bbUiSetting = true;
        var spk = BbSpeakersOf(ins);
        string st = $"Plays: {BbDisplay(s)}{(s.Url.Length > 0 && BbStationOf(s.Url) == null ? " (custom link)" : "")} · {(s.Always ? "always powered" : "needs 10 power")} · {Mathf.RoundToInt(s.Vol * 100)} %";
        if (set == null) st += "\nNot set: the server keeps the game's default.";
        if (spk > 0) st += $"\n{spk} speaker{(spk == 1 ? "" : "s")} wired after it play the same station.";
        if (BbStatic(ins) && !s.Always) st += "\nStatic boombox: the server is told to power it from its input only.";
        u.Status.Text = st;
        u.Station.Clear();
        u.Station.AddItem("Game default", 0);
        for (int i = 0; i < sts.Count; i++) u.Station.AddItem(sts[i].Name, i + 1);
        u.Station.AddItem("Custom link…", 999);
        var cur = BbStationOf(s.Url);
        int sel = s.Url.Length == 0 ? 0 : cur != null ? sts.IndexOf(cur) + 1 : sts.Count + 1;
        u.Station.Selected = sel;
        if (!u.Url.HasFocus()) u.Url.Text = s.Url.Length > 0 && cur == null ? s.Url : "";
        u.Vol.Selected = Mathf.Clamp(Mathf.RoundToInt(s.Vol / 0.2f) - 1, 0, 4);
        u.Io.ButtonPressed = !s.Always; u.Always.ButtonPressed = s.Always;
        u.Test.Text = reach;
        u.Preview.Text = _bbAudioFor == ins && _bbAudioPreview ? "■ Stop" : "▶ Listen";
        u.Preview.Disabled = s.Url.Length == 0 && sts.Count == 0;
        u.Msg.Text = _bbMsg;
        u.Msg.AddThemeColorOverride("font_color", _bbMsgOk ? new Color(0.6f, 0.85f, 0.6f) : new Color(1f, 0.45f, 0.35f));
        if (_bbAudioFor == ins && _bbAudioState.Length > 0) { u.Msg.Text = (u.Msg.Text.Length > 0 ? u.Msg.Text + "\n" : "") + _bbAudioState; }
        _bbUiSetting = false;
    }

    // speakers fed (through any IO entities, up to BoomBox.BacktrackLength hops) by this boombox, from the map wiring
    int BbSpeakersOf(Inst bb)
    {
        int n = 0;
        foreach (var r in _io) if (r.Inst != null && BbKind(r.Inst) == 2 && BbSourceOfRec(r) == bb) n++;
        return n;
    }
    Inst BbSourceOfRec(IOEntityRec r)
    {
        var seen = new HashSet<IOEntityRec>();
        int depth = 30;
        Inst Walk(IOEntityRec e)
        {
            if (e == null || !seen.Add(e) || depth-- <= 0) return null;
            foreach (var c in e.inputs)
            {
                if (c == null) continue;
                int i = FindRecAt(c.fullPath, c.x, c.y, c.z); if (i < 0) continue;
                var up = _io[i];
                if (up.Inst != null && BbKind(up.Inst) == 1) return up.Inst;
                var w = Walk(up); if (w != null) return w;
            }
            return null;
        }
        return Walk(r);
    }

    void BbUiTick()
    {
        var sel = !_playMode && InstAlive(_selected) && _selection.Count <= 1 ? _selected : null;
        int kind = BbKind(sel);
        if (!_bbSelSet || sel != _bbSelSeen)
        {
            _bbSelSet = true; _bbSelSeen = sel; _bbMsg = "";
            if (kind == 1) BbWinOpen(sel); else BbWinClose();
        }
        if (_bbInsp != null)
        {
            bool show = kind == 1;
            _bbInsp.Box.Visible = show || kind == 2;
            if (show) BbUiRefresh(_bbInsp, sel);
            else if (kind == 2)
            {
                var r = _io.FirstOrDefault(x => x.Inst == sel);
                var src = r != null ? BbSourceOfRec(r) : null;
                string t = src == null ? "Speaker: not wired after a boombox. Wire a boombox's output to it in the IO editor; it plays that boombox's station while powered."
                    : $"Speaker: plays {BbDisplay(BbEff(src))} from {BbNice(InstPath(src))} ({src.Node.GlobalPosition.DistanceTo(sel.Node.GlobalPosition):0} m) while powered.";
                if (_bbInsp.Status.Text != t) _bbInsp.Status.Text = t;
                foreach (var c in _bbInsp.Box.GetChildren()) if (c is HBoxContainer h) h.Visible = false;
                _bbInsp.Msg.Text = ""; _bbInsp.Sig = null; _bbInsp.For = null;
                return;
            }
            foreach (var c in _bbInsp.Box.GetChildren()) if (c is HBoxContainer h) h.Visible = true;
        }
        if (_bbWinPanel != null && _bbWinPanel.Visible)
        {
            if (!InstAlive(_bbWin.For) || _playMode) BbWinClose();
            else { BbUiRefresh(_bbWin, _bbWin.For); _bbWinPanel.ResetSize(); }
        }
    }

    // ---------------------------------------------------------------- link check (worker, never blocks)
    static readonly System.Net.Http.HttpClient BbHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    readonly Dictionary<string, (int state, string msg, string type)> _bbReach = new();   // state 0 checking, 1 ok, -1 failed
    readonly Dictionary<string, Task<(int, string, string)>> _bbReachTasks = new();

    void BbReachStart(string url, bool force)
    {
        if (string.IsNullOrEmpty(url) || BbCheckUrl(url) != null) return;
        if (!force && _bbReach.ContainsKey(url)) return;
        if (_bbReachTasks.ContainsKey(url)) return;
        _bbReach[url] = (0, "checking…", "");
        _bbReachTasks[url] = Task.Run(async () =>
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var rq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
                rq.Headers.TryAddWithoutValidation("Icy-MetaData", "0");
                using var resp = await BbHttp.SendAsync(rq, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cts.Token);
                string type = resp.Content.Headers.ContentType?.MediaType ?? "";
                long? len = resp.Content.Headers.ContentLength;
                if (!resp.IsSuccessStatusCode) return (-1, $"✗ {(int)resp.StatusCode} {resp.ReasonPhrase}", type);
                string kind = type.Length == 0 ? "answers" : type;
                return (1, $"✓ reachable ({kind}{(len is > 0 ? $", {len.Value / 1024} KB" : type.StartsWith("audio") ? ", stream" : "")})", type);
            }
            catch (Exception ex) { return (-1, "✗ " + (ex is TaskCanceledException or OperationCanceledException ? "no answer (timed out)" : ex.InnerException?.Message ?? ex.Message), ""); }
        });
    }
    void BbReachPoll()
    {
        if (_bbReachTasks.Count == 0) return;
        foreach (var kv in _bbReachTasks.Where(k => k.Value.IsCompleted).ToList())
        {
            _bbReachTasks.Remove(kv.Key);
            var (st, msg, type) = kv.Value.IsFaulted ? (-1, "✗ " + kv.Value.Exception?.InnerException?.Message, "") : kv.Value.Result;
            _bbReach[kv.Key] = (st, msg, type);
            GD.Print($"[boombox] link {kv.Key}: {msg}");
        }
    }

    // ---------------------------------------------------------------- play mode / IO sim
    readonly Dictionary<Node3D, Inst> _bbHostInst = new();
    Inst BbInstOfNode(IOSimNode n)
    {
        if (n == null) return null;
        if (n.Ins != null) return n.Ins;
        var root = n.Root ?? n.Host; if (root == null) return null;
        if (_bbHostInst.TryGetValue(root, out var i) && (i == null || InstAlive(i))) return i;
        i = instances.FirstOrDefault(x => InstAlive(x) && x.Node == root);
        return _bbHostInst[root] = i;
    }
    // ConnectedSpeaker.GetConnectionSource: the first boombox up the input wires (depth BacktrackLength 30)
    IOSimNode BbSimSource(IOSimNode sp)
    {
        int depth = 30; var seen = new HashSet<IOSimNode>();
        IOSimNode Walk(IOSimNode e)
        {
            if (e == null || depth <= 0 || !seen.Add(e)) return null;
            foreach (var f in e.From)
            {
                var up = f.n; if (up == null || up == sp) continue;
                if (up.Cls == "DeployableBoomBox") return up;
                depth--;
                var w = Walk(up); if (w != null) return w;
            }
            return null;
        }
        return Walk(sp);
    }
    // stopped by the player = Flag3 (not used by this kind otherwise)
    bool BbSimPlaying(IOSimNode n)
    {
        if (n == null || n.Cls != "DeployableBoomBox" || n.Flag3) return false;
        var s = BbEff(BbInstOfNode(n));
        int e0 = n.In.Length > 0 ? n.In[0] : 0;
        return s.Always || e0 >= BbPower;
    }
    // Hook (IOSim.SimCons): DeployableBoomBox.ConsumptionAmount = 10
    static bool BbIsBoombox(IOSimNode n) => n.Cls == "DeployableBoomBox";

    // Hook (IOSim.SimDescribe state)
    string BbSimState(IOSimNode n)
    {
        if (n.Cls == "DeployableBoomBox")
        {
            var s = BbEff(BbInstOfNode(n));
            if (BbSimPlaying(n)) return $"playing {BbDisplay(s)}{(s.Always ? " (always powered)" : "")}";
            if (n.Flag3) return $"stopped ({BbDisplay(s)})";
            return $"needs {BbPower:0} power ({BbDisplay(s)})";
        }
        if (n.Cls == "ConnectedSpeaker")
        {
            var src = BbSimSource(n);
            if (src == null) return "no boombox wired before it";
            return n.Powered && BbSimPlaying(src) ? $"playing {BbDisplay(BbEff(BbInstOfNode(src)))}" : "silent";
        }
        return "";
    }
    string BbSimUseHint(IOSimNode n) => n.Cls == "DeployableBoomBox" ? (BbSimPlaying(n) ? "E: stop" : "E: play") : "";
    // Hook (IOSim.SimUse default)
    string BbSimUse(IOSimNode n)
    {
        if (n.Cls != "DeployableBoomBox") return null;
        var s = BbEff(BbInstOfNode(n));
        if (BbSimPlaying(n)) { n.Flag3 = true; return "boombox stopped"; }
        n.Flag3 = false;
        return BbSimPlaying(n) ? $"playing {BbDisplay(s)}" : $"the boombox needs {BbPower:0} power";
    }

    // ---------------------------------------------------------------- labels over the boomboxes
    readonly Dictionary<Inst, Label3D> _bbLabels = new();
    Node3D _bbLabelRoot; double _bbLabelT;
    bool _bbLabelsOn = true;

    void BbLabelTick(double dt)
    {
        if ((_bbLabelT -= dt) > 0) return;
        _bbLabelT = 0.2;
        if (world == null || _cam == null) { foreach (var l in _bbLabels.Values) if (GodotObject.IsInstanceValid(l)) l.Visible = false; return; }
        if (_bbLabelRoot == null || !GodotObject.IsInstanceValid(_bbLabelRoot)) { _bbLabelRoot = new Node3D { Name = "BoomboxLabels" }; AddChild(_bbLabelRoot); _bbLabels.Clear(); }
        var eye = _cam.GlobalPosition;
        var want = new HashSet<Inst>();
        if (_bbLabelsOn)
        {
            int firstLooks = 32;   // prefabs not classified yet that may be read from the bundles this tick (InstKinds.cs)
            foreach (var ins in instances)
            {
                if (!InstAlive(ins)) continue;
                // the kind first: it is kept per prefab path, so the node is asked only for boomboxes / speakers
                int k = IkBbKind(InstPath(ins), ref firstLooks);   // -1 = not classified yet: node tests first, as before
                if (k == 0 || (k == 2 && !_playMode)) continue;
                if (!ins.Node.IsVisibleInTree()) continue;
                if (ins.Node.GlobalPosition.DistanceSquaredTo(eye) > 160f * 160f) continue;
                if (k < 0) { k = BbKind(ins); if (k == 0 || (k == 2 && !_playMode)) continue; }
                want.Add(ins);
                if (want.Count >= 60) break;
            }
        }
        foreach (var kv in _bbLabels.ToList()) if (!want.Contains(kv.Key)) { if (GodotObject.IsInstanceValid(kv.Value)) kv.Value.QueueFree(); _bbLabels.Remove(kv.Key); }
        foreach (var ins in want)
        {
            if (!_bbLabels.TryGetValue(ins, out var lb) || !GodotObject.IsInstanceValid(lb))
            {
                lb = new Label3D { FontSize = 20, PixelSize = 0.0012f, FixedSize = true, NoDepthTest = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, OutlineSize = 7, RenderPriority = 20, OutlineRenderPriority = 19, HorizontalAlignment = HorizontalAlignment.Center };
                _bbLabelRoot.AddChild(lb); _bbLabels[ins] = lb;
            }
            string txt; Color col;
            var top = InstanceAabb(ins, out var bb) ? new Vector3(bb.GetCenter().X, bb.End.Y + 0.25f, bb.GetCenter().Z) : ins.Node.GlobalPosition + Vector3.Up * 0.8f;
            if (BbKind(ins) == 2)
            {
                var sn = _simActive && _simByHost.TryGetValue(ins.Node, out var x) ? x : _sim.FirstOrDefault(q => q.Root == ins.Node);
                string st = sn != null ? BbSimState(sn) : "";
                txt = st.StartsWith("playing") ? "🔊 " + char.ToUpper(st[0]) + st[1..] : "🔊 speaker: " + (st.Length > 0 ? st : "silent");
                col = st.StartsWith("playing") ? new Color(0.5f, 1f, 0.55f) : new Color(0.7f, 0.7f, 0.7f);
            }
            else
            {
                var s = BbEff(ins); bool set = BbOf(ins) != null;
                if (_playMode)
                {
                    var sn = _simByHost.TryGetValue(ins.Node, out var x) ? x : _sim.FirstOrDefault(q => q.Root == ins.Node && q.Cls == "DeployableBoomBox");
                    bool playing = sn != null ? BbSimPlaying(sn) : s.Always;
                    string extra = _bbAudioFor == ins && _bbAudioState.Length > 0 ? "\n" + _bbAudioState : "";
                    txt = playing ? $"▶ Playing {BbDisplay(s)}{extra}" : sn != null && sn.Flag3 ? $"■ Stopped ({BbDisplay(s)})" : $"■ No power ({BbDisplay(s)})";
                    col = playing ? new Color(0.5f, 1f, 0.55f) : new Color(1f, 0.55f, 0.4f);
                }
                else
                {
                    txt = $"♪ {BbDisplay(s)}\n{(s.Always ? "always powered" : "IO power")} · {Mathf.RoundToInt(s.Vol * 100)} %";
                    col = set ? new Color(0.55f, 0.85f, 1f) : new Color(0.75f, 0.75f, 0.75f, 0.85f);
                }
            }
            if (lb.Text != txt) lb.Text = txt;
            lb.Modulate = col; lb.Visible = true;
            lb.GlobalPosition = top;
        }
    }

    // ---------------------------------------------------------------- audio (one boombox at a time)
    AudioStreamPlayer3D _bbPlayer; Inst _bbAudioFor; bool _bbAudioPreview; string _bbAudioState = "", _bbAudioUrl;
    Task<AudioStream> _bbAudioTask; int _bbTrack; double _bbAudioPickT;
    readonly Dictionary<string, Task<AudioStream>> _bbMp3 = new();

    void BbAudioStop()
    {
        if (_bbPlayer != null && GodotObject.IsInstanceValid(_bbPlayer)) _bbPlayer.Stop();
        _bbAudioFor = null; _bbAudioPreview = false; _bbAudioTask = null; _bbAudioState = ""; _bbAudioUrl = null;
    }

    void BbAudioStart(Inst ins, bool preview)
    {
        BbAudioStop();
        if (!InstAlive(ins)) return;
        var s = BbEff(ins);
        _bbAudioFor = ins; _bbAudioPreview = preview;
        if (_bbPlayer == null || !GodotObject.IsInstanceValid(_bbPlayer))
        {
            _bbPlayer = new AudioStreamPlayer3D { Name = "BoomboxAudio", MaxDistance = 60f, UnitSize = 8f };
            _bbPlayer.Finished += BbNextTrack;
            AddChild(_bbPlayer);
        }
        _bbPlayer.AttenuationModel = preview ? AudioStreamPlayer3D.AttenuationModelEnum.Disabled : AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance;
        _bbPlayer.VolumeDb = Mathf.LinearToDb(Mathf.Max(0.05f, s.Vol)) - 4f;
        var st = s.Url.Length == 0 ? BbStations().FirstOrDefault(x => x.Url.Contains("rustradio")) ?? BbStations().FirstOrDefault() : BbStationOf(s.Url);
        if (st != null)
        {
            if (st.Tracks.Count == 0) { _bbAudioState = "(built-in station: no tracks in the game files)"; return; }
            _bbTrack = new Random().Next(st.Tracks.Count);
            _bbAudioUrl = st.Url;
            BbLoadTrack(st);
            return;
        }
        if (BbCheckUrl(s.Url) != null) { _bbAudioState = ""; return; }
        _bbAudioUrl = s.Url;
        if (!_bbMp3.TryGetValue(s.Url, out var t)) _bbMp3[s.Url] = t = BbDownloadMp3(s.Url);
        _bbAudioTask = t; _bbAudioState = "loading the link…";
    }
    void BbLoadTrack(BbStation st)
    {
        var (fid, pid, sf) = st.Tracks[_bbTrack % st.Tracks.Count];
        AudioClip ac = null;
        try { if (new PPtr<AssetStudio.Object>(fid, pid, sf).TryGet(out var o)) ac = o as AudioClip; } catch { }
        if (ac == null) { _bbAudioState = "(track not found)"; return; }
        _bbAudioTask = FxClip(ac); _bbAudioState = $"loading {ac.m_Name}…";
    }
    void BbNextTrack()
    {
        if (_bbAudioFor == null) return;
        var st = BbStationOf(_bbAudioUrl);
        if (st != null && st.Tracks.Count > 0) { _bbTrack++; BbLoadTrack(st); }
        else if (_bbPlayer != null) _bbPlayer.Play();   // a downloaded link plays again
    }

    // mp3 links and mp3 streams: up to 24 MB / 25 s of data on a worker
    static Task<AudioStream> BbDownloadMp3(string url) => Task.Run<AudioStream>(async () =>
    {
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var resp = await BbHttp.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            string type = resp.Content.Headers.ContentType?.MediaType ?? "";
            bool mp3 = type.Contains("mpeg") || type.Contains("mp3") || url.Split('?')[0].EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
            if (!mp3) return null;
            bool stream = resp.Content.Headers.ContentLength == null;
            using var src = await resp.Content.ReadAsStreamAsync(cts.Token);
            var ms = new System.IO.MemoryStream(); var buf = new byte[65536];
            long cap = stream ? 3L << 20 : 24L << 20;
            try { int n; while (ms.Length < cap && (n = await src.ReadAsync(buf, cts.Token)) > 0) ms.Write(buf, 0, n); }
            catch (OperationCanceledException) { if (!stream || ms.Length < 65536) return null; }
            if (ms.Length < 4096) return null;
            var a = new AudioStreamMP3 { Data = ms.ToArray() };
            return a.GetLength() > 0 ? a : null;
        }
        catch { return null; }
    });

    void BbAudioTick(double dt)
    {
        // play mode: the nearest playing boombox within 45 m (checked twice a second)
        if (_playMode && !_bbAudioPreview && (_bbAudioPickT -= dt) <= 0)
        {
            _bbAudioPickT = 0.5;
            var me = _player != null ? _player.GlobalPosition : _cam.GlobalPosition;
            Inst best = null; float bd = 45f;
            foreach (var n in _sim)
            {
                if (n.Cls != "DeployableBoomBox" || !BbSimPlaying(n)) continue;
                var ins = BbInstOfNode(n); if (!InstAlive(ins)) continue;
                float d = ins.Node.GlobalPosition.DistanceTo(me); if (d < bd) { bd = d; best = ins; }
            }
            if (best != _bbAudioFor) { if (best == null) BbAudioStop(); else BbAudioStart(best, false); }
        }
        else if (!_playMode && _bbAudioFor != null && !_bbAudioPreview) BbAudioStop();
        if (_bbAudioFor == null) return;
        if (!InstAlive(_bbAudioFor)) { BbAudioStop(); return; }
        if (_bbPlayer != null && GodotObject.IsInstanceValid(_bbPlayer)) _bbPlayer.GlobalPosition = _bbAudioFor.Node.GlobalPosition + Vector3.Up * 0.3f;
        if (_bbAudioTask != null && _bbAudioTask.IsCompleted)
        {
            var a = _bbAudioTask.IsFaulted ? null : _bbAudioTask.Result;
            _bbAudioTask = null;
            if (a == null) { _bbAudioState = BbStationOf(_bbAudioUrl) != null ? "(this track cannot be played in the editor)" : "(not played in the editor: only reachable mp3 links / mp3 streams play here; the server plays it)"; return; }
            if (a is AudioStreamOggVorbis ogg) ogg.Loop = false;
            if (a is AudioStreamMP3 mp) mp.Loop = false;
            _bbPlayer.Stream = a; _bbPlayer.Play();
            _bbAudioState = $"♪ {(int)(a.GetLength() / 60)}:{(int)(a.GetLength() % 60):00}";
        }
    }

    void BbTick()
    {
        if (!IsInsideTree()) return;
        double dt = GetProcessDeltaTime();
        BbReachPoll();
        BbUiTick();
        BbLabelTick(dt);
        BbAudioTick(dt);
    }

    // ---------------------------------------------------------------- map data
    // Hook (WriteMapExtBlob)
    int BoomboxWriteXml(XElement root, Func<PrefabData, int> indexOf)
    {
        int n = 0;
        foreach (var s in _bbSets)
        {
            BbResolve(s);
            if (!InstAlive(s.I) || BbKind(s.I) != 1) continue;
            var pd = ExtSavedPd(s.I); int idx = indexOf(pd);
            if (idx < 0) continue;
            root.Add(new XElement("boombox", new XAttribute("id", pd.id), new XAttribute("index", idx), new XAttribute("x", F(pd.position.x)), new XAttribute("y", F(pd.position.y)), new XAttribute("z", F(pd.position.z)),
                new XAttribute("prefab", InstPath(s.I) ?? ""), new XAttribute("url", s.Url ?? ""), new XAttribute("name", BbStationOf(s.Url)?.Name ?? s.Name ?? ""), new XAttribute("vol", F(s.Vol)), new XAttribute("power", s.Always ? "always" : "io")));
            n++;
        }
        if (n > 0) GD.Print($"[boombox] wrote {n} boombox setting(s)");
        return n;
    }

    // Hook (LoadMapExt; byIndex = map index → placed instance)
    void BoomboxLoadXml(XElement root, Dictionary<int, Inst> byIndex)
    {
        _bbSets.Clear();
        var els = root?.Elements("boombox").ToList();
        if (els == null || els.Count == 0) return;
        int lost = 0;
        foreach (var e in els)
        {
            uint id = uint.TryParse((string)e.Attribute("id"), out var u) ? u : 0;
            int index = (int)PF(e.Attribute("index"), -1);
            var pos = new Vector3(PF(e.Attribute("x")), PF(e.Attribute("y")), PF(e.Attribute("z")));
            Inst hit = null;
            if (byIndex.TryGetValue(index, out var hi) && hi.Id == id && UnityPos(hi.Node).DistanceTo(pos) < 0.05f) hit = hi;
            else
            {
                float bd = ExtMatchTol;
                foreach (var c in instances) { if (!InstAlive(c) || c.Id != id) continue; float d = UnityPos(c.Node).DistanceTo(pos); if (d < bd) { bd = d; hit = c; } }
            }
            if (hit == null || _bbSets.Any(s => s.I == hit)) { lost++; continue; }
            string url = (string)e.Attribute("url") ?? "";
            _bbSets.Add(new BbSet { I = hit, Url = url, Name = BbStationOf(url) != null ? "" : (string)e.Attribute("name") ?? "", Vol = Mathf.Clamp(PF(e.Attribute("vol"), 1f), 0.2f, 1f), Always = (string)e.Attribute("power") == "always" });
        }
        GD.Print($"[boombox] loaded {_bbSets.Count} boombox setting(s){(lost > 0 ? $", {lost} lost (boombox not in the map)" : "")}");
    }

    // ---------------------------------------------------------------- co-op (item kind "boombox", one item)
    byte[] CoopBoomboxBytes()
    {
        if (_bbSets.Count == 0) return null;
        var root = new XElement("bbs");
        foreach (var s in _bbSets)
        {
            string net = s.I != null ? NetIdOf(s.I) : s.Net;
            if (net == null) continue;
            root.Add(new XElement("b", new XAttribute("n", net), new XAttribute("url", s.Url ?? ""), new XAttribute("name", s.Name ?? ""), new XAttribute("vol", F(s.Vol)), new XAttribute("always", s.Always ? 1 : 0)));
        }
        return Utf8(root.ToString(SaveOptions.DisableFormatting));
    }

    void CoopRebuildBoombox(List<CoopMerge> merged)
    {
        _bbSets.Clear();
        if (_bbInsp != null) _bbInsp.Sig = null; if (_bbWin != null) _bbWin.Sig = null;
        var m = merged.FirstOrDefault(); if (m == null) return;
        foreach (var e in XElement.Parse(Utf8s(m.D)).Elements("b"))
        {
            var s = new BbSet { Net = (string)e.Attribute("n"), Url = (string)e.Attribute("url") ?? "", Name = (string)e.Attribute("name") ?? "", Vol = PF(e.Attribute("vol"), 1f), Always = PF(e.Attribute("always")) != 0f };
            BbResolve(s);
            if (s.I != null) s.Net = null;
            _bbSets.Add(s);
        }
    }
}
