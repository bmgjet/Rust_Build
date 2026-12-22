using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Demo Player ▸ Web View… (and File ▸ Export ▸ Web View of Demo): the open demo's In–Out range (or a chosen range) as one
// .html page that plays it back around one player, for a website (WebPrefabExport.cs does the meshes, textures, size fit):
//   • the playback is stepped at the sample rate (5–20 a second) with the demo player itself (DemUpdate, all models
//     built): every model's transform per sample — the ones that never move or vanish become the static world with the
//     map prefabs and ground of the area, the others (vehicles, doors, held items, things built or destroyed) parts on
//     the timeline; the players near the followed one as their real skinned avatars (Skeleton3D poses per sample);
//   • the followed players' eyes and view angles per sample, and the shots (tracers) in the range;
//   • the page: play / pause / scrub / speed, which player to follow, third person (orbit round them), first person
//     (their own view) and free look (the camera stays attached to the player: it moves with them, WASD and the mouse
//     move and turn it round them); it turns round the player by itself until the viewer takes control.
public partial class Main
{
    string _wdLast;
    PanelContainer _wdPanel; OptionButton _wdPlayer, _wdRate, _wdRadius, _wdDetail; SpinBox _wdFrom, _wdTo; HSlider _wdSize; Label _wdSizeLbl, _wdStatus; CheckBox _wdShots, _wdNormals;
    FileDialog _wdDlg;
    static readonly int[] WdRates = { 5, 10, 15, 20 }; static readonly float[] WdRadii = { 40f, 100f, 250f, 100000f };

    void OpenWebDemoExport()
    {
        if (_dem == null) { Notify("Open a demo first (File ▸ Open Demo…)", LogWarn); return; }
        if (_wdPanel == null) WdBuildPanel();
        WdFill();
        _wdPanel.Visible = true; _wdPanel.MoveToFront();
    }

