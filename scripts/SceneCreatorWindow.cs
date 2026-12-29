using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using RustBuild.Scene;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Scene Creator (SceneCreator.cs): the window. Left the scene as a tree, right the values of what is selected there, below the play bar and the timeline.
public partial class Main
{
    PanelContainer _sceWin; Tree _sceTree; VBoxContainer _sceFormBox; Label _sceStatus, _sceFileLbl, _sceTimeLbl, _sceFormTitle; MenuButton _sceAdd; Button _scePlayBtn, _sceProbBtn; CheckBox _sceCamBox, _sceAllBox; OptionButton _sceShotPick, _scePace; SceneTimeline _sceLine; RichTextLabel _sceCheck; PanelContainer _sceCheckBox;
    readonly Dictionary<JsonNode, TreeItem> _sceItems = new(ReferenceEqualityComparer.Instance); readonly Dictionary<ulong, (JsonNode node, string kind, JsonNode owner, string key)> _sceRows = new(); bool _sceFilling;
    static readonly Color SceDim = new(1, 1, 1, 0.6f);

    void ToggleSceneCreator()
    {
        if (_sceWin == null) SceBuild();
        _sceWin.Visible = !_sceWin.Visible;
        if (_sceWin.Visible) { _sceWin.MoveToFront(); SceTreeFill(); SceForm(); SceBarFill(); } else SceHide();
    }
    void SceSay(string t, bool bad = false) { if (_sceStatus == null) return; _sceStatus.Text = t; _sceStatus.Modulate = bad ? MisErrCol : MisSelCol; }

