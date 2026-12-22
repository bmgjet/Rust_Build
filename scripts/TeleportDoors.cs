using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// Teleport doors: a placed door (Door entity) or button (PressButton) linked to another one; opening / pressing it takes the
// player to the other one's arrival point: Dist m in front of that door (its forward, negative = the other side), Up m
// higher, facing away from it. Two-way links work from both ends. A door is the source of at most one link (it can be
// the target of several one-way links). Links hold the placed instances (moving a door keeps its link, the arrival point
// follows it; deleting it hides the link until an undo brings it back).
// Saved in the RustBuild data blob: <tpdoor twoway up name sfx cmd><end role="a|b" id index x y z prefab dist ax ay az yaw/>…
// (Unity world space; ax/ay/az/yaw = the arrival point at that end, worked out at save time) — the RustBuildHelper plugin
// teleports players with it like bmgjet's TeleportDoors (sleep, move, loading screen when far, wake up, optional effect +
// server command). Co-op item kind "tpdoor" (ends by network id). Play mode: opening a linked door fades out, moves the
// player to the arrival point and closes the door behind them.
public partial class Main
{
    const float TpDefDist = 1.5f;
    sealed class TpLink
    {
        public Inst A, B; public string ANet, BNet;
        public bool TwoWay = true; public float DistA = TpDefDist, DistB = TpDefDist, Up;
        public string Name = "", Sfx = "", Cmd = "";
        public TpLink Clone() => (TpLink)MemberwiseClone();
        public bool Same(TpLink o) => o != null && A == o.A && B == o.B && TwoWay == o.TwoWay && DistA == o.DistA && DistB == o.DistB && Up == o.Up && Name == o.Name && Sfx == o.Sfx && Cmd == o.Cmd;
    }
    readonly List<TpLink> _tpLinks = new();
    readonly Dictionary<string, int> _tpKindCache = new();
    static readonly HashSet<string> TpDoorClasses = new() { "Door", "ApartmentDoor", "DoorOneWayHandOpen", "DoorWithLock", "Gate", "GestureDoor", "LegacyShelterDoor", "SiegeTowerDoor" };
    static readonly HashSet<string> TpButtonClasses = new() { "PressButton", "PressButton_TrainTunnel" };
    bool _tpShowAll, _tpDefTwoWay = true, _tpPickArmed;
    Inst _tpPickFrom;
    string _tpMsg = "";

    void TpDoorMapReset() { _tpLinks.Clear(); _tpPickArmed = false; _tpPickFrom = null; _tpMsg = ""; _tpPlayT = -1f; }

    // 1 = door, 2 = button, 0 = neither
    int TpKindOf(Inst ins)
    {
        string path = InstPath(ins);
        if (string.IsNullOrEmpty(path) || bundles == null) return 0;
        if (_tpKindCache.TryGetValue(path, out var k)) return k;
        k = 0;
        try
        {
            var cls = RootScriptClasses(ResolveDataGo(path), out _);
            k = cls.Any(TpDoorClasses.Contains) ? 1 : cls.Any(TpButtonClasses.Contains) ? 2 : 0;
        }
        catch { }
        return _tpKindCache[path] = k;
    }
    static string TpNice(Inst ins, Main m) => ins == null ? "?" : System.IO.Path.GetFileNameWithoutExtension(m.InstPath(ins) ?? "?");

    void TpResolve(TpLink l)
    {
        if (l.A == null && l.ANet != null) l.A = instances.FirstOrDefault(i => i.NetId == l.ANet && InstAlive(i)) ?? instances.FirstOrDefault(i => i.NetId == l.ANet);
        if (l.B == null && l.BNet != null) l.B = instances.FirstOrDefault(i => i.NetId == l.BNet && InstAlive(i)) ?? instances.FirstOrDefault(i => i.NetId == l.BNet);
    }
    bool TpLive(TpLink l) { TpResolve(l); return InstAlive(l.A) && InstAlive(l.B); }
    static bool TpIsSource(TpLink l, Inst i) => i != null && (l.A == i || (l.TwoWay && l.B == i));
    TpLink TpSourceLink(Inst i) => _tpLinks.FirstOrDefault(l => TpLive(l) && TpIsSource(l, i));
    TpLink TpLinkOf(Inst i) => TpSourceLink(i) ?? _tpLinks.FirstOrDefault(l => TpLive(l) && l.B == i);