    void WdBuildPanel()
    {
        _wdPanel = new PanelContainer { Name = "WebDemoExport", Visible = false };
        var vs = GetViewport().GetVisibleRect().Size;
        _wdPanel.Position = new Vector2(Mathf.Max(0, vs.X * 0.5f - 230), 110);
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        Label L(string t, float a = 1f) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0) }; if (a < 1f) l.Modulate = new Color(1, 1, 1, a); return l; }
        v.AddChild(L("The demo as a 3D web page that plays it back around one player: third person, first person (their own view) and free look that stays with them. The world around their path, the players near them as their own models, vehicles, doors and shots.", 0.8f));
        HBoxContainer Row(string t, Control c, string tip) { var r = new HBoxContainer(); r.AddChild(new Label { Text = t, CustomMinimumSize = new Vector2(130, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; c.TooltipText = tip; r.AddChild(c); return r; }
        _wdPlayer = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        v.AddChild(Row("Follow", _wdPlayer, "The player the page follows (the camera stays with them); the page can switch to the other exported players too."));
        var tr = new HBoxContainer();
        _wdFrom = new SpinBox { MinValue = 0, MaxValue = 100000, Step = 0.5, Suffix = "s", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _wdTo = new SpinBox { MinValue = 0, MaxValue = 100000, Step = 0.5, Suffix = "s", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        tr.AddChild(_wdFrom); tr.AddChild(new Label { Text = " to " }); tr.AddChild(_wdTo);
        var useIo = new Button { Text = "In–Out", FocusMode = Control.FocusModeEnum.None, TooltipText = "The Demo Player's In–Out range" };
        useIo.Pressed += () => { if (_dem != null) { _wdFrom.Value = _dem.In / 1000.0; _wdTo.Value = Math.Max(_dem.In + 1000, _dem.Out) / 1000.0; } };
        tr.AddChild(useIo);
        v.AddChild(Row("Time", tr, "Part of the demo to export (seconds from its start). Longer ranges make bigger pages."));
        _wdRate = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        foreach (int r in WdRates) _wdRate.AddItem($"{r} a second");
        _wdRate.Selected = 1;
        v.AddChild(Row("Samples", _wdRate, "How often positions and poses are stored; the page moves smoothly between them. Fewer = smaller."));
        _wdRadius = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _wdRadius.AddItem("within 40 m"); _wdRadius.AddItem("within 100 m"); _wdRadius.AddItem("within 250 m"); _wdRadius.AddItem("all in the demo"); _wdRadius.Selected = 1;
        v.AddChild(Row("Other players", _wdRadius, "Players who come this close to the followed one are exported too (as their own avatars)."));
        var sr = new HBoxContainer();
        _wdSize = new HSlider { MinValue = 1, MaxValue = 20, Step = 0.5, Value = 20, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0) };
        _wdSizeLbl = new Label { Text = "20 MB", CustomMinimumSize = new Vector2(50, 0) };
        _wdSize.ValueChanged += x => _wdSizeLbl.Text = $"{x:0.#} MB";
        sr.AddChild(_wdSize); sr.AddChild(_wdSizeLbl);
        v.AddChild(Row("Size limit", sr, "The page is made to fit this: textures smaller first, then less detail."));
        _wdDetail = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _wdDetail.AddItem("Full"); _wdDetail.AddItem("High"); _wdDetail.AddItem("Medium"); _wdDetail.AddItem("Low"); _wdDetail.Selected = 1;
        v.AddChild(Row("Model detail", _wdDetail, "Level of detail of the world's meshes."));
        _wdShots = new CheckBox { Text = "Shots (tracers)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None }; v.AddChild(_wdShots);
        _wdNormals = new CheckBox { Text = "Normal maps", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None }; v.AddChild(_wdNormals);
        _wdStatus = L("", 0.75f); v.AddChild(_wdStatus);
        var bx = new HBoxContainer(); bx.AddThemeConstantOverride("separation", 6);
        var b = new Button { Text = "Export…", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        b.Pressed += WdExportDialog;
        bx.AddChild(b); bx.AddChild(WebEmbedButton(() => _wdLast));
        v.AddChild(bx);
        _wdPanel.AddChild(v);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_wdPanel);
        MakeFloating(_wdPanel, "Export Web View of Demo (3D HTML)", 460, 0);
    }

    void WdFill()
    {
        var d = _dem.D;
        _wdPlayer.Clear();
        foreach (var p in d.Players) _wdPlayer.AddItem($"{(string.IsNullOrEmpty(p.Name) ? (p.Npc ? "NPC" : "player") : p.Name)}{(p.Local ? " (recorded)" : "")}{(p.Npc ? " · NPC" : "")}", p.Ix);
        int w = _dem.Watch >= 0 ? _dem.Watch : d.LocalPlayer?.Ix ?? 0;
        for (int i = 0; i < _wdPlayer.ItemCount; i++) if (_wdPlayer.GetItemId(i) == w) _wdPlayer.Selected = i;
        _wdFrom.MaxValue = _wdTo.MaxValue = d.DurationMs / 1000.0;
        _wdFrom.Value = _dem.In / 1000.0; _wdTo.Value = Math.Max(_dem.In + 1000, _dem.Out) / 1000.0;
        if (_wdTo.Value - _wdFrom.Value > 120) _wdTo.Value = _wdFrom.Value + 60;   // a minute to start with
    }

    void WdExportDialog()
    {
        if (_dem == null) return;
        if (_wdDlg == null)
        {
            _wdDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export web view of the demo (HTML)", OkButtonText = "Export", Filters = new[] { "*.html ; Web page" } };
            _wdDlg.FileSelected += f => WdExportUi(f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? f : f + ".html");
            AddChild(_wdDlg);
        }
        _wdDlg.CurrentFile = System.IO.Path.GetFileNameWithoutExtension(_dem.Path ?? "demo") + "_3d.html";
        _wdDlg.PopupCenteredRatio(0.7f);
    }

    async void WdExportUi(string path)
    {
        if (_dem == null || BusyActive) return;
        var bz = BusyBegin("Exporting web view of the demo", cancellable: true);
        string r;
        try
        {
            int pl = _wdPlayer.GetSelectedId();
            r = await WdExport(path, pl, (int)(_wdFrom.Value * 1000), (int)(_wdTo.Value * 1000), WdRates[Mathf.Clamp(_wdRate.Selected, 0, 3)], WdRadii[Mathf.Clamp(_wdRadius.Selected, 0, 3)],
                (float)_wdSize.Value, Mathf.Clamp(_wdDetail.Selected, 0, 3), _wdNormals.ButtonPressed, _wdShots.ButtonPressed, bz.Token, (f, s) => BusyReport(bz, f, s));
        }
        catch (OperationCanceledException) { r = "export cancelled"; }
        catch (Exception e) { r = "export failed: " + e.Message; GD.PrintErr(e); }
        finally { BusyEnd(bz); }
        if (r.StartsWith("saved")) _wdLast = path;
        if (_wdStatus != null) _wdStatus.Text = r;
        Notify(r, r.StartsWith("saved") ? LogNotice : LogWarn);
        GD.Print("[webdemo] " + r);
    }

    static bool WdSame(Transform3D a, Transform3D b) => a.Origin.DistanceTo(b.Origin) < 0.01f && (a.Basis.X - b.Basis.X).Length() < 0.01f && (a.Basis.Y - b.Basis.Y).Length() < 0.01f && (a.Basis.Z - b.Basis.Z).Length() < 0.01f;
    static readonly Transform3D WdHidden = new(new Basis(Vector3.Zero, Vector3.Zero, Vector3.Zero), Vector3.Zero);

    List<Node3D> _wdKeepHeld;   // items players put away during the range (else gone with DemHeldSet)
    /// <summary>Writes the web view of the demo range around one player. Returns "saved …" or why not.</summary>
    async Task<string> WdExport(string path, int follow, int t0, int t1, int rate, float radius, float limitMb, int detail, bool normals, bool shots, System.Threading.CancellationToken ct, Action<float, string> report)
    {
        var s = _dem; if (s == null) return "no demo";
        var d = s.D;
        var tp = d.Players.FirstOrDefault(p => p.Ix == follow);
        if (tp == null) return "no such player";
        t0 = Math.Clamp(t0, 0, d.DurationMs); t1 = Math.Clamp(t1, t0 + 200, d.DurationMs);
        int S = Math.Max(2, (int)Math.Floor((t1 - t0) / 1000.0 * rate) + 1);
        double step = 1000.0 / rate;
        double ms0 = s.Ms; bool play0 = s.Playing; int watch0 = s.Watch;
        s.Playing = false; s.Watch = tp.Ix; _wdKeepHeld = new List<Node3D>();
        try
        {
            // the followed player's path and the players near them
            Aabb? pathBox = null; var near = new HashSet<int> { tp.Ix };
            for (double ms = t0; ms <= t1; ms += 250)
            {
                if (!tp.Ent.Alive((int)ms)) continue;
                var f = DemPlayerPos(tp, ms, out bool ok); if (!ok) continue;
                pathBox = pathBox is Aabb pb ? pb.Expand(f) : new Aabb(f, Vector3.Zero);
                foreach (var p in d.Players)
                    if (!near.Contains(p.Ix) && DemPlayerShown(p, (int)ms) && DemPlayerPos(p, ms, out bool ok2) is var g && ok2 && g.DistanceTo(f) < radius) near.Add(p.Ix);
            }
            if (pathBox == null) return "the player is not in the demo in that time range";
            var area = pathBox.Value.Grow(60f);
            if (area.Size.X > 1600f || area.Size.Z > 1600f) return $"the player travels {Mathf.Max(area.Size.X, area.Size.Z):0} m in that range: choose a shorter time range (at most about 1.5 km of travel)";
            var players = d.Players.Where(p => near.Contains(p.Ix)).ToList();
            // step the playback: every model's transform, the avatars' skeletons, eyes
            var vizSamples = new Dictionary<Node3D, Transform3D[]>();
            var rigOfPlayer = new Dictionary<int, WpRigSrc>(); var heldSamples = new Dictionary<Node3D, Transform3D[]>();
            var eyes = players.ToDictionary(p => p.Ix, _ => new float[S * 6]);
            for (int k = 0; k < S; k++)
            {
                ct.ThrowIfCancellationRequested();
                double ms = Math.Min(t1, t0 + k * step);
                s.Ms = ms;
                if (k == 0) for (int w = 0; w < 6; w++) DemUpdate(0f, false);
                else DemUpdate((float)(step / 1000.0), false);
                foreach (var (ix, v) in s.Viz)
                {
                    if (v.Empty || v.Node == null || !IsInstanceValid(v.Node)) continue;
                    var o = v.Node.GlobalPosition;
                    if (!vizSamples.TryGetValue(v.Node, out var arr)) { if (!area.Grow(20f).HasPoint(o)) continue; vizSamples[v.Node] = arr = Enumerable.Repeat(WdHidden, S).ToArray(); }
                    arr[k] = v.Node.Visible && s.AliveSet.Contains(ix) ? v.Node.GlobalTransform : WdHidden;
                }
                foreach (var p in players)
                {
                    var e = eyes[p.Ix];
                    bool shown = DemPlayerShown(p, (int)ms);
                    var eye = DemEye(p, ms, out bool ok); var ang = DemViewAngles(p, ms);
                    e[k * 6] = eye.X; e[k * 6 + 1] = eye.Y; e[k * 6 + 2] = eye.Z; e[k * 6 + 3] = -Mathf.DegToRad(ang.Y); e[k * 6 + 4] = -Mathf.DegToRad(ang.X); e[k * 6 + 5] = shown && ok ? 1 : 0;
                    if (!s.Avs.TryGetValue(p.Ix, out var av) || av?.A?.Skel == null || !IsInstanceValid(av.A.Skel)) continue;
                    var sk = av.A.Skel;
                    if (!rigOfPlayer.TryGetValue(p.Ix, out var rg))
                    {
                        rg = new WpRigSrc { Skel = sk, Bones = Enumerable.Range(0, sk.GetBoneCount()).ToArray(), Parents = Enumerable.Range(0, sk.GetBoneCount()).Select(b => sk.GetBoneParent(b)).ToArray() };
                        for (int q = 0; q < k; q++) { rg.Root.Add(Transform3D.Identity); rg.Pose.Add(new Transform3D[rg.Bones.Length]); rg.Vis.Add(false); for (int b = 0; b < rg.Bones.Length; b++) rg.Pose[q][b] = Transform3D.Identity; }
                        rigOfPlayer[p.Ix] = rg;
                    }
                    bool vis = shown && av.A.Root.Visible && sk.GetBoneCount() == rg.Bones.Length;   // an outfit swapped to another skeleton: hidden from then on
                    if (!IsInstanceValid(rg.Skel)) vis = false;
                    rg.Root.Add(vis ? sk.GlobalTransform : (rg.Root.Count > 0 ? rg.Root[^1] : Transform3D.Identity));
                    var pose = new Transform3D[rg.Bones.Length];
                    for (int b = 0; b < pose.Length; b++) pose[b] = vis ? sk.GetBonePose(b) : (rg.Pose.Count > 0 ? rg.Pose[^1][b] : Transform3D.Identity);
                    rg.Pose.Add(pose); rg.Vis.Add(vis);
                    if (av.Held != null && IsInstanceValid(av.Held))
                    {
                        if (!heldSamples.TryGetValue(av.Held, out var harr)) heldSamples[av.Held] = harr = Enumerable.Repeat(WdHidden, S).ToArray();
                        harr[k] = vis && av.Held.IsVisibleInTree() ? av.Held.GlobalTransform : WdHidden;
                    }
                }
                foreach (var rg in rigOfPlayer.Values) while (rg.Root.Count < k + 1) { rg.Root.Add(rg.Root.Count > 0 ? rg.Root[^1] : Transform3D.Identity); rg.Pose.Add(rg.Pose.Count > 0 ? rg.Pose[^1] : Enumerable.Repeat(Transform3D.Identity, rg.Bones.Length).ToArray()); rg.Vis.Add(false); }
                if ((k & 7) == 7) { report?.Invoke(0.4f * k / S, $"stepping the demo {k * 100 / S} %"); await ToSignal(GetTree(), "process_frame"); }
            }
            // what never moves or vanishes is the static world; the rest moves on the timeline
            var extra = new WpExtra(); var targets = new List<Inst>(); var shownAgain = new List<Node3D>();
            Inst Wrap(Node3D n) => new Inst { Node = n, MapIndex = -1, IsNew = true, NewPath = n.Name };
            foreach (var (node, arr) in vizSamples)
            {
                if (!IsInstanceValid(node)) continue;
                bool always = arr.All(x => x.Basis.X != Vector3.Zero), still = always && arr.All(x => WdSame(x, arr[0]));
                if (!arr.Any(x => x.Basis.X != Vector3.Zero)) continue;
                if (!node.Visible) { node.Visible = true; shownAgain.Add(node); }
                if (still) { node.GlobalTransform = arr[0]; targets.Add(Wrap(node)); continue; }
                extra.Parts.Add((node, arr.ToList())); targets.Add(Wrap(node));
            }
            foreach (var k in _wdKeepHeld) if (IsInstanceValid(k)) k.Visible = true;
            foreach (var (node, arr) in heldSamples) { if (!IsInstanceValid(node)) continue; extra.Parts.Add((node, arr.ToList())); targets.Add(Wrap(node)); }
            var rigPlayers = new List<DemPlayer>();
            foreach (var p in players)
                if (rigOfPlayer.TryGetValue(p.Ix, out var rg) && IsInstanceValid(rg.Skel) && s.Avs.TryGetValue(p.Ix, out var av) && av.A.Root != null)
                {
                    if (!av.A.Root.Visible) { av.A.Root.Visible = true; shownAgain.Add(av.A.Root); }
                    extra.Rigs.Add(rg); rigPlayers.Add(p); targets.Add(Wrap(av.A.Root));
                }
            // the map around the path
            foreach (var i in instances)
                if (InstAlive(i) && i.Node.IsInsideTree() && i.Node.IsVisibleInTree() && WbInstBox(i) is Aabb ib && ib.Intersects(area) && ib.Size.Length() < 3000f) targets.Add(i);
            string Name(DemPlayer p) => string.IsNullOrEmpty(p.Name) ? (p.Npc ? "NPC" : "player " + p.Ix) : p.Name;
            Dictionary<string, object> Meta(Vector3 org)
            {
                float R2(float x) => MathF.Round(x, 2);
                var pl = new List<object>();
                foreach (var p in players)
                {
                    var e = eyes[p.Ix]; var flat = new List<float>(S * 6);
                    for (int k = 0; k < S; k++) { flat.Add(R2(e[k * 6] - org.X)); flat.Add(R2(e[k * 6 + 1] - org.Y)); flat.Add(R2(e[k * 6 + 2] - org.Z)); flat.Add(MathF.Round(e[k * 6 + 3], 3)); flat.Add(MathF.Round(e[k * 6 + 4], 3)); flat.Add(e[k * 6 + 5]); }
                    pl.Add(new Dictionary<string, object> { ["n"] = Name(p), ["rig"] = rigPlayers.IndexOf(p), ["npc"] = p.Npc, ["e"] = flat });
                }
                var sh = new List<float[]>();
                if (shots)
                    foreach (var x in d.Shots)
                    {
                        if (x.T < t0 || x.T > t1) continue;
                        var o = DG(x.O); if (!area.Grow(30f).HasPoint(o)) continue;
                        var dir = DG(x.V).Normalized(); var end = x.ImpactT >= 0 ? DG(x.Impact) : o + dir * 120f;
                        float fl = x.Flight > 0 ? x.Flight : Mathf.Max(0.02f, o.DistanceTo(end) / 400f);
                        sh.Add(new[] { x.T - t0, R2(o.X - org.X), R2(o.Y - org.Y), R2(o.Z - org.Z), R2(end.X - org.X), R2(end.Y - org.Y), R2(end.Z - org.Z), MathF.Round(fl, 3) });
                    }
                return new Dictionary<string, object> { ["tl"] = new Dictionary<string, object> { ["dur"] = t1 - t0, ["n"] = S, ["rate"] = rate, ["t0"] = t0 }, ["pl"] = pl, ["tgt"] = players.IndexOf(tp), ["sh"] = sh };
            }
            report?.Invoke(0.45f, "meshes and textures");
            var focus = pathBox.Value.Grow(4f);
            string title = $"{Name(tp)} · {System.IO.Path.GetFileNameWithoutExtension(s.Path ?? "demo")}";
            string sub = $"{(t1 - t0) / 1000.0:0.#} s from {t0 / 60000}:{t0 / 1000 % 60:00} · {players.Count} player{(players.Count == 1 ? "" : "s")}";
            string r = await WpExport(path, targets, limitMb, detail, normals, true, ct, x => report?.Invoke(0.6f, x), title, true, sub, focus, false, extra, Meta);
            foreach (var n in shownAgain) if (IsInstanceValid(n)) n.Visible = false;
            return r.StartsWith("saved") ? r.Replace(" MB (", $" MB ({S} samples at {rate}/s, {players.Count} players, {extra.Parts.Count} moving parts; ") : r;
        }
        finally
        {
            foreach (var k in _wdKeepHeld) if (IsInstanceValid(k)) k.QueueFree();
            _wdKeepHeld = null;
            s.Ms = ms0; s.Watch = watch0; s.Playing = play0;
            DemUpdate(0f, true);
        }
    }
}