    void SceBuild()
    {
        _sceWin = new PanelContainer { Name = "SceneCreator", Visible = false }; var vb = new VBoxContainer { CustomMinimumSize = new Vector2(860, 0) }; vb.AddThemeConstantOverride("separation", 6); _sceWin.AddChild(vb);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 6); vb.AddChild(top);
        var nb = new MenuButton { Text = "New ▾", Flat = false, TooltipText = "Start a new scene where you look" }; var np = nb.GetPopup(); np.AddItem("Empty scene here", 0); np.AddSeparator("Ready to change"); np.AddItem("Two people talk, here", 1); np.AddItem("Jump off where I look", 2); np.AddItem("Fly past here in a minicopter", 3); np.AddItem("Gun fight on a space station", 9); np.IdPressed += id => SceAskLose(() => SceNew((int)id)); top.AddChild(nb);
        MisBtn(top, "Open…", "Open a scene file (.json)", () => SceAskLose(SceOpenUi), false); MisBtn(top, "Save", "Save the scene, and copy its sounds beside it", () => SceSaveUi(false), false); MisBtn(top, "Save As…", "Save under another name", () => SceSaveUi(true), false); MisBtn(top, "↶", "Undo", () => SceUndoGo(-1), false); MisBtn(top, "↷", "Redo", () => SceUndoGo(1), false);
        _sceFileLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, Modulate = SceDim, MouseFilter = Control.MouseFilterEnum.Pass }; top.AddChild(_sceFileLbl);
        _sceProbBtn = MisBtn(top, "✔ OK", "What the game would say about this file", () => { _sceCheckBox.Visible = !_sceCheckBox.Visible; SceShowCheck(); }, false);
        _sceCheckBox = new PanelContainer { Visible = false, CustomMinimumSize = new Vector2(0, 96) }; var csc = new ScrollContainer(); _sceCheck = new RichTextLabel { BbcodeEnabled = true, FitContent = true, SelectionEnabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; csc.AddChild(_sceCheck); _sceCheckBox.AddChild(csc); vb.AddChild(_sceCheckBox);

        var mid = new HSplitContainer { CustomMinimumSize = new Vector2(0, 372), SizeFlagsVertical = Control.SizeFlags.ExpandFill, SplitOffset = 0 }; vb.AddChild(mid);
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(320, 0) }; mid.AddChild(left);
        _sceTree = new Tree { SizeFlagsVertical = Control.SizeFlags.ExpandFill, HideRoot = false, AllowReselect = true, FocusMode = Control.FocusModeEnum.None }; left.AddChild(_sceTree);
        _sceTree.ItemSelected += () => { if (_sceFilling || _sceTree.GetSelected() is not { } it || !_sceRows.TryGetValue(it.GetInstanceId(), out var r)) return; SceSelect(r.node, r.kind, false); };
        _sceTree.ItemCollapsed += it => { if (_sceFilling || !_sceRows.TryGetValue(it.GetInstanceId(), out var r) || r.node == null) return; if (it.Collapsed) _sceOpen.Remove(r.node); else _sceOpen.Add(r.node); };
        var lb = new HBoxContainer(); left.AddChild(lb); _sceAdd = new MenuButton { Text = "Add ▾", Flat = false, TooltipText = "Add something to what is selected", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; _sceAdd.AboutToPopup += SceAddMenu; lb.AddChild(_sceAdd);
        MisBtn(lb, "Copy", "Another one like it", () => SceOp(2)); MisBtn(lb, "▲", "Up", () => SceOp(-1), false); MisBtn(lb, "▼", "Down", () => SceOp(1), false); MisBtn(lb, "Delete", "Take it out of the scene", () => SceOp(0));
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(500, 0) }; mid.AddChild(right);
        _sceFormTitle = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(480, 0) }; right.AddChild(_sceFormTitle);
        var sc = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled }; right.AddChild(sc); _sceFormBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; _sceFormBox.AddThemeConstantOverride("separation", 4); sc.AddChild(_sceFormBox);

        var bar = new HBoxContainer(); bar.AddThemeConstantOverride("separation", 6); vb.AddChild(bar);
        _sceShotPick = new OptionButton { TooltipText = "The shot that is shown", CustomMinimumSize = new Vector2(170, 0), FocusMode = Control.FocusModeEnum.None }; _sceShotPick.ItemSelected += i => SceGoShot((int)i); bar.AddChild(_sceShotPick);
        MisBtn(bar, "⌖", "Fly to the stage of this shot", () => { if (SceShot == null || world == null) return; SceStageFor(_sceShot); SceGoTo(_sceStage, -Mathf.RadToDeg(_sceYaw)); }, false); MisBtn(bar, "|◀", "To the start of the shot", () => { SceSeek(0); }, false); _scePlayBtn = MisBtn(bar, "▶ Play", "Play it here (its voices too)", ScePlayPause, false); _sceTimeLbl = new Label { CustomMinimumSize = new Vector2(96, 0) }; bar.AddChild(_sceTimeLbl);
        _sceCamBox = new CheckBox { Text = "Through the camera", TooltipText = "See what the film shows. Off: fly round it as usual", FocusMode = Control.FocusModeEnum.None }; _sceCamBox.Toggled += on => SceCamera(on); bar.AddChild(_sceCamBox);
        _sceAllBox = new CheckBox { Text = "All shots", TooltipText = "Go on with the next shot at the end of this one. Off: this shot again and again", FocusMode = Control.FocusModeEnum.None }; bar.AddChild(_sceAllBox);
        bar.AddChild(new Label { Text = "Path clicks:" }); _scePace = new OptionButton { TooltipText = "How fast somebody goes to the next point you click", FocusMode = Control.FocusModeEnum.None }; foreach (var (t, v) in new[] { ("walk", 18), ("jog", 32), ("run", 50), ("drive 12 m/s", 120), ("fly 25 m/s", 250) }) _scePace.AddItem(t, v); bar.AddChild(_scePace);
        _sceLine = new SceneTimeline { Own = this, CustomMinimumSize = new Vector2(0, 150), ClipContents = true }; vb.AddChild(_sceLine);
        _sceStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(840, 0) }; vb.AddChild(_sceStatus);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); } _uiLayer.AddChild(_sceWin); MakeFloating(_sceWin, "Scene Creator", 880, 0); LoadWinPos(); if (!_winPos.ContainsKey(_sceWin.Name)) Callable.From(() => { var v = GetViewport().GetVisibleRect().Size; _sceWin.Position = new Vector2(8, Mathf.Max(30, v.Y - _sceWin.Size.Y - 8)); }).CallDeferred();   // (at the lower left: what is played is in the middle)
        _sceWin.VisibilityChanged += () => { if (!_sceWin.Visible) SceHide(); }; GetTree().ProcessFrame += SceTick;
        if (_sce == null) { _sce = new JsonObject { ["name"] = "My scene", ["shots"] = new JsonArray() }; if (world != null) SceNew(0); else SceOpened(); _sceDirty = false; }
        SceSay("New ▾ has scenes to start from. Select something on the left to change it; Add ▾ puts something new into it.");
    }

    // ================================================================ tree
    void SceTreeFill()
    {
        if (_sceTree == null) return; _sceFilling = true; _sceTree.Clear(); _sceItems.Clear(); _sceRows.Clear(); var root = SceItem(null, _sce, "scene", null, "", "Scene  " + SceS(_sce, "name")); SceKidsFill(root, _sce, "scene"); _sceFilling = false; ScePickRow(); SceBarFill(); _sceLine?.QueueRedraw();
    }
    TreeItem SceItem(TreeItem parent, JsonNode node, string kind, JsonNode owner, string key, string text)
    {
        var it = _sceTree.CreateItem(parent); it.SetText(0, text); _sceRows[it.GetInstanceId()] = (node, kind, owner, key); if (node != null) _sceItems[node] = it; it.Collapsed = parent != null && (node == null || !_sceOpen.Contains(node)); return it;
    }
    void SceKidsFill(TreeItem it, JsonNode node, string kind)
    {
        foreach (var k in SceKinds[kind].Kids)
        {
            if (k.Key.Length == 0) { if (node is JsonArray self) foreach (var x in self) if (x != null) SceKidsFill(SceItem(it, x, k.Kind, self, "", SceLabel(x, k.Kind)), x, k.Kind); continue; }
            var list = (node as JsonObject)?[k.Key]; if (list == null && !k.Always || list is JsonArray { Count: 0 } && !k.Always) continue;
            if (list is JsonObject one && k.Kind is "sky" or "follow" or "zombies") { SceItem(it, list, k.Kind, node, k.Key, k.Title + "  " + SceLabel(list, k.Kind)); continue; }
            if (list == null) { list = k.Kind is "cast" or "place" or "set" ? new JsonObject() : new JsonArray(); ((JsonObject)node)[k.Key] = list; }
            var g = SceItem(it, list, "group:" + k.Kind, node, k.Key, $"{k.Title}  ({(list is JsonArray a ? a.Count : (list as JsonObject)?.Count ?? 0)})"); g.SetCustomColor(0, new Color(0.62f, 0.78f, 0.95f));
            if (list is JsonArray arr) foreach (var x in arr) { if (x != null) SceKidsFill(SceItem(g, x, k.Kind, arr, "", SceLabel(x, k.Kind)), x, k.Kind); }
            else if (list is JsonObject ob) foreach (var kv in ob) if (kv.Value != null) SceKidsFill(SceItem(g, kv.Value, k.Kind, ob, kv.Key, kv.Key), kv.Value, k.Kind);
        }
    }
    static string SceLabel(JsonNode n, string kind) { string s = ""; try { s = SceKinds[kind].Label(n); } catch { } return s.Trim().Length > 0 ? s : SceKinds[kind].One; }
    void SceTreeLabels() { foreach (var (node, it) in _sceItems) if (IsInstanceValid(it) && _sceRows.TryGetValue(it.GetInstanceId(), out var r) && !r.kind.StartsWith("group:") && r.kind is not ("cast" or "place" or "set")) { string t = r.kind == "scene" ? "Scene  " + SceS(_sce, "name") : r.kind is "sky" or "follow" or "zombies" ? r.kind + "  " + SceLabel(node, r.kind) : SceLabel(node, r.kind); if (it.GetText(0) != t) it.SetText(0, t); } if (_sceShotPick != null) for (int i = 0; i < _sceShotPick.ItemCount && i < SceShots().Count; i++) _sceShotPick.SetItemText(i, $"{i + 1}  {SceLabel(SceShots()[i], "shot")}"); }
    void ScePickRow() { if (_sceSel == null || !_sceItems.TryGetValue(_sceSel, out var it) || !IsInstanceValid(it)) return; _sceFilling = true; for (var p = it.GetParent(); p != null; p = p.GetParent()) if (p.Collapsed) { p.Collapsed = false; if (_sceRows.TryGetValue(p.GetInstanceId(), out var r) && r.node != null) _sceOpen.Add(r.node); } it.Select(0); _sceTree.ScrollToItem(it); _sceFilling = false; }

    void SceSelect(JsonNode node, string kind, bool inTree = true)
    {
        if (node == null) return; bool same = ReferenceEquals(node, _sceSel); _sceSel = node; _sceSelKind = kind; int shot = SceShotOf(node); if (shot >= 0 && shot != _sceShot) { _sceShot = shot; _sceT = 0; SceStopVoices(); if (_sceShotPick != null && shot < _sceShotPick.ItemCount) _sceShotPick.Selected = shot; }
        double at = kind is "camkey" or "path3" or "turns" ? SceN(node, "#0") : kind is "feel" or "look" or "move" or "hand" or "bone" or "shoot" or "mouth" or "act" ? SceN(node, "at") : -1; if (at >= 0 && !_scePlaying && !same) SceSeek((float)(kind is "path3" or "turns" ? at / Math.Max(0.05, SceN(SceShot, "speed", 1)) : at));
        _sceVizSig = null; if (inTree) ScePickRow(); if (!same || inTree) SceForm(); _sceLine?.QueueRedraw();
    }
    int SceShotOf(JsonNode n) { for (; n != null; n = n.Parent) if (ReferenceEquals(n.Parent, _sce["shots"])) return SceShots().IndexOf(n); return -1; }
    /// <summary>What an item selected in the tree, or the part it belongs to, can be given.</summary>
    IEnumerable<(JsonNode owner, SceKid kid)> SceCanAdd()
    {
        if (_sceSel == null) yield break; var seen = new HashSet<string>(); string kind = _sceSelKind; JsonNode n = _sceSel; if (_sceItems.TryGetValue(n, out var it) && IsInstanceValid(it)) for (; it != null; it = it.GetParent()) if (_sceRows.TryGetValue(it.GetInstanceId(), out var r) && !r.kind.StartsWith("group:") && r.node != null) foreach (var k in SceKinds[r.kind].Kids) if (seen.Add(r.kind + k.Key)) yield return (r.node, k);
    }
    readonly List<(JsonNode owner, SceKid kid)> _sceAddList = new();
    void SceAddMenu()
    {
        var p = _sceAdd.GetPopup(); p.Clear(); _sceAddList.Clear(); JsonNode last = null; foreach (var (o, k) in SceCanAdd().ToList()) { if (last != null && !ReferenceEquals(last, o)) p.AddSeparator(); last = o; string to = _sceRows.TryGetValue(_sceItems[o].GetInstanceId(), out var r) ? r.kind == "scene" ? "to the scene" : r.kind is "cast" or "place" or "set" ? "to " + r.key : "to " + SceLabel(o, r.kind).Split("  ")[0] : ""; p.AddItem($"{SceKinds[k.Kind].One}   {to}", _sceAddList.Count); _sceAddList.Add((o, k)); }
        if (!_sceAdd.HasMeta("wired")) { _sceAdd.SetMeta("wired", true); p.IdPressed += id => { if (id < _sceAddList.Count) SceAdd(_sceAddList[(int)id].owner, _sceAddList[(int)id].kid); }; }
    }
    public JsonNode SceAdd(JsonNode owner, SceKidPublic kid) => SceAdd(owner, new SceKid(kid.Key, kid.Kind, kid.Kind));
    public sealed record SceKidPublic(string Key, string Kind);
    JsonNode SceAdd(JsonNode owner, SceKid k)
    {
        JsonNode x; if (k.Kind == "shot") { x = SceKinds["shot"].New(this); SceShots().Add(x); _sceShot = SceShots().Count - 1; _sceT = 0; }
        else
        {
            int shot = SceShotOf(owner); if (shot >= 0) _sceShot = shot; x = SceKinds[k.Kind].New(this);
            if (k.Kind is "sky" or "follow" or "zombies") ((JsonObject)owner)[k.Key] = x;
            else if (k.Kind is "cast" or "place" or "set") { var o = (JsonObject)owner; if (o[k.Key] is not JsonObject into) { into = new JsonObject(); o[k.Key] = into; } string b = k.Kind == "cast" ? "player" : k.Kind; int i = 1; while (into.ContainsKey(b + i)) i++; into[b + i] = x; }
            else
            {
                var l = SceKeys(owner, k.Key); if (k.Kind == "path3" && l.Count > 0) x = SceNextKey(l); int at = l.Count; double t = SceTimeOf(x, k.Kind); if (t >= 0) { at = 0; while (at < l.Count && SceTimeOf(l[at], k.Kind) <= t) at++; } l.Insert(at, x); _sceOpen.Add(l);
            }
        }
        _sceOpen.Add(owner); _sceSel = x; _sceSelKind = k.Kind; SceChanged(true); SceForm(); return x;
    }
    static double SceTimeOf(JsonNode n, string kind) => kind is "camkey" or "path3" or "turns" ? SceN(n, "#0") : kind is "feel" or "look" or "move" or "hand" or "bone" or "shoot" or "mouth" or "act" ? SceN(n, "at") : -1;

    // op: 0 delete, 2 copy, -1 / 1 move
    void SceOp(int op)
    {
        if (_sceSel == null || _sceSelKind == "scene" || _sceSelKind.StartsWith("group:")) { SceSay("Select one thing on the left first."); return; } var par = _sceSel.Parent; if (par == null) return;
        if (par is JsonArray a)
        {
            int i = a.IndexOf(_sceSel); if (op == 0) { a.RemoveAt(i); if (_sceSelKind == "shot") { _sceShot = Math.Clamp(_sceShot, 0, Math.Max(0, a.Count - 1)); _sceT = 0; } _sceSel = a.Count > 0 ? a[Math.Min(i, a.Count - 1)] : a.Parent; if (a.Count == 0) _sceSelKind = _sceRows.Values.Where(r => ReferenceEquals(r.node, _sceSel)).Select(r => r.kind).FirstOrDefault() ?? "scene"; }
            else if (op == 2) { var c = _sceSel.DeepClone(); if (_sceSelKind == "shot" && c is JsonObject so) so["name"] = SceS(so, "name") + " 2"; if (_sceSelKind == "person" && c is JsonObject po && po["path"] is JsonArray pp) foreach (var k in pp.OfType<JsonArray>()) if (k.Count > 2) k[2] = MisR((MisNum(k[2]) ?? 0) + 1.2); a.Insert(i + 1, c); _sceSel = c; }
            else { int j = i + op; if (j < 0 || j >= a.Count) return; var x = a[i]; a.RemoveAt(i); a.Insert(j, x); if (_sceSelKind == "shot") _sceShot = j; }
        }
        else if (par is JsonObject o)
        {
            string key = o.First(kv => ReferenceEquals(kv.Value, _sceSel)).Key; if (op == 0) { o.Remove(key); _sceSel = o; _sceSelKind = _sceSelKind is "sky" or "follow" or "zombies" ? "shot" : "scene"; if (_sceSelKind == "scene") _sceSel = _sce; }
            else if (op == 2) { if (_sceSelKind is "sky" or "follow" or "zombies") return; string n = key + "2"; while (o.ContainsKey(n)) n += "2"; var c = _sceSel.DeepClone(); o[n] = c; _sceSel = c; } else return;
        }
        SceChanged(true); SceForm();
    }

    // ================================================================ form
    void SceForm()
    {
        if (_sceFormBox == null) return; foreach (var c in _sceFormBox.GetChildren()) { _sceFormBox.RemoveChild(c); c.QueueFree(); } if (_sceSel == null) return; string kind = _sceSelKind; bool group = kind.StartsWith("group:"); if (group) kind = kind[6..];
        var k = SceKinds[kind]; string name = _sceSel.Parent is JsonObject po && !group ? po.FirstOrDefault(x => ReferenceEquals(x.Value, _sceSel)).Key : null; string act = kind == "act" && !group ? SceActs.FirstOrDefault(x => x.what == SceS(_sceSel, "what")).tip : null; _sceFormTitle.Text = group ? $"{k.One}: Add ▾ makes one." : k.One + (k.Tip.Length > 0 ? ": " + k.Tip : "") + (string.IsNullOrEmpty(act) ? "" : " " + act);
        if (group) { var b = MisBtn(_sceFormBox, "Add " + k.One, k.Tip, () => { var r = _sceRows.Values.FirstOrDefault(x => ReferenceEquals(x.node, _sceSel) && x.kind.StartsWith("group:")); if (r.owner != null) SceAdd(r.owner, new SceKid(r.key, kind, "")); }); b.SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin; if (kind == "path3") ScePathButtons(); return; }
        if (kind == "shot") { var q = new HBoxContainer(); _sceFormBox.AddChild(q); foreach (var (t, tip, key, kn) in new[] { ("+ Person", "Somebody in this shot", "people", "person"), ("+ Camera key", "The camera stands where you look from now", "camera", "camkey"), ("+ Voice / action", "Something is said, or happens", "do", "act"), ("+ Machine", "A helicopter, a boat, a car …", "machines", "machine"), ("+ Thing", "Scenery", "props", "prop") }) MisBtn(q, t, tip, () => { if (SceShot != null) SceAdd(SceShot, new SceKid(key, kn, "")); }); }
        if (kind == "person") { var q = new HBoxContainer(); _sceFormBox.AddChild(q); foreach (var (t, key, kn) in new[] { ("+ Face", "feel", "feel"), ("+ Look", "look", "look"), ("+ Move", "body", "move"), ("+ Shooting", "shoot", "shoot"), ("+ Hand", "hands", "hand") }) MisBtn(q, t, SceKinds[kn].Tip, () => SceAdd(_sceSel, new SceKid(key, kn, ""))); MisBtn(q, "+ Voice", "They say something at this second", () => { var p = _sceSel; var s = SceShot; var n = SceAdd(s, new SceKid("do", "act", "")); n["who"] = SceS(p, "who"); SceForm(); SceChanged(true); }); }
        if (kind is "person" or "machine" or "animal" or "prop") ScePathButtons();
        foreach (var f in kind == "act" ? SceActFields(_sceSel) : k.F) SceField(_sceSel, kind, f, name);
    }
    void ScePathButtons()
    {
        var q = new HBoxContainer(); _sceFormBox.AddChild(q); MisBtn(q, "✎ Click its path on the map", "Every click on the map is the next point, at the pace chosen beside the timeline. Esc or this button again ends it", ScePathClicks); MisBtn(q, "Clear path", "Only its first point stays", () => { if (ScePathOf(_sceSel) is { } l) { while (l.Count > 1) l.RemoveAt(l.Count - 1); SceChanged(true); } }, false);
    }

    void SceField(JsonNode n, string kind, SceF f, string name)
    {
        var r = MisRow(_sceFormBox, f.Label, 118); r.TooltipText = f.Tip; if (r.GetChild(0) is Label lb) { lb.TooltipText = f.Tip; lb.MouseFilter = Control.MouseFilterEnum.Pass; }
        void Put(JsonNode v) { ScePut(n, f.Key, v, f.Def); SceChanged(); } JsonNode at = f.Key.Length > 0 && !f.Key.StartsWith('@') && f.Key != "#world" ? SceRead(n, f.Key) : null;
        SpinBox Num(double v, double min, double max, double step, Action<double> set, float w = 0) { var s = new SpinBox { MinValue = min, MaxValue = max, Step = step, AllowGreater = false, TooltipText = f.Tip, CustomArrowStep = step < 0.1 ? 0.1 : step, SizeFlagsHorizontal = w > 0 ? Control.SizeFlags.ShrinkBegin : Control.SizeFlags.ExpandFill }; if (w > 0) s.CustomMinimumSize = new Vector2(w, 0); s.Value = v; s.ValueChanged += x => set(x); r.AddChild(s); return s; }
        LineEdit Text(string v, Action<string> set, string hint = "") { var e = new LineEdit { Text = v, PlaceholderText = hint, TooltipText = f.Tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; e.TextChanged += t => set(t); r.AddChild(e); return e; }
        void Menu(LineEdit into, string opt, bool add)
        {
            var m = new MenuButton { Text = add ? "Add ▾" : "▾", Flat = false }; var p = m.GetPopup(); p.MaxSize = new Vector2I(700, 520); var names = new List<string>();
            m.AboutToPopup += () => { p.Clear(); names.Clear(); names.AddRange(SceOptions(opt)); if (opt is "prefab" or "effects") { string q = into.Text.Trim().ToLowerInvariant(); if (opt == "prefab" && _selected != null && InstPath(_selected) is { } sp) names.Insert(0, sp); if (q.Length > 1 && pool != null) names.AddRange(pool.Paths.Where(x => x.EndsWith(".prefab") && x.Contains(q) && (opt == "effects") == (x.Contains("/fx/") || x.Contains("effect") || x.Contains("/sound"))).OrderBy(x => x.Length).Take(60)); else p.AddItem("Type part of a name, then open this again", 9999); } for (int i = 0; i < names.Count; i++) p.AddItem(names[i].Length == 0 ? "(none)" : names[i], i); };
            p.IdPressed += id => { if (id >= names.Count) return; string v = names[(int)id]; if (add) { var l = into.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(); if (!l.Contains(v)) l.Add(v); v = string.Join(", ", l); } into.Text = v; into.EmitSignal(LineEdit.SignalName.TextChanged, v); }; r.AddChild(m);
        }
        switch (f.Type)
        {
            case "text": if (f.Key == "@name") { var e = Text(name, _ => { }); void Go() { if (n.Parent is JsonObject o && o.FirstOrDefault(x => ReferenceEquals(x.Value, n)).Key is { } was && was != e.Text.Trim()) SceRename(o, was, e.Text, kind); } e.TextSubmitted += _ => Go(); e.FocusExited += Go; e.TooltipText = "Enter: it is changed everywhere it is used"; } else Text(MisStr(at) ?? "", t => Put(t)); break;
            case "num" or "int": Num(MisNum(at) ?? (f.Def is double d ? d : 0), f.Min, f.Max, f.Type == "int" ? 1 : f.Step, v => { Put(MisR(v, 3)); if (f.Key is "#0" or "at") SceResort(n); }); break;
            case "bool": { var c = new CheckBox { ButtonPressed = at is JsonValue bv && bv.TryGetValue(out bool b) ? b : f.Def is true, TooltipText = f.Tip, FocusMode = Control.FocusModeEnum.None }; c.Toggled += on => { Put(on); if (f.Key == "look/female") SceForm(); }; r.AddChild(c); break; }
            case "choice": { var o = new OptionButton { TooltipText = f.Tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None }; var l = SceOptions(f.Opt).ToList(); string now = MisStr(at) ?? f.Def as string ?? ""; if (!l.Contains(now)) l.Insert(0, now); for (int i = 0; i < l.Count; i++) o.AddItem(l[i].Length == 0 ? "—" : l[i], i); o.Selected = l.IndexOf(now); o.ItemSelected += i => Put(l[(int)i]); r.AddChild(o); break; }
            case "act": { var o = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None }; for (int i = 0; i < SceActs.Length; i++) o.AddItem(SceActs[i].title, i); string now = SceS(n, "what"); int ix = Array.FindIndex(SceActs, x => x.what == now); o.Selected = ix; o.ItemSelected += i => { var ob = (JsonObject)n; var keep = SceActs[(int)i].f.Select(x => x.Key).ToHashSet(); foreach (var key in ob.Select(x => x.Key).ToList()) if (key is not ("at" or "when" or "times" or "every" or "spread") && !keep.Contains(key)) ob.Remove(key); if (!keep.Contains("who")) ob.Remove("who"); ob["what"] = SceActs[(int)i].what; if (keep.Contains("where") && ob["where"] == null) ob["where"] = SceAhead(12); if (SceActs[(int)i].what is "caught" or "finisher" or "feast") ob["how"] = SceOptions(SceActs[(int)i].what == "finisher" ? "finishers" : "feasts").First(x => x.Length > 0); if (SceActs[(int)i].what == "sting") ob["how"] = "hit"; if (SceActs[(int)i].what == "weather") ob["how"] = "rain"; if (SceActs[(int)i].what == "feel") ob["how"] = "happy"; SceChanged(true); SceForm(); }; r.AddChild(o); break; }
            case "combo": { var e = Text(MisStr(at) ?? "", t => Put(t.Trim()), f.Def is "" ? "" : ""); Menu(e, f.Opt, false); if (f.Key == "clip" || f.Opt == "moves") MisBtn(r, "▶", "Play from here", () => { SceSeek((float)SceN(n, "at")); if (!_scePlaying) ScePlayPause(); }, false); break; }
            case "list": { var e = Text(string.Join(", ", (at as JsonArray)?.Select(x => MisStr(x)) ?? Array.Empty<string>()), t => { var a = new JsonArray(); foreach (var x in t.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) a.Add((JsonNode)x); Put(a.Count > 0 ? a : null); }); Menu(e, f.Opt, true); break; }
            case "vec" or "vec2":
            {
                bool inKey = n is JsonArray; int first = inKey ? int.Parse(f.Key[1..]) : 0; int count = f.Type == "vec2" ? 2 : 3; bool set = inKey || at is JsonArray; double V(int i) => inKey ? SceN(n, "#" + (first + i)) : at is JsonArray a && i < a.Count ? MisNum(a[i]) ?? 0 : 0;
                if (!set) { MisBtn(r, "Not set: set it", f.Tip, () => { ScePut(n, f.Key, SceAhead(10)); SceChanged(); SceForm(); }); break; }
                for (int i = 0; i < count; i++) { int j = i; Num(V(i), -20000, 20000, 0.05, v => { if (inKey) ScePut(n, "#" + (first + j), MisR(v, 2)); else if (SceRead(n, f.Key) is JsonArray a) { while (a.Count <= j) a.Add((JsonNode)0); a[j] = MisR(v, 2); } SceChanged(); }, 84); }
                MisBtn(r, "Pick", "Click the spot on the map", () => ScePickInto(n, f.Key, count), false); if (!inKey && f.Key != "at") MisBtn(r, "✕", "Not set", () => { ScePut(n, f.Key, null); SceChanged(); SceForm(); }, false); break;
            }
            case "deg3" or "int3" or "six" or "pair":
            {
                int count = f.Type == "six" ? 6 : f.Type == "pair" ? 2 : 3; var def = f.Type switch { "int3" => new double[] { 2, 2, 1 }, "six" => new double[] { 1, 1, 1, 4, 4, 3 }, "pair" => new double[] { 3, 7 }, _ => new double[3] }; if (f.Type == "six" && at is not JsonArray) { MisBtn(r, "Once: make it more", f.Tip, () => { ScePut(n, f.Key, new JsonArray(2, 1, 1, 4, 4, 3)); SceChanged(); SceForm(); }); break; }
                for (int i = 0; i < count; i++) { int j = i; Num(at is JsonArray a && i < a.Count ? MisNum(a[i]) ?? 0 : def[i], f.Type is "int3" ? 1 : f.Type == "six" && i < 3 ? 1 : f.Type == "six" ? -500 : f.Type == "pair" ? 0 : -3600, f.Type is "int3" ? 20 : 3600, f.Type is "int3" || f.Type == "six" && i < 3 ? 1 : f.Type is "pair" or "six" ? 0.1 : 1, v => { if (SceRead(n, f.Key) is not JsonArray a2) { a2 = new JsonArray(); foreach (var x in def) a2.Add((JsonNode)x); ScePut(n, f.Key, a2); } while (a2.Count < count) a2.Add((JsonNode)def[a2.Count]); a2[j] = f.Type == "int3" || f.Type == "six" && j < 3 ? (JsonNode)(int)v : MisR(v, 2); SceChanged(); }, f.Type == "six" ? 62 : 84); } break;
            }
            case "size":
            {
                double V(int i) => at is JsonArray a ? i < a.Count ? MisNum(a[i]) ?? 1 : 1 : MisNum(at) ?? 1; for (int i = 0; i < 3; i++) { int j = i; Num(V(i), 0.01, 20000, 0.05, v => { var l = SceRead(n, f.Key) as JsonArray; if (l == null) { double all = MisNum(SceRead(n, f.Key)) ?? 1; l = new JsonArray { MisR(all, 3), MisR(all, 3), MisR(all, 3) }; ScePut(n, f.Key, l); } while (l.Count < 3) l.Add((JsonNode)1); l[j] = MisR(v, 3); SceChanged(); }, 84); } break;
            }
            case "spans": Text(at is JsonArray sp ? string.Join(", ", sp.OfType<JsonArray>().Where(x => x.Count > 1).Select(x => $"{MisFlat(x[0])}-{MisFlat(x[1])}")) : "", t => { var a = new JsonArray(); var ic = System.Globalization.CultureInfo.InvariantCulture; foreach (var x in t.Split(',')) { var p = x.Split('-'); if (p.Length == 2 && double.TryParse(p[0], ic, out double u) && double.TryParse(p[1], ic, out double w)) a.Add((JsonNode)new JsonArray(u, w)); } Put(a.Count > 0 ? a : null); }, "1-4, 6-8"); break;
            case "colour": { string now = MisStr(at) ?? f.Def as string ?? ""; var c = new ColorPickerButton { Color = now.Length > 0 && Color.HtmlIsValid(now) ? new Color(now) : new Color(0.6f, 0.62f, 0.65f), CustomMinimumSize = new Vector2(90, 26), EditAlpha = false, TooltipText = f.Tip, FocusMode = Control.FocusModeEnum.None }; var l = new Label { Text = now.Length > 0 ? now : "not set", Modulate = SceDim }; c.ColorChanged += x => { l.Text = "#" + x.ToHtml(false); Put(l.Text); }; r.AddChild(c); r.AddChild(l); break; }
            case "sound": { var e = Text(MisStr(at) ?? "", t => Put(t.Trim()), "no file"); MisBtn(r, "Choose…", "A sound file on this PC", () => MisPickFile("Choose a sound", new[] { "*.wav, *.ogg, *.mp3 ; Sound" }, false, p => { string nm = System.IO.Path.GetFileName(p); _sceSounds[nm] = p; e.Text = nm; Put(nm); SceForm(); }, _sceFile != null ? System.IO.Path.GetDirectoryName(_sceFile) : null), false); MisBtn(r, "▶", "Listen", () => SceListen(SceS(n, "item")), false); if (SceS(n, "what") == "say") { float len = SceVoiceSeconds(SceS(n, "item"), SceS(n, "text"), (float)SceN(n, "secs", 3)); if (len > 0) r.AddChild(new Label { Text = $"{len:0.0} s", Modulate = SceDim }); } break; }
            case "parts": { var e = Text(at is JsonObject po ? string.Join(", ", po.Select(x => $"{x.Key} {MisFlat(x.Value)}")) : "", t => { var o = new JsonObject(); foreach (var x in t.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) { var p = x.Split(' ', StringSplitOptions.RemoveEmptyEntries); if (p.Length == 2 && double.TryParse(p[1], System.Globalization.CultureInfo.InvariantCulture, out double v)) o[p[0]] = v; } Put(o.Count > 0 ? o : null); }, "smile 0.4, brow_up 0.7"); var m = new MenuButton { Text = "Add ▾", Flat = false }; foreach (var x in new[] { "smile", "brow_up" }.Concat(SceneFace.Parts)) m.GetPopup().AddItem(x); m.GetPopup().IndexPressed += i => { e.Text = (e.Text.Length > 0 ? e.Text + ", " : "") + m.GetPopup().GetItemText((int)i) + " 0.5"; e.EmitSignal(LineEdit.SignalName.TextChanged, e.Text); }; r.AddChild(m); break; }
            case "place":
            {
                Num(SceN(n, "x"), -20000, 20000, 0.1, v => { ScePut(n, "x", MisR(v, 2)); SceChanged(); }, 92); Num(SceN(n, "z"), -20000, 20000, 0.1, v => { ScePut(n, "z", MisR(v, 2)); SceChanged(); }, 92); var h = Num(SceN(n, "y"), -500, 20000, 0.1, v => { ScePut(n, "y", MisR(v, 2)); SceChanged(); }, 92); h.Editable = n["y"] != null; var c = new CheckBox { Text = "height", ButtonPressed = n["y"] != null, TooltipText = "The stage hangs at this height over the sea. Off: it is on the ground", FocusMode = Control.FocusModeEnum.None }; c.Toggled += on => { if (on) ScePut(n, "y", MisR(ScePlaceWorld(n as JsonObject).Y, 1)); else ((JsonObject)n).Remove("y"); SceChanged(); SceForm(); }; r.AddChild(c);
                var q = MisRow(_sceFormBox, "", 118); MisBtn(q, "Pick on the map", "Click where the stage is. It looks away from you", () => ScePick("Click the map where the stage is (Esc cancels).", (p, yaw, up) => { ScePutPlace(n as JsonObject, p, yaw); return false; })); MisBtn(q, "Where I look", "The stage is what the middle of the picture shows", () => { var p = SceHere(); foreach (var key in new[] { "x", "y", "z", "turn" }) { ((JsonObject)n).Remove(key); if (p[key] is { } v) ((JsonObject)n)[key] = v.DeepClone(); } SceChanged(); SceForm(); }); MisBtn(q, "Go there", "The view goes to the stage", () => SceGoTo(ScePlaceWorld(n as JsonObject), (float)SceN(n, "turn"))); break;
            }
            case "camview": MisBtn(r, "From this view", f.Tip, () => { var k = SceCamKey(SceN(n, "#0")); for (int i = 1; i < 7; i++) ScePut(n, "#" + i, k[i].DeepClone()); SceChanged(); SceForm(); }); MisBtn(r, "Go to it", "The view goes to this key", () => { var v = SceCamOf(n as JsonArray); SceFly(v.at, v.look); }); break;
        }
    }
    /// <summary>A key whose time changed goes to its place among the others.</summary>
    void SceResort(JsonNode n)
    {
        if (n.Parent is not JsonArray a) return; string kind = _sceSelKind; int i = a.IndexOf(n); double t = SceTimeOf(n, kind); if (t < 0) return; if ((i == 0 || SceTimeOf(a[i - 1], kind) <= t) && (i == a.Count - 1 || SceTimeOf(a[i + 1], kind) >= t)) return; a.RemoveAt(i); int at = 0; while (at < a.Count && SceTimeOf(a[at], kind) <= t) at++; a.Insert(at, n); SceTreeFill();
    }

    // ================================================================ play bar, checks, files
    void SceBarFill()
    {
        if (_sceShotPick == null) return; _sceShotPick.Clear(); for (int i = 0; i < SceShots().Count; i++) _sceShotPick.AddItem($"{i + 1}  {SceLabel(SceShots()[i], "shot")}", i); if (_sceShot < _sceShotPick.ItemCount) _sceShotPick.Selected = _sceShot; _sceFileLbl.Text = _sceFile == null ? "not saved yet" : System.IO.Path.GetFileName(_sceFile) + (_sceDirty ? " *" : ""); _sceFileLbl.TooltipText = _sceFile ?? "";
    }
    void SceGoShot(int i) { if (i < 0 || i >= SceShots().Count) return; SceSelect(SceShots()[i], "shot"); SceSeek(0); }
    void SceShowCheck()
    {
        if (_sceProbBtn == null) return; _sceProbBtn.Text = _sceWrong.Count == 0 ? "✔ OK" : $"⚠ {_sceWrong.Count}"; _sceProbBtn.Modulate = _sceWrong.Count == 0 ? MisOkCol : _scf == null ? MisErrCol : MisWarnCol; if (!_sceCheckBox.Visible) return;
        _sceCheck.Text = _sceWrong.Count == 0 ? $"[color=#8cf08c]Nothing wrong.[/color]  {_scf?.Shots.Count} shots, {_scf?.Seconds:0.0} s" : string.Join("\n", _sceWrong.Select(w => "[color=#ffc85a]•[/color] " + w.Replace("[", "[lb]")));
    }
    void SceAskLose(Action go)
    {
        if (!_sceDirty || _sceUndo.Count < 2) { go(); return; } var d = new ConfirmationDialog { Title = "Scene Creator", DialogText = "The open scene has changes that are not saved. Go on without them?", OkButtonText = "Go on" }; d.Confirmed += () => { d.QueueFree(); go(); }; d.Canceled += () => d.QueueFree(); AddChild(d); d.PopupCentered();
    }
    void SceOpenUi() => MisPickFile("Open a scene", new[] { "*.json ; Scene" }, false, p => { var r = SceOpen(p); if (r != "ok") { SceSay(r, true); Notify("Scene Creator: " + r, LogWarn); } }, _sceFile != null ? System.IO.Path.GetDirectoryName(_sceFile) : null);
    public string SceOpen(string path)
    {
        try { string text = System.IO.File.ReadAllText(path); var o = MisParseObj(text); if (o["shots"] is not JsonArray) return "this is not a scene: it has no shots"; _sceFile = path; SceLoadText(text); _sceDirty = false; SceBarFill(); CutsceneFile.Read(text, out var wrong); SceSay(wrong.Count == 0 ? "Opened. Press ▶." : $"Opened. {wrong.Count} things are wrong in it: see ⚠."); return "ok"; }
        catch (Exception e) { return "can't open it: " + e.Message; }
    }
    void SceSaveUi(bool saveAs)
    {
        if (_sceFile != null && !saveAs) { SceSay(SceSaveTo(_sceFile)); return; }
        string nm = new string((SceS(_sce, "name") is { Length: > 0 } s ? s : "scene").ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()) + ".json"; MisPickFile("Save the scene", new[] { "*.json ; Scene" }, true, p => SceSay(SceSaveTo(p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? p : p + ".json")), _sceFile != null ? System.IO.Path.GetDirectoryName(_sceFile) : null, nm);
    }
    /// <summary>Writes the scene and copies the sounds it uses beside it.</summary>
    public string SceSaveTo(string path)
    {
        try
        {
            string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)), old = _sceFile != null ? System.IO.Path.GetDirectoryName(_sceFile) : null; int copied = 0; var missing = new List<string>();
            foreach (var s in SceShots()) foreach (var a in s?["do"] as JsonArray ?? new()) if (SceS(a, "what") is "say" or "music" && SceS(a, "item") is { Length: > 0 } item)
            {
                string to = System.IO.Path.Combine(dir, item), from = _sceSounds.TryGetValue(item, out var p) && System.IO.File.Exists(p) ? p : old != null ? System.IO.Path.Combine(old, item) : null; if (from == null || !System.IO.File.Exists(from)) { if (!System.IO.File.Exists(to)) missing.Add(item); continue; }
                if (string.Equals(System.IO.Path.GetFullPath(from), System.IO.Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) continue; System.IO.File.Copy(from, to, true); copied++; _sceSounds[item] = to;
            }
            string tmp = path + ".tmp"; System.IO.File.WriteAllText(tmp, MisFormat(SceTidy(_sce)) + "\n"); System.IO.File.Move(tmp, path, true); _sceFile = path; _sceDirty = false; SceBarFill();
            return $"Saved {System.IO.Path.GetFileName(path)}{(copied > 0 ? $" and {copied} sound{(copied == 1 ? "" : "s")} beside it" : "")}.{(missing.Count > 0 ? " No sound file: " + string.Join(", ", missing.Distinct()) + "." : "")} Drop it on the game's play_cutscene.bat to play it.";
        }
        catch (Exception e) { GD.PrintErr("[scene] save: " + e); return "Can't save it: " + e.Message; }
    }
    // Empty lists are left out of the file.
    static JsonNode SceTidy(JsonNode n)
    {
        if (n is JsonObject o) { var r = new JsonObject(); foreach (var kv in o) if (kv.Value is JsonArray { Count: 0 } && kv.Key != "shots" || kv.Value is JsonObject { Count: 0 }) continue; else r[kv.Key] = SceTidy(kv.Value); return r; }
        if (n is JsonArray a) { var r = new JsonArray(); foreach (var x in a) r.Add(SceTidy(x)); return r; } return n?.DeepClone();
    }
}