    // arrival at end B (atB) or A: Godot position on the floor + facing direction
    void TpArrival(TpLink l, bool atB, out Vector3 pos, out Vector3 face)
    {
        var ins = atB ? l.B : l.A; float d = atB ? l.DistB : l.DistA;
        var xf = ins.Node.GlobalTransform;
        var f = -xf.Basis.Z; f.Y = 0f;   // the door's Unity forward
        if (f.LengthSquared() < 1e-6f) { f = xf.Basis.X; f.Y = 0f; }
        f = f.LengthSquared() < 1e-6f ? Vector3.Forward : f.Normalized();
        pos = xf.Origin + f * d + Vector3.Up * l.Up;
        face = d >= 0f ? f : -f;
    }
    Vector3 TpCenter(Inst ins) => InstanceAabb(ins, out var bb) ? bb.GetCenter() : ins.Node.GlobalPosition + Vector3.Up;

    // ---------------------------------------------------------------- editing (undoable)
    sealed class TpOp : IUndoable
    {
        readonly Main m; readonly List<TpLink> before, after; readonly string label;
        public string Label => label;
        public TpOp(Main m, List<TpLink> b, List<TpLink> a, string label) { this.m = m; before = b; after = a; this.label = label; }
        public void DoUndo() => m.TpSetAll(before);
        public void DoRedo() => m.TpSetAll(after);
    }
    void TpSetAll(List<TpLink> l) { _tpLinks.Clear(); _tpLinks.AddRange(l.Select(x => x.Clone())); _tpUiFor = null; }
    void TpEdit(string label, Action<List<TpLink>> change)
    {
        var before = _tpLinks.Select(x => x.Clone()).ToList();
        var after = _tpLinks.Select(x => x.Clone()).ToList();
        change(after);
        if (before.Count == after.Count && before.Zip(after).All(p => p.First.Same(p.Second))) return;
        TpSetAll(after);
        Push(new TpOp(this, before, after.Select(x => x.Clone()).ToList(), label));
    }

    // a → b; refuses when b already teleports somewhere else (two-way) or is not a door / button
    string TpLinkTo(Inst a, Inst b, bool twoWay)
    {
        if (!InstAlive(a) || !InstAlive(b) || a == b) return TpFail("pick another door or button");
        if (TpKindOf(a) == 0 || TpKindOf(b) == 0) return TpFail("only doors and buttons can be linked");
        if (twoWay && _tpLinks.Any(l => TpLive(l) && TpIsSource(l, b) && !(l.A == a || l.B == a))) return TpFail($"{TpNice(b, this)} already teleports somewhere else: unlink it first or make this link one-way");
        TpEdit("Link teleport door", L =>
        {
            L.RemoveAll(l => { TpResolve(l); return TpIsSource(l, a) || (l.A == b && l.B == a) || (twoWay && TpIsSource(l, b)); });
            L.Add(new TpLink { A = a, B = b, TwoWay = twoWay });
        });
        _tpMsg = $"linked to {TpNice(b, this)} ({(twoWay ? "two-way" : "one-way")})";
        return "ok";
    }
    string TpFail(string why) { _tpMsg = why; return "fail " + why; }

    string TpUnlink(Inst a)
    {
        var src = TpSourceLink(a);
        int n = src != null ? 1 : _tpLinks.Count(l => TpLive(l) && l.B == a);
        if (n == 0) return TpFail("not linked");
        TpEdit("Unlink teleport door", L => { if (src != null) L.RemoveAll(l => l.A == src.A && l.B == src.B); else L.RemoveAll(l => l.B == a); });
        _tpMsg = $"unlinked ({n} link{(n == 1 ? "" : "s")})";
        return "ok";
    }

    // edits the link the selected door uses (or is the target of); atEnd: the arrival end it changes
    void TpChange(Inst sel, string label, Action<TpLink, bool> change)
    {
        var cur = TpLinkOf(sel); if (cur == null) return;
        bool atB = TpEditEndIsB(cur, sel);
        TpEdit(label, L => { var l = L.FirstOrDefault(x => x.A == cur.A && x.B == cur.B); if (l != null) change(l, atB); });
    }
    // using the selected door takes you to the other end; the target of a one-way link shows its own arrival
    static bool TpEditEndIsB(TpLink l, Inst sel) => l.A == sel || !l.TwoWay;

    // ---------------------------------------------------------------- inspector section
    VBoxContainer _tpBox; Label _tpStatus, _tpArriveLbl; Button _tpLinkBtn, _tpUnlinkBtn, _tpGoBtn, _tpSideBtn; MenuButton _tpListBtn;
    CheckBox _tpTwoChk, _tpAllChk; SpinBox _tpDist, _tpUp; LineEdit _tpName, _tpCmd, _tpSfx;
    Inst _tpUiFor, _tpMsgSel; string _tpUiSig;
    readonly List<Inst> _tpListItems = new();
    bool _tpUiSetting;

