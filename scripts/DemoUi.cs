using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Demo windows: "Open Demo" (what the demo was recorded on + where the map comes from) and the Demo Player (timeline
// with event marks and the in / out range, transport + speed, camera, overlay toggles, player list, event list,
// Save as MP4).
public partial class Main
{
    // ------------------------------------------------------------------ Open Demo: map choice
    PanelContainer _demMapWin; VBoxContainer _demMapBox; FileDialog _demMapDlg; string _demMapDemPath;

    // the demo's custom map in the Rust client's downloaded-maps folder (maps/<name>_<crc>.map)
    string DemFindCachedMap(DemoHeaderInfo h)
    {
        string file = h.MapFileName;
        if (string.IsNullOrEmpty(file) || string.IsNullOrEmpty(ClientRoot)) return null;
        try
        {
            string dir = System.IO.Path.Combine(ClientRoot, "maps");
            if (!System.IO.Directory.Exists(dir)) return null;
            string stem = System.IO.Path.GetFileNameWithoutExtension(file);
            return System.IO.Directory.GetFiles(dir, "*.map").Select(System.IO.Path.GetFileName)
                .Where(f => f.Equals(file, StringComparison.OrdinalIgnoreCase) || f.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase))
                .Select(f => System.IO.Path.Combine(dir, f)).OrderByDescending(System.IO.File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        catch { return null; }
    }

    void DemShowMapDialog(string demPath, DemoHeaderInfo h)
    {
        _demMapDemPath = demPath;
        if (_demMapWin == null)
        {
            var vs = GetViewport().GetVisibleRect().Size;
            _demMapWin = new PanelContainer { Name = "DemoOpenWindow", Position = new Vector2(Mathf.Max(8, vs.X * 0.5f - 260), 90), Visible = false };
            _demMapBox = new VBoxContainer(); _demMapBox.AddThemeConstantOverride("separation", 6);
            _demMapWin.AddChild(_demMapBox);
            MakeFloating(_demMapWin, "Open Demo", 520, 0);
        }
        foreach (var c in _demMapBox.GetChildren()) c.QueueFree();
        var v = _demMapBox;
        void Line(string k, string val) { var hb = new HBoxContainer(); hb.AddChild(new Label { Text = k, CustomMinimumSize = new Vector2(120, 0) }); hb.AddChild(new Label { Text = val, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(370, 0) }); v.AddChild(hb); }
        Line("Demo", System.IO.Path.GetFileName(demPath));
        if (h.Recorded > DateTime.MinValue && h.Recorded.Year > 2000) Line("Recorded", h.Recorded.ToString("yyyy-MM-dd HH:mm"));
        Line("Length", DemTime(h.LengthMs));
        Line("Recorded player", h.LocalClient != 0 ? h.LocalClient.ToString() : "?");
        Line("Map", h.Procedural ? $"procedural, size {h.Size} m, seed {h.Seed}" : $"{h.MapFileName} ({h.Size} m)");
        if (!h.Procedural) Line("Map address", h.LevelUrl);
        if (h.Version != DemoFile.KnownVersion) Line("Format", $"version {h.Version} (this editor reads version {DemoFile.KnownVersion}; unknown parts are skipped)");
        v.AddChild(new HSeparator());
        var hint = new Label { Text = "Choose the map to play the demo on:", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        hint.AddThemeColorOverride("font_color", new Color(0.56f, 0.82f, 1f));
        v.AddChild(hint);
        Button B(string text, string tip, Action a, bool enabled = true)
        {
            var b = new Button { Text = text, TooltipText = tip ?? "", Disabled = !enabled, FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(0, 30), Alignment = HorizontalAlignment.Left, ClipText = true };
            b.Pressed += () => { _demMapWin.Visible = false; a(); };
            v.AddChild(b);
            return b;
        }
        string cached = DemFindCachedMap(h);
        if (cached != null) B(DemMapIsOpen(cached) ? $"Play on {System.IO.Path.GetFileName(cached)}  (already open)" : $"Open {System.IO.Path.GetFileName(cached)}  (found in the Rust maps folder)", cached,() => _ = DemoOpenWithMap(demPath, 1, cached));
        B("Choose a .map file…", h.Procedural ? "Any map; the size is checked against the demo." : $"The demo was recorded on {h.MapFileName}. Any map can be chosen; a different size is reported.", () => DemPickMap(demPath, h));
        bool procOk = h.Procedural && h.Size >= 1000 && h.Size <= 6000;
        B($"Generate the procedural map (size {h.Size}, seed {h.Seed})", procOk ? "Runs New Procedural Map with the demo's size and seed (the same generator as the server; takes a few minutes)."
            : h.Procedural ? "The procedural generator makes maps of 1000–6000 m." : "This demo was recorded on a custom map, not a procedural one.", () => _ = DemoOpenWithMap(demPath, 2, null), procOk);
        var useCur = B("Use the map that is open now", _world == null ? "No map is open." : $"Plays over {(string.IsNullOrEmpty(MapFile) ? "the open map" : System.IO.Path.GetFileName(MapFile))} ({_heightSize} m).", () => _ = DemoOpenWithMap(demPath, 0, null), _world != null);
        if (_world != null && h.Size != 0 && Math.Abs(_heightSize - (int)h.Size) > 1) useCur.Text += $"  — size differs ({_heightSize} m)";
        var cancel = new Button { Text = "Cancel", FocusMode = Control.FocusModeEnum.None };
        cancel.Pressed += () => { _demMapWin.Visible = false; _demLoadCts?.Cancel(); _demPendingHdr = null; };
        v.AddChild(cancel);
        _demMapWin.Visible = true; _demMapWin.MoveToFront();
    }

    void DemPickMap(string demPath, DemoHeaderInfo h)
    {
        if (_demMapDlg == null)
        {
            _demMapDlg = new FileDialog { ModeOverridesTitle = false, Title = "Map for the demo", Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Filters = new[] { "*.map ; Rust map" }, OkButtonText = "Open" };
            _demMapDlg.FileSelected += p => _ = DemoOpenWithMap(_demMapDemPath, 1, p);
            AddChild(_demMapDlg);
        }
        string dir = string.IsNullOrEmpty(ClientRoot) ? "" : System.IO.Path.Combine(ClientRoot, "maps");
        if (System.IO.Directory.Exists(dir)) _demMapDlg.CurrentDir = dir;
        _demMapDlg.PopupCentered(new Vector2I(900, 600));
    }

    // ------------------------------------------------------------------ Demo Player window
    PanelContainer _demWin; Control _demTl; Button _demFoldPlayers, _demFoldEvents; Label _demTimeLbl, _demNoteLbl, _demStatusLbl, _demWatchLbl; Button _demPlayBtn;
    OptionButton _demSpeedOpt, _demCamOpt, _demEvFilter; Tree _demPlayerTree, _demEvTree; HSlider _demDistSlider;
    readonly List<Action> _demRefresh = new(); bool _demSync; double _demUiNext;
    static readonly float[] DemSpeeds = { -4f, -2f, -1f, -0.5f, 0.1f, 0.25f, 0.5f, 1f, 2f, 4f, 8f, 16f };
    bool _demTlDrag;

    void DemShowWindow()
    {
        if (_demWin == null) DemBuildWindow();
        _demWin.Visible = true; _demWin.MoveToFront();
        DemRebuildLists();
        DemUiRefresh();
    }

    public void ToggleDemoWindow() { if (_dem == null) { DemoOpenFile(); return; } if (_demWin == null) DemBuildWindow(); _demWin.Visible = !_demWin.Visible; }

    void DemBuildWindow()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        // compact: 560 px wide, overlays / players / events fold away (remembered);
        // the title bar "–" rolls it up to a bar (WindowRollup.cs) without stopping playback
        _demWin = new PanelContainer { Name = "DemoPlayerWindow", Position = new Vector2(8, Mathf.Max(64, vs.Y - 300)), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 4);
        _demWin.AddChild(vb);
        MakeFloating(_demWin, "Demo Player", 560, 0);
        _demWin.VisibilityChanged += () => { if (!_demWin.Visible && _dem != null && !_demRecActive) DemoClose(); };

        _demNoteLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        vb.AddChild(_demNoteLbl);
        // timeline
        var th = new HBoxContainer();
        _demTl = new Control { CustomMinimumSize = new Vector2(300, 30), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Stop, TooltipText = "Click or drag to jump. Marks: red = kill / death, orange = hit, yellow = the watched player's shots, white = explosions." };
        _demTl.Draw += DemDrawTimeline;
        _demTl.GuiInput += DemTimelineInput;
        th.AddChild(_demTl);
        _demTimeLbl = new Label { CustomMinimumSize = new Vector2(132, 0), HorizontalAlignment = HorizontalAlignment.Right };
        th.AddChild(_demTimeLbl);
        vb.AddChild(th);
        // transport
        var tr = new HFlowContainer(); tr.AddThemeConstantOverride("h_separation", 3); tr.AddThemeConstantOverride("v_separation", 3);
        Button T(string text, string tip, Action a) { var b = new Button { Text = text, TooltipText = tip, FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(30, 28) }; b.Pressed += a; tr.AddChild(b); return b; }
        T("⏮", "To the start (or the In mark)", () => DemSeek(_dem?.In ?? 0));
        T("−5s", "Back 5 seconds", () => DemSeek((_dem?.Ms ?? 0) - 5000));
        T("◂", "One frame back (1/30 s)", () => DemStep(-1));
        _demPlayBtn = T("▶", "Play / pause", () => { if (_dem == null) return; if (!_dem.Playing && _dem.Ms >= _dem.Out - 1 && _dem.Speed > 0) DemSeek(_dem.In); _dem.Playing = !_dem.Playing; DemUiRefresh(); });
        _demPlayBtn.CustomMinimumSize = new Vector2(46, 28);
        T("▸", "One frame forward (1/30 s)", () => DemStep(1));
        T("+5s", "Forward 5 seconds", () => DemSeek((_dem?.Ms ?? 0) + 5000));
        T("⏭", "To the end (or the Out mark)", () => DemSeek(_dem?.Out ?? 0));
        _demSpeedOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Playback speed; negative plays backwards." };
        foreach (var sp in DemSpeeds) _demSpeedOpt.AddItem(sp < 0 ? $"◂ {-sp:0.##}×" : $"{sp:0.##}×");
        _demSpeedOpt.ItemSelected += ix => { if (_demSync || _dem == null) return; _dem.Speed = DemSpeeds[ix]; };
        tr.AddChild(_demSpeedOpt);
        var loop = new CheckBox { Text = "Loop", FocusMode = Control.FocusModeEnum.None, TooltipText = "Play the In–Out range over and over." };
        loop.Toggled += on => { if (_dem != null) _dem.Loop = on; };
        _demRefresh.Add(() => loop.SetPressedNoSignal(_dem?.Loop ?? false));
        tr.AddChild(loop);
        tr.AddChild(new Control { CustomMinimumSize = new Vector2(6, 0) });
        T("In", "Set the range start (In) here — the MP4 export and Loop use the range", () => { if (_dem == null) return; _dem.In = (int)Math.Min(_dem.Ms, _dem.Out - 100); DemUiRefresh(); }).CustomMinimumSize = new Vector2(34, 28);
        T("Out", "Set the range end (Out) here", () => { if (_dem == null) return; _dem.Out = (int)Math.Max(_dem.Ms, _dem.In + 100); DemUiRefresh(); }).CustomMinimumSize = new Vector2(38, 28);
        T("✕", "Clear the range (whole demo)", () => { if (_dem == null) return; _dem.In = 0; _dem.Out = _dem.D.DurationMs; DemUiRefresh(); });
        vb.AddChild(tr);
        // camera + overlays
        var ch = new HBoxContainer(); ch.AddThemeConstantOverride("separation", 6);
        ch.AddChild(new Label { Text = "Camera" });
        _demCamOpt = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Free: fly the editor camera. Follow: behind the watched player (right-drag orbits). First person: their eyes and view. Barrel: from the weapon along the aim. Bullet: follows the player's next bullet or rocket to where it lands, then back." };
        foreach (var n in DemCamNames) _demCamOpt.AddItem(n);
        _demCamOpt.ItemSelected += ix => { if (!_demSync) DemSetCam((int)ix); };
        ch.AddChild(_demCamOpt);
        ch.AddChild(new Label { Text = "Dist.", TooltipText = "Follow camera distance" });
        _demDistSlider = new HSlider { MinValue = 1.5, MaxValue = 25, Step = 0.5, CustomMinimumSize = new Vector2(80, 0), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, TooltipText = "Follow camera distance" };
        _demDistSlider.ValueChanged += x => { if (!_demSync && _dem != null) _dem.FollowDist = (float)x; };
        ch.AddChild(_demDistSlider);
        _demWatchLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _demWatchLbl.AddThemeColorOverride("font_color", DemColWatch);
        vb.AddChild(ch);
        vb.AddChild(_demWatchLbl);   // its own line: the name, health and weapon were cut off
        var oh = new HFlowContainer(); oh.AddThemeConstantOverride("h_separation", 10);
        var folds = new HBoxContainer(); folds.AddThemeConstantOverride("separation", 2);
        vb.AddChild(folds);
        void Tog(string text, string tip, Func<DemSession, bool> get, Action<DemSession, bool> set)
        {
            var c = new CheckBox { Text = text, TooltipText = tip, FocusMode = Control.FocusModeEnum.None };
            c.Toggled += on => { if (_demSync || _dem == null) return; set(_dem, on); _demVisKey = _demAimKey = long.MinValue; };
            _demRefresh.Add(() => c.SetPressedNoSignal(_dem != null && get(_dem)));
            oh.AddChild(c);
        }
        Tog("Aim pointers", "A line from each player's eyes along their view, with a dot where it hits.", s => s.Aim, (s, on) => s.Aim = on);
        Tog("Boxes", "A wireframe box around every player.", s => s.Wire, (s, on) => s.Wire = on);
        Tog("Labels", "Names over players, NPCs and things. Which ones and up to what distance: View ▸ Overlays ▸ Relay / Demo Player Labels, Preferences ▸ General.", s => s.Labels, (s, on) => s.Labels = on);
        { var lb = new Button { Text = "Labels…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Which labels are shown and up to what distance." }; lb.Pressed += DemLabelOpenSettings; oh.AddChild(lb); }   // DemoLabels.cs
        Tog("Visibility colours", "Green = the watched player can see them, red = something is in the way (line of sight from the watched player's eyes), blue = the watched player.", s => s.VisColors, (s, on) => s.VisColors = on);
        Tog("Terrain blocks sight", "Count the terrain in the line-of-sight test (off by itself when the map does not match the demo).", s => s.TerrainLos, (s, on) => s.TerrainLos = on);
        Tog("Bullets", "Bullet tracers and impacts, rocket / cannon ball trails.", s => s.Bullets, (s, on) => s.Bullets = on);
        Tog("NPCs", "Show scientists and other NPC players.", s => s.ShowNpcs, (s, on) => { s.ShowNpcs = on; DemRebuildLists(); });
        Tog("Trees / ores", "Show trees, ores and collectables the server spawned.", s => s.ShowResources, (s, on) => s.ShowResources = on);
        Tog("Slow motion bullets", "The bullet camera slows the playback while a bullet flies.", s => s.SlowMo, (s, on) => s.SlowMo = on);
        vb.AddChild(oh);
        folds.AddChild(FoldHeader(_demWin, "demo.overlays", () => "Overlays", oh, false));
        // players, events: each folds away
        var pv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _demPlayerTree = new Tree { Columns = 5, ColumnTitlesVisible = true, HideRoot = true, SelectMode = Tree.SelectModeEnum.Row, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 150), TooltipText = "Click a player to watch them." };
        string[] pc = { "Player", "SteamID", "Team", "HP", "K / D  hits / shots" };
        for (int i = 0; i < pc.Length; i++) { _demPlayerTree.SetColumnTitle(i, pc[i]); _demPlayerTree.SetColumnExpand(i, i == 0); _demPlayerTree.SetColumnCustomMinimumWidth(i, i switch { 0 => 90, 1 => 140, 2 => 36, 3 => 48, _ => 92 }); }
        _demPlayerTree.ItemSelected += () => { if (_demSync) return; var it = _demPlayerTree.GetSelected(); if (it != null) { DemWatch((int)it.GetMetadata(0)); if (_dem != null && _dem.Cam == DemCamFree) { } } };
        pv.AddChild(_demPlayerTree);
        vb.AddChild(pv);
        folds.AddChild(_demFoldPlayers = FoldHeader(_demWin, "demo.players", () => _dem == null ? "Players" : $"Players ({_dem.D.Players.Count(p => _dem.ShowNpcs || !p.Npc)})", pv, false));
        var ev = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        var eh = new HBoxContainer();
        eh.AddChild(new Label { Text = "Click an event to jump there", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _demEvFilter = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (var f in new[] { "Kills, deaths, hits", "All combat (+ shots)", "Everything", "Watched player only" }) _demEvFilter.AddItem(f);
        _demEvFilter.ItemSelected += _ => DemRebuildLists();
        eh.AddChild(_demEvFilter);
        ev.AddChild(eh);
        _demEvTree = new Tree { Columns = 3, ColumnTitlesVisible = true, HideRoot = true, SelectMode = Tree.SelectModeEnum.Row, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 150) };
        _demEvTree.SetColumnTitle(0, "Time"); _demEvTree.SetColumnTitle(1, "Event"); _demEvTree.SetColumnTitle(2, "");
        _demEvTree.SetColumnExpand(0, false); _demEvTree.SetColumnCustomMinimumWidth(0, 78); _demEvTree.SetColumnExpand(2, false); _demEvTree.SetColumnCustomMinimumWidth(2, 56);
        _demEvTree.ItemSelected += () => { if (_demSync) return; var it = _demEvTree.GetSelected(); if (it != null) DemJumpEvent((int)it.GetMetadata(0)); };
        ev.AddChild(_demEvTree);
        vb.AddChild(ev);
        folds.AddChild(_demFoldEvents = FoldHeader(_demWin, "demo.events", () => _dem == null ? "Events" : $"Events ({_demEvTree.GetRoot()?.GetChildCount() ?? 0})", ev, false));
        // export + status
        var bh = new HBoxContainer(); bh.AddThemeConstantOverride("separation", 8);
        var mp4 = new Button { Text = "● Save MP4…", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(0, 28), TooltipText = "Renders the In–Out range with the current camera and overlays at the video size / frame rate (Cinematic Mode ▸ Video settings) and saves an MP4." };
        mp4.AddThemeColorOverride("font_color", new Color(1f, 0.55f, 0.5f));
        mp4.Pressed += DemShowExport;   // DemoRecord.cs
        bh.AddChild(mp4);
        var web = new Button { Text = "Web View…", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(0, 28), TooltipText = "Save the demo as a 3D web page that plays it back around one player (WebDemoExport.cs)." };
        web.Pressed += OpenWebDemoExport;
        bh.AddChild(web);
        _demStatusLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        _demStatusLbl.AddThemeColorOverride("font_color", new Color(0.7f, 0.75f, 0.82f));
        bh.AddChild(_demStatusLbl);
        var close = new Button { Text = "Close Demo", FocusMode = Control.FocusModeEnum.None, TooltipText = "Stops the playback and removes the demo (the – on the title bar only rolls the window up)." };
        close.Pressed += () => DemoClose();
        bh.AddChild(close);
        vb.AddChild(bh);
    }

    void DemUiRefresh()
    {
        if (_demWin == null || _dem == null) return;
        _demSync = true;
        try
        {
            var s = _dem;
            _demNoteLbl.Text = $"{System.IO.Path.GetFileName(s.Path)} · {DemTime(s.D.DurationMs)} · {s.D.Players.Count(p => !p.Npc)} players, {s.D.Players.Count(p => p.Npc)} NPCs · {s.D.Shots.Count} bullets{(s.MapMatches ? "" : "\n" + s.MapNote)}";
            _demNoteLbl.TooltipText = s.MapNote;
            _demNoteLbl.AddThemeColorOverride("font_color", s.MapMatches ? new Color(0.75f, 0.82f, 0.92f) : new Color(1f, 0.72f, 0.35f));
            _demSpeedOpt.Select(Math.Max(0, Array.IndexOf(DemSpeeds, s.Speed)));
            _demCamOpt.Select(s.Cam);
            _demDistSlider.Value = s.FollowDist;
            _demPlayBtn.Text = s.Playing ? "⏸" : "▶";
            foreach (var a in _demRefresh) a();
        }
        finally { _demSync = false; }
        _demTl?.QueueRedraw();
    }

    void DemUiTick()
    {
        if (_demWin == null || !_demWin.Visible || _dem == null) return;
        var s = _dem;
        _demTimeLbl.Text = $"{DemTime(s.Ms)} / {DemTime(s.D.DurationMs)}";
        _demPlayBtn.Text = s.Playing ? "⏸" : "▶";
        _demTl.QueueRedraw();
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _demUiNext) return;
        _demUiNext = now + 0.25;
        var w = s.Watch >= 0 ? s.D.Players[s.Watch] : null;
        int t = (int)s.Ms;
        _demWatchLbl.Text = w == null ? "  (no player watched)" : $"  Watching {w.Name}  ♥ {Mathf.CeilToInt(w.Health.At(t, 0))}  {DemHeldName(w, t)}";
        int seen = _demSeen.Count(kv => kv.Value), hidden = _demSeen.Count - seen;
        float slow = DemSlowMoFactor();
        _demStatusLbl.Text = $"{s.Alive.Count} entities in view, {s.BuiltModels} models, {s.BuiltAvatars} avatars · line of sight: {DemoVisibilityName}{(s.Watch >= 0 && s.VisColors ? $" — {seen} seen, {hidden} hidden" : "")}{(slow < 1f ? $" · slow motion {slow:0.##}×" : "")}";
        // player rows: health / team / score
        for (var it = _demPlayerTree.GetRoot()?.GetFirstChild(); it != null; it = it.GetNext())
        {
            var p = s.D.Players[(int)it.GetMetadata(0)];
            bool alive = p.Ent.Alive(t);
            it.SetText(3, alive ? (p.IsDead(t) ? "dead" : $"{Mathf.CeilToInt(p.Health.At(t, 0))}") : "—");
            ulong team = p.Team.At(t, 0); it.SetText(2, team == 0 ? "" : team.ToString());
            var col = !alive ? new Color(0.5f, 0.5f, 0.55f) : p.Ix == s.Watch ? DemColWatch : _demSeen.TryGetValue(p.Ix, out bool sn) && s.VisColors ? (sn ? DemColSeen : DemColHidden) : new Color(0.9f, 0.9f, 0.9f);
            for (int c = 0; c < 5; c++) it.SetCustomColor(c, col);
        }
    }

    void DemRebuildLists()
    {
        if (_demWin == null || _dem == null) return;
        var s = _dem; var d = s.D;
        _demSync = true;
        try
        {
            _demPlayerTree.Clear();
            var root = _demPlayerTree.CreateItem();
            foreach (var p in d.Players.Where(p => s.ShowNpcs || !p.Npc || p.Ix == s.Watch).OrderBy(p => p.Npc).ThenBy(p => p.Local ? 0 : 1).ThenByDescending(p => p.Kills + p.Hits))
            {
                var it = _demPlayerTree.CreateItem(root);
                it.SetText(0, p.Name + (p.Local ? "  (recorded)" : ""));
                it.SetText(1, p.Npc ? "NPC" : p.SteamId.ToString());
                it.SetText(4, $"{p.Kills}/{p.Deaths}  {p.Hits}/{p.Shots}");
                it.SetTooltipText(0, $"{p.Name}\nSteamID {p.SteamId}\nKills {p.Kills}, deaths {p.Deaths}, hits {p.Hits} ({p.Headshots} headshots) from {p.Shots} shots, hit {p.HitsTaken} times");
                it.SetMetadata(0, p.Ix);
                if (p.Ix == s.Watch) it.Select(0);
            }
            _demEvTree.Clear();
            var er = _demEvTree.CreateItem();
            int f = _demEvFilter.Selected;
            int n = 0;
            for (int i = 0; i < d.Events.Count && n < 4000; i++)
            {
                var e = d.Events[i];
                bool combat = e.Type is DemEv.Kill or DemEv.Death or DemEv.Hit or DemEv.Headshot or DemEv.Wounded or DemEv.Damaged or DemEv.Explosion or DemEv.Respawn;
                bool keep = f switch { 0 => e.Type is DemEv.Kill or DemEv.Death or DemEv.Hit or DemEv.Headshot or DemEv.Wounded, 1 => combat || e.Type is DemEv.Shot or DemEv.Attack, 3 => s.Watch >= 0 && (e.Player == s.Watch || e.Other == s.Watch), _ => true };
                if (!keep) continue;
                if (!s.ShowNpcs && (e.Player < 0 || d.Players[e.Player].Npc) && (e.Other < 0 || d.Players[e.Other].Npc) && e.Type is not DemEv.Explosion) continue;
                var it = _demEvTree.CreateItem(er);
                it.SetText(0, DemTime(e.T));
                it.SetText(1, DemEventText(e));
                it.SetMetadata(0, i);
                var col = e.Type switch { DemEv.Kill or DemEv.Death => new Color(1f, 0.45f, 0.4f), DemEv.Headshot => new Color(1f, 0.6f, 0.3f), DemEv.Hit => new Color(1f, 0.78f, 0.45f), DemEv.Shot => new Color(0.85f, 0.85f, 0.6f), DemEv.Damaged or DemEv.Wounded => new Color(0.95f, 0.6f, 0.75f), _ => new Color(0.75f, 0.8f, 0.88f) };
                it.SetCustomColor(1, col);
                n++;
            }
        }
        finally { _demSync = false; }
        FoldRetitle(_demFoldPlayers); FoldRetitle(_demFoldEvents);
    }

    string DemEventText(DemEvent e)
    {
        var d = _dem.D;
        string P(int i) => i >= 0 && i < d.Players.Count ? d.Players[i].Name : "?";
        return e.Type switch
        {
            DemEv.Shot => $"{P(e.Player)} fired {e.Text}",
            DemEv.Hit => $"{P(e.Player)} hit {(e.Other >= 0 ? P(e.Other) : e.Text)}{(e.Other >= 0 && e.Text.Length > 0 ? $" ({e.Text})" : "")}",
            DemEv.Headshot => $"{P(e.Player)} headshot {P(e.Other)} ({e.Text})",
            DemEv.Kill => $"{P(e.Player)} {e.Text}",
            DemEv.Death => $"{P(e.Player)} {e.Text}",
            DemEv.Explosion => $"Explosion {e.Text}{(e.Player >= 0 ? $" ({P(e.Player)})" : "")}",
            DemEv.Attack => $"{P(e.Player)} attacked ({e.Text})",
            DemEv.Damaged => $"{P(e.Player)} {e.Text}",
            DemEv.Wounded => $"{P(e.Player)} wounded",
            DemEv.Respawn => $"{P(e.Player)} respawned",
            DemEv.Appear => $"{P(e.Player)} came into view",
            DemEv.Leave => $"{P(e.Player)} {e.Text}",
            _ => e.Text,
        };
    }

    void DemJumpEvent(int i)
    {
        if (_dem == null || i < 0 || i >= _dem.D.Events.Count) return;
        var e = _dem.D.Events[i];
        int who = e.Type is DemEv.Death or DemEv.Damaged or DemEv.Wounded ? e.Player : e.Player >= 0 ? e.Player : e.Other;
        if (who >= 0 && who != _dem.Watch) { _dem.Watch = who; DemCamBlendStart(); }
        DemSeek(Math.Max(0, e.T - (e.Type is DemEv.Shot ? 300 : 2000)));
        if (_dem.Cam == DemCamFree) FocusEntity(DG(e.Pos), 12f);
        DemUiRefresh();
    }

    // ------------------------------------------------------------------ timeline
    void DemDrawTimeline()
    {
        var c = _demTl; var s = _dem;
        var sz = c.Size;
        c.DrawRect(new Rect2(0, 0, sz.X, sz.Y), new Color(0.08f, 0.09f, 0.12f));
        if (s == null) return;
        float dur = Mathf.Max(1, s.D.DurationMs);
        float X(double ms) => (float)(ms / dur) * sz.X;
        // range
        c.DrawRect(new Rect2(X(s.In), 0, Mathf.Max(1, X(s.Out) - X(s.In)), sz.Y), new Color(0.2f, 0.32f, 0.5f, 0.35f));
        // minute ticks
        for (int m = 60000; m < dur; m += 60000) c.DrawLine(new Vector2(X(m), sz.Y - 6), new Vector2(X(m), sz.Y), new Color(1, 1, 1, 0.3f));
        foreach (var e in s.D.Events)
        {
            Color col; float h;
            switch (e.Type)
            {
                case DemEv.Kill: case DemEv.Death: col = new Color(1f, 0.25f, 0.2f); h = 1f; break;
                case DemEv.Hit: case DemEv.Headshot: col = new Color(1f, 0.62f, 0.25f); h = 0.7f; break;
                case DemEv.Shot when e.Player == s.Watch: col = new Color(1f, 0.92f, 0.4f, 0.6f); h = 0.4f; break;
                case DemEv.Explosion: col = new Color(1f, 1f, 1f, 0.6f); h = 0.55f; break;
                default: continue;
            }
            if (!s.ShowNpcs && e.Type != DemEv.Explosion && (e.Player < 0 || s.D.Players[e.Player].Npc) && (e.Other < 0 || s.D.Players[e.Other].Npc)) continue;
            float x = X(e.T);
            c.DrawLine(new Vector2(x, sz.Y * (1f - h)), new Vector2(x, sz.Y), col, 1f);
        }
        float px = X(s.Ms);
        c.DrawRect(new Rect2(px - 1.5f, 0, 3, sz.Y), new Color(0.35f, 0.85f, 1f));
        c.DrawLine(new Vector2(X(s.In), 0), new Vector2(X(s.In), sz.Y), new Color(0.5f, 0.75f, 1f), 2f);
        c.DrawLine(new Vector2(X(s.Out), 0), new Vector2(X(s.Out), sz.Y), new Color(0.5f, 0.75f, 1f), 2f);
    }

    void DemTimelineInput(InputEvent ev)
    {
        if (_dem == null) return;
        if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            _demTlDrag = mb.Pressed;
            if (mb.Pressed) DemSeek(mb.Position.X / Mathf.Max(1, _demTl.Size.X) * _dem.D.DurationMs);
        }
        else if (ev is InputEventMouseMotion mm && _demTlDrag) DemSeek(Mathf.Clamp(mm.Position.X / Mathf.Max(1, _demTl.Size.X), 0f, 1f) * _dem.D.DurationMs);
    }
}