    void BuildTpDoorRow(VBoxContainer vb)
    {
        _tpBox = new VBoxContainer { Visible = false };
        _tpBox.AddThemeConstantOverride("separation", 4);
        var head = new Label { Text = "Teleport" };
        head.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1f));
        _tpBox.AddChild(head);
        _tpStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(InspW - 24, 0) };
        _tpStatus.AddThemeFontSizeOverride("font_size", 13);
        _tpBox.AddChild(_tpStatus);
        HBoxContainer Row() { var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6); _tpBox.AddChild(r); return r; }
        Button Btn(HBoxContainer r, string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; r.AddChild(b); return b; }
        var r1 = Row();
        _tpLinkBtn = Btn(r1, "Link to…", "Click the door or button this one takes players to (in the 3D view). Esc cancels.", () => { if (_tpPickArmed) TpPickCancel(); else TpPickArm(); });
        _tpListBtn = new MenuButton { Text = "Pick from list ▾", Flat = false, TooltipText = "Link to a door or button from a list (nearest first)" };
        _tpListBtn.GetPopup().AboutToPopup += TpFillList;
        _tpListBtn.GetPopup().IdPressed += id => { if (id >= 0 && id < _tpListItems.Count) TpLinkTo(_selected, _tpListItems[(int)id], _tpDefTwoWay); };
        r1.AddChild(_tpListBtn);
        _tpUnlinkBtn = Btn(r1, "Unlink", "Remove this door's teleport link (Ctrl+Z to undo)", () => TpUnlink(_selected));
        var r2 = Row();
        _tpTwoChk = new CheckBox { Text = "Two-way", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Both doors teleport to each other. Off: only this door teleports (one-way)" };
        _tpTwoChk.Toggled += on =>
        {
            if (_tpUiSetting) return;
            _tpDefTwoWay = on;
            var l = TpLinkOf(_selected); if (l == null) return;
            if (on && _tpLinks.Any(x => x != l && TpLive(x) && TpIsSource(x, l.B))) { TpFail($"{TpNice(l.B, this)} already teleports somewhere else"); _tpUiFor = null; return; }
            TpChange(_selected, on ? "Teleport link two-way" : "Teleport link one-way", (x, _) => x.TwoWay = on);
        };
        r2.AddChild(_tpTwoChk);
        _tpGoBtn = Btn(r2, "Go to other end", "Select the linked door and fly the camera to it", TpGoOther);
        _tpAllChk = new CheckBox { Text = "Show all links", FocusMode = Control.FocusModeEnum.None, TooltipText = "Draw every teleport link in the map, not only the selected door's" };
        _tpAllChk.Toggled += on => _tpShowAll = on;
        r2.AddChild(_tpAllChk);
        _tpArriveLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(InspW - 24, 0) };
        _tpArriveLbl.AddThemeFontSizeOverride("font_size", 13);
        _tpBox.AddChild(_tpArriveLbl);
        var r3 = Row();
        r3.AddChild(new Label { Text = "In front", TooltipText = "Distance in front of the door (m); negative = behind it" });
        _tpDist = new SpinBox { MinValue = -20, MaxValue = 20, Step = 0.1, Value = TpDefDist, CustomMinimumSize = new Vector2(84, 0), TooltipText = "Distance in front of the door (m); negative = behind it" };
        _tpDist.ValueChanged += v => { if (!_tpUiSetting) TpChange(_selected, "Teleport arrival distance", (l, atB) => { if (atB) l.DistB = (float)v; else l.DistA = (float)v; }); };
        r3.AddChild(_tpDist);
        r3.AddChild(new Label { Text = "Up", TooltipText = "Height above the door's floor (m)" });
        _tpUp = new SpinBox { MinValue = -10, MaxValue = 50, Step = 0.1, CustomMinimumSize = new Vector2(78, 0), TooltipText = "Height above the door's floor (m)" };
        _tpUp.ValueChanged += v => { if (!_tpUiSetting) TpChange(_selected, "Teleport arrival height", (l, _) => l.Up = (float)v); };
        r3.AddChild(_tpUp);
        _tpSideBtn = Btn(r3, "Other side", "Arrive on the other side of the door", () => TpChange(_selected, "Teleport arrival side", (l, atB) => { if (atB) l.DistB = -l.DistB; else l.DistA = -l.DistA; }));
        LineEdit Field(string label, string ph, string tip, Action<TpLink, string> set)
        {
            var r = Row();
            r.AddChild(new Label { Text = label, TooltipText = tip, CustomMinimumSize = new Vector2(96, 0) });
            var le = new LineEdit { PlaceholderText = ph, TooltipText = tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            void Apply() { if (!_tpUiSetting) TpChange(_selected, "Teleport " + label.ToLowerInvariant(), (l, _) => set(l, le.Text.Trim())); }
            le.TextSubmitted += _ => Apply(); le.FocusExited += Apply;
            r.AddChild(le);
            return le;
        }
        _tpName = Field("Loading text", "Going To New Zone", "Shown while the player is moved (server: the loading screen text)", (l, s) => l.Name = s);
        _tpSfx = Field("Sound effect", "effect prefab path (optional)", "Effect played where the player leaves (server only), e.g. assets/bundled/prefabs/fx/player/beartrap_scream.prefab", (l, s) => l.Sfx = s);
        _tpCmd = Field("Server command", "optional, $player / $steamid", "Server console command run when the player arrives (server only); $player = name, $steamid = Steam ID", (l, s) => l.Cmd = s);
        vb.AddChild(_tpBox);
        var relay = new UiInputRelay { Name = "TpDoorInput", OnInput = TpPickInput };
        AddChild(relay);
        GetTree().ProcessFrame += TpTick;
    }

    void TpFillList()
    {
        var pop = _tpListBtn.GetPopup(); pop.Clear(); _tpListItems.Clear();
        var sel = _selected; if (!InstAlive(sel)) return;
        var from = sel.Node.GlobalPosition;
        foreach (var i in instances.Where(i => i != sel && InstAlive(i) && TpKindOf(i) > 0).OrderBy(i => i.Node.GlobalPosition.DistanceTo(from)).Take(80))
        {
            _tpListItems.Add(i);
            pop.AddItem($"{TpNice(i, this)}  ({i.Node.GlobalPosition.DistanceTo(from):0} m){(TpSourceLink(i) != null ? "  · linked" : "")}", _tpListItems.Count - 1);
        }
        if (_tpListItems.Count == 0) { pop.AddItem("no other doors or buttons placed", -1); pop.SetItemDisabled(0, true); }
    }

    void TpGoOther()
    {
        var l = TpLinkOf(_selected); if (l == null) return;
        var o = l.A == _selected ? l.B : l.A;
        Select(o); FocusEntity(TpCenter(o), 12f);
    }

    void TpPickArm() { if (!InstAlive(_selected)) return; _tpPickArmed = true; _tpPickFrom = _selected; _tpMsg = "click the door or button to link to (Esc cancels)"; }
    void TpPickCancel() { _tpPickArmed = false; _tpPickFrom = null; _tpMsg = ""; }

    bool TpPickInput(InputEvent e)
    {
        if (!_tpPickArmed || _playMode) return false;
        if (e is InputEventKey k && k.Pressed && k.Keycode == Key.Escape) { TpPickCancel(); return true; }
        if (e is not InputEventMouseButton mb || mb.ButtonIndex != MouseButton.Left || _captured) return false;
        if (GetViewport().GuiGetHoveredControl() != null) return false;
        if (!mb.Pressed) return true;
        return TpPickAt(mb.Position);
    }
    bool TpPickAt(Vector2 mouse)
    {
        var hit = PickAll(mouse).Select(h => h.ins).FirstOrDefault(i => i != _tpPickFrom && InstAlive(i) && TpKindOf(i) > 0);
        if (hit == null) { _tpMsg = "that is not a door or button: click another one (Esc cancels)"; return true; }
        var from = _tpPickFrom; _tpPickArmed = false; _tpPickFrom = null;
        TpLinkTo(from, hit, _tpDefTwoWay);
        if (InstAlive(from) && _selected != from) Select(from);
        return true;
    }

    void TpUiTick()
    {
        if (_tpBox == null) return;
        var sel = InstAlive(_selected) && _selection.Count <= 1 && TpKindOf(_selected) > 0 ? _selected : null;
        if (_tpPickArmed && (sel == null || sel != _tpPickFrom)) TpPickCancel();
        if (sel != _tpMsgSel) { _tpMsgSel = sel; if (!_tpPickArmed) _tpMsg = ""; }
        _tpBox.Visible = sel != null;
        if (sel == null) { _tpUiFor = null; return; }
        var l = TpLinkOf(sel);
        bool atB = l != null && TpEditEndIsB(l, sel);
        string sig = l == null ? "-" : $"{l.A?.GetHashCode()}|{l.B?.GetHashCode()}|{l.TwoWay}|{l.DistA}|{l.DistB}|{l.Up}|{l.Name}|{l.Sfx}|{l.Cmd}|{_tpLinks.Count}";
        string kind = TpKindOf(sel) == 2 ? "button" : "door";
        string st;
        if (l == null) st = $"This {kind} is not linked. Link it to another door or button: using it takes the player there.";
        else
        {
            var other = l.A == sel ? l.B : l.A;
            float dist = sel.Node.GlobalPosition.DistanceTo(other.Node.GlobalPosition);
            st = l.A == sel || l.TwoWay ? $"Opens to {TpNice(other, this)} ({dist:0} m, {(l.TwoWay ? "two-way" : "one-way")})" : $"Target of {TpNice(other, this)} ({dist:0} m, one-way: this {kind} does not teleport)";
            int more = _tpLinks.Count(x => x != l && TpLive(x) && x.B == sel && !x.TwoWay);
            if (more > 0) st += $"; also the target of {more} more";
        }
        if (_tpMsg.Length > 0) st += "\n" + _tpMsg;
        if (_tpStatus.Text != st) _tpStatus.Text = st;
        _tpLinkBtn.Text = _tpPickArmed ? "Cancel pick" : (l != null ? "Relink to…" : "Link to…");
        if (sel == _tpUiFor && sig == _tpUiSig) return;
        _tpUiFor = sel; _tpUiSig = sig;
        _tpUiSetting = true;
        bool has = l != null;
        _tpUnlinkBtn.Disabled = !has; _tpGoBtn.Disabled = !has; _tpSideBtn.Disabled = !has; _tpDist.Editable = has; _tpUp.Editable = has;
        _tpName.Editable = has; _tpSfx.Editable = has; _tpCmd.Editable = has;
        _tpTwoChk.ButtonPressed = has ? l.TwoWay : _tpDefTwoWay;
        if (has)
        {
            var end = atB ? l.B : l.A;
            _tpArriveLbl.Text = $"Arrival at {(end == sel ? "this " + kind : TpNice(end, this))}:";
            _tpDist.Value = atB ? l.DistB : l.DistA; _tpUp.Value = l.Up;
            if (!_tpName.HasFocus()) _tpName.Text = l.Name; if (!_tpSfx.HasFocus()) _tpSfx.Text = l.Sfx; if (!_tpCmd.HasFocus()) _tpCmd.Text = l.Cmd;
        }
        else { _tpArriveLbl.Text = "Arrival (after linking):"; _tpName.Text = _tpSfx.Text = _tpCmd.Text = ""; }
        _tpUiSetting = false;
    }

    // ---------------------------------------------------------------- viewport lines
    MeshInstance3D _tpViz; ImmediateMesh _tpIm;
    static readonly Color TpColTwo = new(0.3f, 0.85f, 1f), TpColOne = new(1f, 0.6f, 0.15f), TpColArrive = new(0.4f, 1f, 0.45f);

    void TpVizTick()
    {
        var sel = InstAlive(_selected) ? _selected : null;
        var show = _playMode || world == null ? new List<TpLink>() : _tpLinks.Where(l => TpLive(l) && (_tpShowAll || (sel != null && (l.A == sel || l.B == sel)))).ToList();
        if (show.Count == 0) { if (_tpViz != null) _tpViz.Visible = false; return; }
        if (_tpViz == null || !GodotObject.IsInstanceValid(_tpViz))
        {
            _tpIm = new ImmediateMesh();
            var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 100 };
            _tpViz = new MeshInstance3D { Name = "TpDoorLinks", Mesh = _tpIm, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 16384f };
            AddChild(_tpViz);
        }
        _tpViz.Visible = true;
        _tpIm.ClearSurfaces();
        _tpIm.SurfaceBegin(Mesh.PrimitiveType.Triangles);
        var eye = _cam.GlobalPosition;
        // camera-facing ribbon about 3 px wide at any distance
        void Ln(Vector3 a, Vector3 b, Color c)
        {
            var d = b - a; if (d.LengthSquared() < 1e-8f) return;
            Vector3 Side(Vector3 p) { var s = d.Cross(eye - p); return s.LengthSquared() < 1e-10f ? Vector3.Zero : s.Normalized() * (0.0018f * eye.DistanceTo(p)); }
            var sa = Side(a); var sb = Side(b);
            foreach (var v in new[] { a - sa, a + sa, b + sb, a - sa, b + sb, b - sb }) { _tpIm.SurfaceSetColor(c); _tpIm.SurfaceAddVertex(v); }
        }
        void Arrow(Vector3 a, Vector3 b, float at, Color c)
        {
            var d = b - a; float len = d.Length(); if (len < 0.01f) return;
            var dir = d / len; var tip = a + d * at; float s = Mathf.Clamp(len * 0.04f, 0.4f, 6f);
            var side = dir.Cross(Vector3.Up); if (side.LengthSquared() < 1e-4f) side = Vector3.Right; side = side.Normalized();
            Ln(tip, tip - dir * s + side * s * 0.5f, c); Ln(tip, tip - dir * s - side * s * 0.5f, c);
            Ln(tip, tip - dir * s + Vector3.Up * s * 0.5f, c);
        }
        void Arrive(TpLink l, bool atB, Color c)
        {
            TpArrival(l, atB, out var p, out var f);
            var side = f.Cross(Vector3.Up).Normalized(); var g = p + Vector3.Up * 0.05f;
            Ln(g, g + Vector3.Up * 1.8f, c);
            Ln(g - side * 0.35f, g + side * 0.35f, c);
            Ln(g - side * 0.35f, g + f * 0.8f, c); Ln(g + side * 0.35f, g + f * 0.8f, c);
            Ln(g + Vector3.Up * 1.6f, g + Vector3.Up * 1.6f + f * 0.6f, c);   // eye direction
        }
        foreach (var l in show)
        {
            bool mine = sel != null && (l.A == sel || l.B == sel);
            var c = l.TwoWay ? TpColTwo : TpColOne; var ca = TpColArrive;
            if (!mine && sel != null) { c = c.Darkened(0.35f); ca = ca.Darkened(0.35f); }
            var a = TpCenter(l.A); var b = TpCenter(l.B);
            Ln(a, b, c);
            Arrow(a, b, 0.75f, c);
            if (l.TwoWay) Arrow(b, a, 0.75f, c);
            Arrive(l, true, ca);
            if (l.TwoWay) Arrive(l, false, ca);
        }
        _tpIm.SurfaceEnd();
    }

    // ---------------------------------------------------------------- play mode
    float _tpPlayT = -1f; bool _tpMoved; Vector3 _tpToPos, _tpToFace; Action _tpCloseAct; CanvasLayer _tpFadeLayer; ColorRect _tpFade; Label _tpFadeLbl;
    const float TpFadeIn = 0.15f, TpFadeDark = 0.45f, TpFadeEnd = 0.9f;

    // Hook (Main.ToggleDoor / DoorClips.ToggleAnimDoor / IOSim.SimUse): a door opened or a button pressed by the player.
    void TpDoorOpened(Node3D node, AnimDoor anim)
    {
        if (!_playMode || _player == null || node == null || _tpPlayT >= 0f || _tpLinks.Count == 0) return;
        TpLink link = null; bool toB = true;
        foreach (var l in _tpLinks)
        {
            if (!TpLive(l)) continue;
            if (l.A.Node == node || l.A.Node.IsAncestorOf(node)) { link = l; toB = true; break; }
            if (l.TwoWay && (l.B.Node == node || l.B.Node.IsAncestorOf(node))) { link = l; toB = false; break; }
        }
        if (link == null) return;
        TpArrival(link, toB, out _tpToPos, out _tpToFace);
        _tpCloseAct = anim != null ? () => { if (GodotObject.IsInstanceValid(anim.Host) && (anim.Open || (anim.Playing && !anim.Closing))) ToggleAnimDoor(anim); }
            : anim == null && _doorClosed.ContainsKey(node) ? () => { if (GodotObject.IsInstanceValid(node) && _doorClosed.TryGetValue(node, out var c) && !node.Transform.IsEqualApprox(c)) TpCloseHinged(node); } : null;
        _tpPlayT = 0f; _tpMoved = false;
        if (_tpFadeLayer == null || !GodotObject.IsInstanceValid(_tpFadeLayer))
        {
            _tpFadeLayer = new CanvasLayer { Name = "TpFade", Layer = 20 };
            AddChild(_tpFadeLayer);
            _tpFade = new ColorRect { Color = new Color(0, 0, 0, 0), MouseFilter = Control.MouseFilterEnum.Ignore };
            _tpFade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _tpFadeLayer.AddChild(_tpFade);
            _tpFadeLbl = new Label { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
            _tpFadeLbl.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _tpFadeLbl.AddThemeFontSizeOverride("font_size", 22);
            _tpFadeLayer.AddChild(_tpFadeLbl);
        }
        _tpFadeLbl.Text = link.Name.Length > 0 ? link.Name : "";
        _tpFadeLayer.Visible = true;
        GD.Print($"[tpdoor] {TpNice(toB ? link.A : link.B, this)} → {TpNice(toB ? link.B : link.A, this)} at {_tpToPos}");
    }
    void TpCloseHinged(Node3D door) => ToggleDoor(door, door.GlobalPosition + door.GlobalTransform.Basis.Z);   // closing: no teleport

    void TpPlayTick(float dt)
    {
        if (_tpPlayT < 0f) return;
        if (!_playMode || _player == null) { _tpPlayT = -1f; if (_tpFadeLayer != null) _tpFadeLayer.Visible = false; return; }
        _tpPlayT += dt;
        float t = _tpPlayT, a = t < TpFadeIn ? 0f : t < TpFadeDark ? (t - TpFadeIn) / (TpFadeDark - TpFadeIn) : 1f - (t - TpFadeDark) / (TpFadeEnd - TpFadeDark);
        _tpFade.Color = new Color(0, 0, 0, Mathf.Clamp(a, 0f, 1f));
        _tpFadeLbl.Modulate = new Color(1, 1, 1, Mathf.Clamp(a, 0f, 1f));
        if (!_tpMoved && t >= TpFadeDark) TpMovePlayer();
        else if (_tpMoved && t < TpFadeEnd) _player.Velocity = Vector3.Zero;   // hold still while the colliders stream in
        if (t >= TpFadeEnd) { _tpPlayT = -1f; _tpFadeLayer.Visible = false; }
    }
    void TpMovePlayer()
    {
        _tpMoved = true;
        _player.GlobalPosition = _tpToPos + Vector3.Up * 0.05f;
        _player.Velocity = Vector3.Zero;
        _pYaw = Mathf.Atan2(-_tpToFace.X, -_tpToFace.Z); _pPitch = 0f;
        _terrPatchCenter = new Vector2(float.MaxValue, float.MaxValue);
        UpdateTerrainPatch(true);
        RefreshPlayBodies(true);
        _cam.GlobalPosition = _player.GlobalPosition + new Vector3(0, PlayEye, 0);
        _cam.GlobalRotation = new Vector3(_pPitch, _pYaw, 0f);
        try { _tpCloseAct?.Invoke(); } catch (Exception ex) { GD.PrintErr($"[tpdoor] close: {ex.Message}"); }
        _tpCloseAct = null;
        GD.Print($"[tpdoor] arrived at {_player.GlobalPosition}");
    }

    void TpTick()
    {
        if (_tpBox == null || !IsInsideTree()) return;
        float dt = (float)GetProcessDeltaTime();
        TpPlayTick(dt);
        TpUiTick();
        TpVizTick();
    }

    // ---------------------------------------------------------------- map data
    static float TpUnityYaw(Vector3 faceGodot) => Mathf.RadToDeg(Mathf.Atan2(faceGodot.X, -faceGodot.Z));

    // Hook (WriteMapExtBlob)
    int TpDoorWriteXml(XElement root, Func<PrefabData, int> indexOf)
    {
        int n = 0;
        foreach (var l in _tpLinks)
        {
            if (!TpLive(l)) continue;
            var pa = ExtSavedPd(l.A); var pb = ExtSavedPd(l.B);
            int ia = indexOf(pa), ib = indexOf(pb);
            if (ia < 0 || ib < 0) continue;
            var e = new XElement("tpdoor", new XAttribute("twoway", l.TwoWay ? 1 : 0), new XAttribute("up", F(l.Up)), new XAttribute("name", l.Name ?? ""), new XAttribute("sfx", l.Sfx ?? ""), new XAttribute("cmd", l.Cmd ?? ""));
            XElement End(string role, Inst ins, PrefabData pd, int idx, float dist, bool atB)
            {
                TpArrival(l, atB, out var p, out var f);
                return new XElement("end", new XAttribute("role", role), new XAttribute("id", pd.id), new XAttribute("index", idx),
                    new XAttribute("x", F(pd.position.x)), new XAttribute("y", F(pd.position.y)), new XAttribute("z", F(pd.position.z)), new XAttribute("prefab", InstPath(ins) ?? ""),
                    new XAttribute("dist", F(dist)), new XAttribute("ax", F(p.X)), new XAttribute("ay", F(p.Y)), new XAttribute("az", F(-p.Z)), new XAttribute("yaw", F(TpUnityYaw(f))));
            }
            e.Add(End("a", l.A, pa, ia, l.DistA, false), End("b", l.B, pb, ib, l.DistB, true));
            root.Add(e); n++;
        }
        if (n > 0) GD.Print($"[tpdoor] wrote {n} teleport link(s)");
        return n;
    }

    // Hook (LoadMapExt; byIndex = map index → placed instance)
    void TpDoorLoadXml(XElement root, Dictionary<int, Inst> byIndex)
    {
        _tpLinks.Clear();
        var els = root?.Elements("tpdoor").ToList();
        if (els == null || els.Count == 0) return;
        var used = new HashSet<Inst>();
        Inst Find(XElement end)
        {
            if (end == null) return null;
            uint id = uint.TryParse((string)end.Attribute("id"), out var u) ? u : 0;
            int index = (int)PF(end.Attribute("index"), -1);
            var pos = new Vector3(PF(end.Attribute("x")), PF(end.Attribute("y")), PF(end.Attribute("z")));
            if (byIndex.TryGetValue(index, out var hi) && hi.Id == id && UnityPos(hi.Node).DistanceTo(pos) < 0.05f) return hi;
            Inst best = null; float bd = ExtMatchTol;
            foreach (var c in instances) { if (!InstAlive(c) || c.Id != id) continue; float d = UnityPos(c.Node).DistanceTo(pos); if (d < bd) { bd = d; best = c; } }
            return best;
        }
        int lost = 0;
        foreach (var e in els)
        {
            var ea = e.Elements("end").FirstOrDefault(x => (string)x.Attribute("role") == "a");
            var eb = e.Elements("end").FirstOrDefault(x => (string)x.Attribute("role") == "b");
            var a = Find(ea); var b = Find(eb);
            if (a == null || b == null || a == b) { lost++; continue; }
            _tpLinks.Add(new TpLink
            {
                A = a, B = b, TwoWay = PF(e.Attribute("twoway"), 1f) != 0f, Up = PF(e.Attribute("up")),
                DistA = PF(ea.Attribute("dist"), TpDefDist), DistB = PF(eb.Attribute("dist"), TpDefDist),
                Name = (string)e.Attribute("name") ?? "", Sfx = (string)e.Attribute("sfx") ?? "", Cmd = (string)e.Attribute("cmd") ?? "",
            });
        }
        GD.Print($"[tpdoor] loaded {_tpLinks.Count} teleport link(s){(lost > 0 ? $", {lost} lost (door not in the map)" : "")}");
    }

    // ---------------------------------------------------------------- co-op (item kind "tpdoor", one item)
    byte[] CoopTpDoorBytes()
    {
        if (_tpLinks.Count == 0) return null;
        var root = new XElement("tpdoors");
        foreach (var l in _tpLinks)
        {
            string a = l.A != null ? NetIdOf(l.A) : l.ANet, b = l.B != null ? NetIdOf(l.B) : l.BNet;
            if (a == null || b == null) continue;
            root.Add(new XElement("l", new XAttribute("a", a), new XAttribute("b", b), new XAttribute("two", l.TwoWay ? 1 : 0), new XAttribute("da", F(l.DistA)), new XAttribute("db", F(l.DistB)),
                new XAttribute("up", F(l.Up)), new XAttribute("name", l.Name ?? ""), new XAttribute("sfx", l.Sfx ?? ""), new XAttribute("cmd", l.Cmd ?? "")));
        }
        return Utf8(root.ToString(SaveOptions.DisableFormatting));
    }

    void CoopRebuildTpDoor(List<CoopMerge> merged)
    {
        _tpLinks.Clear(); _tpUiFor = null;
        var m = merged.FirstOrDefault(); if (m == null) return;
        foreach (var e in XElement.Parse(Utf8s(m.D)).Elements("l"))
        {
            var l = new TpLink { ANet = (string)e.Attribute("a"), BNet = (string)e.Attribute("b"), TwoWay = PF(e.Attribute("two"), 1f) != 0f, DistA = PF(e.Attribute("da"), TpDefDist), DistB = PF(e.Attribute("db"), TpDefDist),
                Up = PF(e.Attribute("up")), Name = (string)e.Attribute("name") ?? "", Sfx = (string)e.Attribute("sfx") ?? "", Cmd = (string)e.Attribute("cmd") ?? "" };
            TpResolve(l);
            if (l.A != null) l.ANet = null;   // resolved: NetIdOf gives it again
            if (l.B != null) l.BNet = null;
            _tpLinks.Add(l);
        }
    }
}
