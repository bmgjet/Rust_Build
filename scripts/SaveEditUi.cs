using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RustBuild.Save;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using SVec = System.Numerics.Vector3;

namespace RustBuild;

// Server Save windows: the save panel (file, categories shown, search, save / close, check) and the entity inspector
// (friendly editors for the common fields + every field of the entity as an editable tree). Edits apply to every
// selected save entity that has the field; each is one undo step (SaveEdit.cs SavEdit).
public partial class Main
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ---------------------------------------------------------------- save panel
    PanelContainer _savPanel; Label _savPanelInfo, _savPanelStatus; readonly CheckBox[] _savCatChecks = new CheckBox[SaveClassify.CategoryCount];
    CheckBox _savShowCb; LineEdit _savSearch;

    public void SavShowPanel()
    {
        if (_savPanel == null || !GodotObject.IsInstanceValid(_savPanel)) SavBuildPanel();
        _savPanel.Visible = true; _savPanel.MoveToFront();
        SavPanelRefresh();
    }

    void SavBuildPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _savPanel = new PanelContainer { Name = "ServerSavePanel", Position = new Vector2(vs.X - 420, 90) };
        var box = new VBoxContainer(); box.AddThemeConstantOverride("separation", 5);
        _savPanelInfo = new Label { AutowrapMode = TextServer.AutowrapMode.Off, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(380, 0), MouseFilter = Control.MouseFilterEnum.Pass };
        box.AddChild(_savPanelInfo);
        _savShowCb = new CheckBox { Text = "Show server save entities", ButtonPressed = _savShow };
        _savShowCb.Toggled += on => { SavSetShown(on); SavPanelRefresh(); };
        box.AddChild(_savShowCb);
        var grid = new GridContainer { Columns = 2 };
        for (int c = 0; c < SaveClassify.CategoryCount; c++)
        {
            int cc = c;
            var cb = new CheckBox { Text = SaveClassify.CategoryNames[c], ButtonPressed = _savCatOn[c], SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cb.AddThemeColorOverride("font_color", SavCatColor[c].Lerp(Colors.White, 0.45f));
            cb.Toggled += on => { SavSetCategoryVisible(cc, on); SavPanelRefresh(); };
            _savCatChecks[c] = cb; grid.AddChild(cb);
        }
        box.AddChild(grid);
        var ab = new HBoxContainer();
        var all = new Button { Text = "All" }; all.Pressed += () => { for (int c = 0; c < SaveClassify.CategoryCount; c++) SavSetCategoryVisible(c, true); SavPanelRefresh(); };
        var none = new Button { Text = "None" }; none.Pressed += () => { for (int c = 0; c < SaveClassify.CategoryCount; c++) SavSetCategoryVisible(c, false); SavPanelRefresh(); };
        var pl = new Button { Text = "Player-made only", TooltipText = "Show only what players built, own or carry" };
        pl.Pressed += () => { for (int c = 0; c < SaveClassify.CategoryCount; c++) SavSetCategoryVisible(c, c is (int)SaveCategory.Player or (int)SaveCategory.Building or (int)SaveCategory.Deployable or (int)SaveCategory.Storage or (int)SaveCategory.Electrical or (int)SaveCategory.Vehicle); SavPanelRefresh(); };
        ab.AddChild(all); ab.AddChild(none); ab.AddChild(pl);
        box.AddChild(ab);
        var sh = new HBoxContainer();
        _savSearch = new LineEdit { PlaceholderText = "Find: entity id, SteamID, player or prefab name", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _savSearch.TextSubmitted += t => SavFind(t);
        var fb = new Button { Text = "Find" }; fb.Pressed += () => SavFind(_savSearch.Text);
        sh.AddChild(_savSearch); sh.AddChild(fb);
        box.AddChild(sh);
        var bh = new HBoxContainer();
        var save = new Button { Text = "Save .sav" }; save.Pressed += () => SavSaveMenu(false);
        var saveAs = new Button { Text = "Save As…" }; saveAs.Pressed += () => SavSaveMenu(true);
        var check = new Button { Text = "Check against map…", TooltipText = "Entities now inside terrain, under water, floating, inside monuments, outside the map, missing prefabs, orphaned children" };
        check.Pressed += () => SavCheckShow();
        var close = new Button { Text = "Close" }; close.Pressed += SavCloseMenu;
        var regen = new Button { Text = "Regenerate world…", TooltipText = "Rebuild the world (monument parts, spawns) for the edited map and keep everything players own" };
        regen.Pressed += SavRegenShow;
        bh.AddChild(save); bh.AddChild(saveAs); bh.AddChild(check); bh.AddChild(regen); bh.AddChild(close);
        box.AddChild(bh);
        _savPanelStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0), Modulate = new Color(0.75f, 0.85f, 1f) };
        box.AddChild(_savPanelStatus);
        _savPanel.AddChild(box);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_savPanel);
        MakeFloating(_savPanel, "Server Save", 400, 0);
    }

    void SavPanelRefresh()
    {
        if (_savPanel == null || !GodotObject.IsInstanceValid(_savPanel)) return;
        if (_sav == null) { _savPanelInfo.Text = "No server save open.\nFile ▸ Server Save ▸ Open .sav… (open its map first)"; _savPanelInfo.TooltipText = ""; }
        else
        {
            // two fixed lines (the window never changes size); the details are the tooltip
            int own = _sav.Entities.Count(e => !e.Deleted && e.Ownership == SaveOwnership.Player);
            string t = $"{(SavIsDirty() ? "● " : "")}{System.IO.Path.GetFileName(_savPath)}\n{_sav.Count:N0} entities · {own:N0} by players";
            if (_savPanelInfo.Text != t) _savPanelInfo.Text = t;
            _savPanelInfo.TooltipText = $"{_savPath}{(SavIsDirty() ? "\n● unsaved changes" : "")}\n{_savMatchInfo}"
                + (_savSrv != null && _savSrv.Found.Count > 0 ? $"\nServer data next to it (read only): {_savSrv.Names.Count} player names, {_savSrv.States.Count} player states, {_savSrv.Files.Count} sign / photo images" : "");
            var cc = _sav.CategoryCounts();
            for (int c = 0; c < SaveClassify.CategoryCount; c++) if (_savCatChecks[c] != null) { _savCatChecks[c].SetPressedNoSignal(_savCatOn[c]); _savCatChecks[c].Text = $"{SaveClassify.CategoryNames[c]} ({cc[c]})"; _savCatChecks[c].Visible = cc[c] > 0; }
        }
        _savShowCb?.SetPressedNoSignal(_savShow);
        if (_savPanelStatus != null) _savPanelStatus.Text = _savLastMsg;
    }

    public string SavFind(string q)
    {
        if (_sav == null || string.IsNullOrWhiteSpace(q)) return "nothing";
        q = q.Trim();
        List<SavView> hits;
        if (ulong.TryParse(q, out var num))
            hits = _savV.Where(v => !v.E.Deleted && (v.E.Uid == num || v.E.OwnerId == num || v.E.UserId == num || v.E.CorpsePlayerId == num)).ToList();
        else
            hits = _savV.Where(v => !v.E.Deleted && ((v.E.PlayerName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || System.IO.Path.GetFileNameWithoutExtension(v.E.Path ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        if (hits.Count == 0) return SavMsg($"find '{q}': nothing");
        var shown = hits.Take(500).ToList();
        foreach (var v in shown) if (!_savCatOn[v.Cat]) SavSetCategoryVisible(v.Cat, true);
        SavSelectViews(shown);
        var c = shown[0].Pivot != null ? shown[0].Pivot.GlobalPosition : shown[0].World.Origin;
        FocusEntity(c, 25f);
        SavPanelRefresh();
        return SavMsg($"find '{q}': {hits.Count} match(es){(hits.Count > shown.Count ? $", first {shown.Count} selected" : " selected")}");
    }

    // ---------------------------------------------------------------- entity inspector
    PanelContainer _savInsp; VBoxContainer _savInspBox; Label _savInspHead; Tree _savTree; SavView _savInspFor; bool _savInspBuilding;
    Dictionary<int, ItemDef> _itemById;

    ItemDef SavItemDef(int id)
    {
        if (_itemById == null) { _itemById = new(); foreach (var d in ItemCatalog()) if (d.Id != 0) _itemById.TryAdd(d.Id, d); }
        return _itemById.TryGetValue(id, out var x) ? x : null;
    }
    string SavItemName(int id) => SavItemDef(id)?.Name ?? $"item {id}";

    // A SteamID's name: the server's player.identities database, else a player of the save.
    string SavPlayerName(ulong id)
    {
        if (id == 0) return null;
        var n = _savSrv?.NameOf(id);
        if (n != null) return n;
        foreach (var v in _savV) if (v.E.IsPlayer && v.E.UserId == id && !string.IsNullOrEmpty(v.E.PlayerName)) return v.E.PlayerName;
        return null;
    }

    void SavOnPrimarySelect(Inst ins)
    {
        var v = SavViewOf(ins);
        if (v == null || v.E.Deleted) { SavInspHide(); return; }
        if (_savInsp == null || !GodotObject.IsInstanceValid(_savInsp)) SavBuildInsp();
        _savInsp.Visible = true;
        _savInspFor = v;
        SavInspRefresh();
    }

    void SavInspHide() { if (_savInsp != null && GodotObject.IsInstanceValid(_savInsp)) _savInsp.Visible = false; _savInspFor = null; }

    void SavBuildInsp()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _savInsp = new PanelContainer { Name = "SaveEntityPanel", Position = new Vector2(Mathf.Max(8, vs.X - 900), 90) };
        var outer = new VBoxContainer();
        _savInspHead = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) };
        _savInspHead.AddThemeColorOverride("font_color", new Color(1f, 0.9f, 0.6f));
        outer.AddChild(_savInspHead);
        var sc = new ScrollContainer { CustomMinimumSize = new Vector2(440, Mathf.Min(640f, vs.Y * 0.7f)), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _savInspBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _savInspBox.AddThemeConstantOverride("separation", 4);
        sc.AddChild(_savInspBox);
        outer.AddChild(sc);
        _savInsp.AddChild(outer);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_savInsp);
        MakeFloating(_savInsp, "Server Save Entity", 460, 0);
    }

    // Rebuilt on every change (cheap: one entity); the field tree keeps its expanded state by path.
    void SavInspRefresh()
    {
        SavPanelRefresh();
        if (_savInsp == null || !_savInsp.Visible || _savInspFor == null || _savInspBuilding) return;
        var v = _savInspFor;
        if (v.E.Deleted) { SavInspHide(); return; }
        _savInspBuilding = true;
        try { SavFillInsp(v); }
        catch (Exception ex) { GD.PrintErr("[sav] inspector: " + ex); }
        finally { _savInspBuilding = false; }
    }

    readonly HashSet<string> _savTreeOpen = new() { "" };

    void SavFillInsp(SavView v)
    {
        var e = v.E;
        int nsel = SavSelected().Count;
        _savInspHead.Text = $"{System.IO.Path.GetFileNameWithoutExtension(e.Path ?? $"prefab {e.PrefabId}")}" + (nsel > 1 ? $"   ({nsel} selected — edits apply to all)" : "");
        foreach (var c in _savInspBox.GetChildren()) { _savInspBox.RemoveChild(c); c.QueueFree(); }
        var info = new Label { AutowrapMode = TextServer.AutowrapMode.Arbitrary, CustomMinimumSize = new Vector2(420, 0) };
        info.AddThemeFontSizeOverride("font_size", 12);
        var wp = v.Pivot != null && GodotObject.IsInstanceValid(v.Pivot) ? v.Pivot.GlobalPosition : v.World.Origin;
        info.Text = $"{e.Path ?? "(prefab not in this game version)"}\nid {e.Uid} · {SaveClassify.CategoryNames[(int)e.Category]} · {(e.Ownership == SaveOwnership.Player ? "player-made" : e.Ownership == SaveOwnership.System ? "server system" : "world")}"
            + (e.Parent != null ? $" · child of {e.Parent.Uid} ({System.IO.Path.GetFileNameWithoutExtension(e.Parent.Path ?? "?")})" : e.ParentUid != 0 ? $" · parent {e.ParentUid} missing" : "")
            + (e.Children.Count > 0 ? $" · {e.Children.Count(c => !c.Deleted)} children" : "")
            + $"\nposition {wp.X:F1}, {wp.Y:F1}, {-wp.Z:F1}" + (e.IsNew ? " · new copy" : e.IsDirty ? " · edited" : "") + (e.ParseError != null ? $"\nunreadable ({e.ParseError}) — kept as it is" : "");
        _savInspBox.AddChild(info);
        // actions
        var ab = new HFlowContainer();
        Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; ab.AddChild(b); return b; }
        B("Focus", "Fly the camera to it", () => FocusEntity(v.Pivot != null ? v.Pivot.GlobalPosition : v.World.Origin, 20f));
        B("Drop to ground", "Put the selected entities (or their whole building) on the terrain", () => SavDropToGround(SavSelectedRoots()));
        if (e.BuildingId != 0) B("Select building", $"Every block and deployable of building {e.BuildingId}", () => { SavSelectViews(SavBuildingOf(v)); SavMsg($"building {e.BuildingId}: {SavBuildingOf(v).Count} entities selected"); });
        if (e.Children.Count > 0) B("Select children", "", () => SavSelectViews(e.Children.Where(c => !c.Deleted).Select(c => _savOf[c]).ToList()));
        if (e.Parent != null) B("Select parent", "", () => SavSelectViews(new List<SavView> { _savOf[e.Parent] }));
        B("Duplicate", "Copy with new ids, 5 m away", SavDuplicateSelected);
        B("Delete", "Remove from the save (with its children)", SavDeleteSelected);
        _savInspBox.AddChild(ab);
        if (e.ParseError != null) return;
        var t = e.Tree;
        var grid = new GridContainer { Columns = 2 }; grid.AddThemeConstantOverride("h_separation", 8);
        void Row(string label, string val, string tip, Action<string> commit)
        {
            grid.AddChild(new Label { Text = label, TooltipText = tip ?? "", MouseFilter = Control.MouseFilterEnum.Pass, CustomMinimumSize = new Vector2(150, 0) });
            var le = new LineEdit { Text = val, CustomMinimumSize = new Vector2(240, 0), TooltipText = tip ?? "" };
            void Done() { if (le.Text != val) commit(le.Text.Trim()); }
            le.TextSubmitted += _ => Done(); le.FocusExited += Done;
            grid.AddChild(le);
        }
        void Check(string label, bool on, string tip, Action<bool> set)
        {
            grid.AddChild(new Label { Text = label, TooltipText = tip ?? "", MouseFilter = Control.MouseFilterEnum.Pass });
            var cb = new CheckBox { ButtonPressed = on, TooltipText = tip ?? "" }; cb.Toggled += x => set(x); grid.AddChild(cb);
        }
        var sel = SavSelected(); if (!sel.Contains(v)) sel.Insert(0, v);
        static bool F(string s, out float f) => float.TryParse(s, NumberStyles.Float, Inv, out f);
        string Fs(float f) => float.IsNaN(f) ? "" : f.ToString("0.###", Inv);
        if (!float.IsNaN(e.Health))
        {
            Row("Health", Fs(e.Health), "Current health", s => { if (F(s, out var f)) SavEdit(sel.Where(x => !float.IsNaN(x.E.Health)).ToList(), "set health", x => x.SetHealth(f)); });
            if (e.Has("baseCombat")) Row("Max health override", Fs(t.Sub("baseCombat")?.GetFloat("maxHealthOverride") ?? 0), "0 = the prefab's own max health", s => { if (F(s, out var f)) SavEdit(sel.Where(x => x.E.Has("baseCombat")).ToList(), "set max health", x => x.Tree.EnsureSub("baseCombat").SetFloat("maxHealthOverride", f)); });
        }
        if (!e.IsPlayer) Row("Owner SteamID", e.OwnerId == 0 ? "" : e.OwnerId.ToString(Inv), "Player who placed / owns it (empty = nobody)", s => { ulong id = 0; if (s == "" || ulong.TryParse(s, out id)) SavEdit(sel, "set owner", x => x.SetOwner(id)); });
        if (!e.IsPlayer && SavPlayerName(e.OwnerId) is string ownerName) { grid.AddChild(new Label { Text = "Owner name" }); grid.AddChild(new Label { Text = ownerName, Modulate = new Color(0.85f, 0.9f, 1f) }); }
        if (e.IsBlock)
        {
            grid.AddChild(new Label { Text = "Building grade" });
            var ob = new OptionButton(); foreach (var g in GradeNames) ob.AddItem(g);
            ob.Selected = Mathf.Clamp(e.Grade, 0, GradeNames.Length - 1);
            ob.ItemSelected += ix => SavEdit(sel.Where(x => x.E.IsBlock).ToList(), "set grade", x => x.SetGrade((int)ix));
            grid.AddChild(ob);
        }
        if (e.BuildingId != 0 || e.Has("decayEntity")) Row("Building ID", e.BuildingId.ToString(Inv), "Blocks with the same id form one building (tool cupboard, decay)", s => { if (uint.TryParse(s, out var b)) SavEdit(sel.Where(x => x.E.Has("decayEntity") || x.E.IsBlock).ToList(), "set building id", x => x.SetBuildingId(b)); });
        Row("Skin", e.SkinId.ToString(Inv), "Workshop skin id (0 = default)", s => { if (ulong.TryParse(s, out var k)) SavEdit(sel, "set skin", x => x.SetSkin(k)); });
        { var sle = (LineEdit)grid.GetChild(grid.GetChildCount() - 1); WsWatchEdit(sle, true); SkinPickerEdit(sle, SkKItem); }   // WorkshopSkins.cs, SkinPicker.cs
        Row("Flags", e.Flags.ToString(Inv), "BaseEntity flags (On 2, Open 8, Locked 16, Disabled 64, Broken 4096…)", s => { if (int.TryParse(s, out var fl)) SavEdit(sel, "set flags", x => x.SetFlags(fl)); });
        bool flagged = e.Category is not (SaveCategory.Tree or SaveCategory.Bush or SaveCategory.Ore or SaveCategory.Log or SaveCategory.Collectible or SaveCategory.Building);
        if (flagged) Check("On", (e.Flags & 2) != 0, "Flag On (lights, furnaces, turrets…)", on => SavEdit(sel, "flag on", x => x.SetFlags(on ? x.Flags | 2 : x.Flags & ~2)));
        if (flagged) Check("Open", (e.Flags & 8) != 0, "Flag Open (doors, boxes)", on => SavEdit(sel, "flag open", x => x.SetFlags(on ? x.Flags | 8 : x.Flags & ~8)));
        if (flagged) Check("Locked", (e.Flags & 16) != 0, "Flag Locked (locks)", on => SavEdit(sel, "flag locked", x => x.SetFlags(on ? x.Flags | 16 : x.Flags & ~16)));
        // locks
        if (t.Sub("codeLock") is PbMessage cl)
        {
            var pv = cl.Sub("pv");
            Row("Lock code", pv?.GetString("code") ?? "", "Code lock code (4 digits)", s => SavEdit(sel.Where(x => x.E.Has("codeLock")).ToList(), "set lock code", x => { var c = x.Tree.EnsureSub("codeLock"); c.EnsureSub("pv").SetString("code", s); c.SetBool("hasCode", s != ""); }));
            Row("Guest code", pv?.GetString("guestCode") ?? "", "", s => SavEdit(sel.Where(x => x.E.Has("codeLock")).ToList(), "set guest code", x => { var c = x.Tree.EnsureSub("codeLock"); c.EnsureSub("pv").SetString("guestCode", s == "" ? null : s); c.SetBool("hasGuestCode", s != ""); }));
            Row("Authorized SteamIDs", string.Join(", ", pv?.All("users").Select(f => f.Raw) ?? Enumerable.Empty<ulong>()), "Comma separated", s => SavEdit(sel.Where(x => x.E.Has("codeLock")).ToList(), "set lock users", x => SavSetIdList(x.Tree.EnsureSub("codeLock").EnsureSub("pv"), "users", s)));
        }
        if (t.Sub("keyLock") is PbMessage kl) Row("Key code", kl.GetInt("code").ToString(Inv), "Key lock code (keys with this code open it)", s => { if (int.TryParse(s, out var k)) SavEdit(sel.Where(x => x.E.Has("keyLock")).ToList(), "set key code", x => x.Tree.EnsureSub("keyLock").SetInt("code", k)); });
        if (t.Sub("buildingPrivilege") is PbMessage bp)
            Row("Authorized (TC)", string.Join(", ", bp.All("users").Select(f => f.Msg?.GetU64("userid") ?? 0)), "SteamIDs authorized on this tool cupboard, comma separated", s => SavEdit(sel.Where(x => x.E.Has("buildingPrivilege")).ToList(), "set cupboard users", x => SavSetTcUsers(x.Tree.EnsureSub("buildingPrivilege"), s)));
        if (t.Sub("sleepingBag") is PbMessage sb)
        {
            Row("Bag name", sb.GetString("name") ?? "", "", s => SavEdit(sel.Where(x => x.E.Has("sleepingBag")).ToList(), "set bag name", x => x.Tree.EnsureSub("sleepingBag").SetString("name", s)));
            Row("Assigned to (SteamID)", sb.GetU64("deployerID").ToString(Inv), "Player who respawns here", s => { if (ulong.TryParse(s, out var id)) SavEdit(sel.Where(x => x.E.Has("sleepingBag")).ToList(), "set bag owner", x => x.Tree.EnsureSub("sleepingBag").SetU64("deployerID", id)); });
        }
        // player
        if (e.IsPlayer && t.Sub("basePlayer") is PbMessage bpl)
        {
            Row("Player name", bpl.GetString("name") ?? "", "", s => SavEdit(new List<SavView> { v }, "set player name", x => x.SetPlayerName(s)));
            Row("SteamID", bpl.GetU64("userid").ToString(Inv), "", null);
            ulong uid0 = bpl.GetU64("userid");
            if (_savSrv?.NameOf(uid0) is string dbName && dbName != bpl.GetString("name")) { grid.AddChild(new Label { Text = "Name (server records)" }); grid.AddChild(new Label { Text = dbName, Modulate = new Color(0.85f, 0.9f, 1f) }); }
            if (_savSrv?.BlueprintInfo(uid0) is PbMessage bpi) { grid.AddChild(new Label { Text = "Blueprints learned" }); grid.AddChild(new Label { Text = $"{bpi.All("unlockedItems").Count()} (player.blueprints, read only)" }); }
            if (_savSrv?.State(uid0) is PbMessage pst) { grid.AddChild(new Label { Text = "Player state" }); grid.AddChild(new Label { Text = $"{pst.All("pointsOfInterest").Count()} map notes{(pst.Sub("deathMarker") != null ? ", death marker" : "")}{(pst.Sub("missions") != null ? ", missions" : "")} (player.states, read only)", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(240, 0) }); }
            var met = bpl.Sub("metabolism");
            void Met(string label, string field, string tip) => Row(label, Fs(met?.GetFloat(field) ?? 0), tip, s => { if (F(s, out var f)) SavEdit(sel.Where(x => x.E.IsPlayer).ToList(), "set " + field, x => x.Tree.EnsureSub("basePlayer").EnsureSub("metabolism").SetFloat(field, f)); });
            Met("Food (calories)", "calories", "0–500");
            Met("Water (hydration)", "hydration", "0–250");
            Met("Radiation", "radiation_poisoning", "");
            Met("Bleeding", "bleeding", "");
            int pf = (int)bpl.GetInt("playerFlags");
            Check("Sleeping", (pf & 0x10) != 0, "Sleepers lie where they logged out", on => SavEdit(sel.Where(x => x.E.IsPlayer).ToList(), "set sleeping", x => { var b = x.Tree.EnsureSub("basePlayer"); int f = (int)b.GetInt("playerFlags"); b.SetInt("playerFlags", on ? f | 0x10 : f & ~0x10); }));
            Check("Wounded", (pf & 0x40) != 0, "", on => SavEdit(sel.Where(x => x.E.IsPlayer).ToList(), "set wounded", x => { var b = x.Tree.EnsureSub("basePlayer"); int f = (int)b.GetInt("playerFlags"); b.SetInt("playerFlags", on ? f | 0x40 : f & ~0x40); }));
        }
        // position (world, Unity axes)
        Row("Position X Y Z", $"{wp.X.ToString("0.##", Inv)} {wp.Y.ToString("0.##", Inv)} {(-wp.Z).ToString("0.##", Inv)}", "World position (moves the entity and its children)", s =>
        {
            var p = s.Replace(",", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 3 && F(p[0], out var x) && F(p[1], out var y) && F(p[2], out var z)) SavMoveTo(v, new Vector3(x, y, -z));
        });
        _savInspBox.AddChild(grid);
        // inventories
        try { foreach (var (label, cont) in e.Containers()) SavAddContainerUi(v, label, cont); } catch (Exception ex) { GD.PrintErr("[sav] containers: " + ex.Message); }
        SavAddImagesUi(e);
        if (t.Sub("worldItem")?.Sub("item") is PbMessage wi)
        {
            var it = new SaveItem(wi, null);
            _savInspBox.AddChild(new Label { Text = $"Dropped item: {SavItemName(it.ItemId)} ×{it.Amount}" });
        }
        // every field
        _savInspBox.AddChild(new Label { Text = "All fields (double-click a value to edit)", Modulate = new Color(0.8f, 0.9f, 1f) });
        _savTree = new Tree { Columns = 2, HideRoot = true, CustomMinimumSize = new Vector2(420, 360), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SelectMode = Tree.SelectModeEnum.Row };
        _savTree.SetColumnExpandRatio(0, 3); _savTree.SetColumnExpandRatio(1, 2);
        var root = _savTree.CreateItem();
        SavTreeFill(root, t, "", 0);
        _savTree.ItemEdited += () => SavTreeEdited(v);
        _savTree.ItemCollapsed += it => { string p = it.GetMetadata(0).AsString(); if (it.Collapsed) _savTreeOpen.Remove(p); else _savTreeOpen.Add(p); };
        _savInspBox.AddChild(_savTree);
    }

    // Sign / picture frame / paintable images the server keeps in sv.files (by entity id), shown read-only.
    void SavAddImagesUi(SaveEntity e)
    {
        if (_savSrv == null || _savSrv.Files.Count == 0) return;
        bool imageEnt = e.Has("sign") || e.Has("paintableSign") || e.Has("photoFrame") || e.Has("photo") || e.Has("neonSign") || e.Has("headData") || e.Has("skullTrophy");
        var files = _savSrv.FilesOf(e.Uid).ToList();
        if (files.Count == 0) { if (imageEnt) _savInspBox.AddChild(new Label { Text = "No image stored for it on the server (sv.files)." }); return; }
        _savInspBox.AddChild(new Label { Text = $"Images on the server (sv.files, read only): {files.Count}", Modulate = new Color(0.8f, 1f, 0.8f) });
        var flow = new HFlowContainer();
        foreach (var (crc, type, part, data) in files)
        {
            var img = new Image();
            var err = type == 1 ? img.LoadJpgFromBuffer(data) : type == 0 ? img.LoadPngFromBuffer(data) : Error.Unavailable;
            if (err != Error.Ok) { flow.AddChild(new Label { Text = $"part {part}: {(type == 2 ? "sound" : "data")} {data.Length} bytes" }); continue; }
            flow.AddChild(new TextureRect { Texture = ImageTexture.CreateFromImage(img), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, CustomMinimumSize = new Vector2(196, 128), TooltipText = $"part {part}, {img.GetWidth()}×{img.GetHeight()}, crc {crc}" });
        }
        _savInspBox.AddChild(flow);
    }

    static void SavSetIdList(PbMessage m, string field, string list)
    {
        m.RemoveAll(field);
        foreach (var s in list.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            if (ulong.TryParse(s, out var id)) m.Insert(m.Def[field]).SetRaw(id);
    }

    static void SavSetTcUsers(PbMessage bp, string list)
    {
        var keep = bp.All("users").Where(f => f.Msg != null).ToDictionary(f => f.Msg.GetU64("userid"), f => f.Msg.GetString("username"));
        bp.RemoveAll("users");
        foreach (var s in list.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!ulong.TryParse(s, out var id)) continue;
            var u = bp.Insert(bp.Def["users"]).Msg;
            u.SetString("username", keep.TryGetValue(id, out var n) && n != null ? n : id.ToString(Inv));
            u.SetU64("userid", id);
        }
    }

    void SavAddContainerUi(SavView v, string label, PbMessage cont)
    {
        var items = SaveItems.Items(cont);
        int slots = SaveItems.Slots(cont);
        var head = new Label { Text = $"{label}: {items.Count} item(s){(slots > 0 ? $" / {slots} slots" : "")}", Modulate = new Color(0.8f, 1f, 0.8f) };
        _savInspBox.AddChild(head);
        var g = new GridContainer { Columns = 5 }; g.AddThemeConstantOverride("h_separation", 4);
        int ci = v.E.Containers().FindIndex(c => ReferenceEquals(c.container, cont));
        // edits find the container again by index (trees are re-parsed by undo)
        PbMessage Cont(SaveEntity e) { var l = e.Containers(); return ci >= 0 && ci < l.Count ? l[ci].container : null; }
        foreach (var it in items.OrderBy(i => i.Slot))
        {
            ulong uid = it.Uid;
            SaveItem Find(SaveEntity e) => SaveItems.Items(Cont(e)).FirstOrDefault(x => x.Uid == uid);
            var nm = new Label { Text = $"{it.Slot}: {SavItemName(it.ItemId)}{(it.IsBlueprint ? $" blueprint ({SavItemName(it.BlueprintTarget)})" : "")}", CustomMinimumSize = new Vector2(170, 0), TooltipText = $"item id {it.ItemId}, uid {it.Uid}", MouseFilter = Control.MouseFilterEnum.Pass, ClipText = true };
            g.AddChild(nm);
            LineEdit Num(string val, string tip, Action<SaveItem, string> set)
            {
                var le = new LineEdit { Text = val, CustomMinimumSize = new Vector2(60, 0), TooltipText = tip };
                void Done() { if (le.Text != val) SavEdit(new List<SavView> { v }, "edit item", e => { var x = Find(e); if (x != null) set(x, le.Text.Trim()); }); }
                le.TextSubmitted += _ => Done(); le.FocusExited += Done;
                g.AddChild(le); return le;
            }
            Num(it.Amount.ToString(Inv), "Amount", (x, s) => { if (int.TryParse(s, out var a) && a > 0) x.Amount = a; });
            if (it.HasCondition) Num(it.Condition.ToString("0.#", Inv), $"Condition (max {it.MaxCondition:0.#})", (x, s) => { if (float.TryParse(s, NumberStyles.Float, Inv, out var c)) x.SetCondition(c, 0f); });
            else g.AddChild(new Label { Text = "" });
            { var sle = Num(it.Skin.ToString(Inv), "Skin id", (x, s) => { if (ulong.TryParse(s, out var k)) x.Skin = k; }); WsWatchEdit(sle, true); var sit = it; SkinPickerEdit(sle, SkKItem, () => SavItemName(sit.ItemId)); }   // WorkshopSkins.cs, SkinPicker.cs
            var rm = new Button { Text = "✕", TooltipText = "Remove this item", FocusMode = Control.FocusModeEnum.None };
            rm.Pressed += () => SavEdit(new List<SavView> { v }, "remove item", e => { var x = Find(e); if (x != null) SaveItems.Remove(x); });
            g.AddChild(rm);
        }
        _savInspBox.AddChild(g);
        var add = new HBoxContainer();
        var what = new LineEdit { PlaceholderText = "add item: name or short name", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var amt = new LineEdit { Text = "1", CustomMinimumSize = new Vector2(60, 0), TooltipText = "Amount" };
        var ab = new Button { Text = "Add", FocusMode = Control.FocusModeEnum.None };
        void DoAdd()
        {
            var def = SavFindItem(what.Text);
            if (def == null) { SavMsg($"no item called '{what.Text}'"); return; }
            int n = int.TryParse(amt.Text, out var a) ? Math.Max(1, a) : 1;
            bool full = false;
            SavEdit(new List<SavView> { v }, "add item", e => { var c = Cont(e); if (c == null || SaveItems.Add(_sav, c, def.Id, n) == null) full = true; });
            SavMsg(full ? $"{label} is full" : $"added {n} × {def.Name}");
        }
        what.TextSubmitted += _ => DoAdd(); ab.Pressed += DoAdd;
        add.AddChild(what); add.AddChild(amt); add.AddChild(ab);
        _savInspBox.AddChild(add);
    }

    ItemDef SavFindItem(string q)
    {
        q = (q ?? "").Trim();
        if (q == "") return null;
        var cat = ItemCatalog();
        return cat.FirstOrDefault(d => d.Id != 0 && d.Short.Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? cat.FirstOrDefault(d => d.Id != 0 && d.Name.Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? cat.Where(d => d.Id != 0 && (d.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || d.Short.Contains(q, StringComparison.OrdinalIgnoreCase))).OrderBy(d => d.Name.Length).FirstOrDefault();
    }

    // ---------------------------------------------------------------- generic field tree
    void SavTreeFill(TreeItem parent, PbMessage m, string path, int depth)
    {
        if (m == null || depth > 24) return;
        var counts = new Dictionary<uint, int>();
        for (int i = 0; i < m.Fields.Count; i++)
        {
            var f = m.Fields[i];
            counts[f.Num] = counts.TryGetValue(f.Num, out int c) ? c + 1 : 1;
            string p = path + "/" + i;
            var it = _savTree.CreateItem(parent);
            string nm = f.Name + (f.Def?.Repeated == true ? $"[{counts[f.Num] - 1}]" : "");
            it.SetText(0, nm);
            it.SetMetadata(0, p);
            it.SetTooltipText(0, $"field {f.Num} {f.Def?.Kind.ToString() ?? f.Wire.ToString()} {f.Def?.Cast}");
            PbMessage sub = null;
            if (f.IsMessage) { try { sub = f.Msg; } catch { } }
            if (sub != null)
            {
                it.SetText(1, SavTreeSummary(f, sub));
                it.SetCustomColor(1, new Color(0.7f, 0.75f, 0.85f));
                it.Collapsed = !_savTreeOpen.Contains(p);
                SavTreeFill(it, sub, p, depth + 1);
            }
            else
            {
                string val = f.Display();
                if (f.Def?.Name == "itemid" && m.Def?.Short == "Item") val += $"  ({SavItemName(f.Int)})";
                if (f.Def?.Name == "prefabID" || f.Def?.Name == "prefabId") val += $"  ({System.IO.Path.GetFileNameWithoutExtension(pool?.TryGet(f.UInt) ?? "?")})";
                it.SetText(1, val);
                it.SetEditable(1, f.Def != null && f.Def.Kind != K.Bytes);
            }
        }
    }

    string SavTreeSummary(PbField f, PbMessage sub)
    {
        if (f.Def?.SubName == "UnityEngine.Vector3") return $"({sub.GetFloat("x"):0.###}, {sub.GetFloat("y"):0.###}, {sub.GetFloat("z"):0.###})";
        if (f.Def?.SubName == "ProtoBuf.Item") return $"{SavItemName((int)sub.GetInt("itemid"))} ×{sub.GetInt("amount")}";
        return $"{f.Def?.Sub?.Short ?? "message"} ({sub.Fields.Count})";
    }

    void SavTreeEdited(SavView v)
    {
        var it = _savTree.GetEdited();
        if (it == null) return;
        string path = it.GetMetadata(0).AsString(); string text = it.GetText(1).Trim();
        int paren = text.IndexOf("  (", StringComparison.Ordinal); if (paren > 0) text = text[..paren];
        Callable.From(() => SavEdit(new List<SavView> { v }, "edit field", e =>
        {
            var idx = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            PbMessage m = e.Tree; PbField f = null;
            for (int k = 0; k < idx.Length; k++) { f = m.Fields[idx[k]]; if (k < idx.Length - 1) m = f.Msg; }
            if (f?.Def == null) return;
            switch (f.Def.Kind)
            {
                case K.Float: if (float.TryParse(text, NumberStyles.Float, Inv, out var fl)) f.SetFloat(fl); break;
                case K.Double: if (double.TryParse(text, NumberStyles.Float, Inv, out var db)) f.SetDouble(db); break;
                case K.Bool: f.SetBool(text is "true" or "1" or "True"); break;
                case K.String: f.SetString(text); break;
                case K.ZInt32: if (int.TryParse(text, out var zi)) f.SetInt(zi); break;
                case K.U32: if (uint.TryParse(text, out var u32)) f.SetRaw(u32); break;
                default:
                    if (f.Def.Signed) { if (long.TryParse(text, out var sl)) f.SetRaw((ulong)(f.Def.Cast == "int" ? (long)(int)sl : sl)); }
                    else if (ulong.TryParse(text, out var ul)) f.SetRaw(ul);
                    break;
            }
        })).CallDeferred();
    }

    // ---------------------------------------------------------------- moves
    void SavMoveTo(SavView v, Vector3 world)
    {
        SavPromote(v);
        if (v.Pivot == null) return;
        var before = v.Pivot.GlobalTransform; var after = new GTransform(before.Basis, world);
        v.Pivot.GlobalTransform = after;
        Push(new TransformOp(this, v.Ins, before, after));
        if (_selected == v.Ins) SetPrimaryBox(v.Ins);
        SavInspRefresh();
    }

    // Entities onto the terrain; anything of a building moves its whole building by one offset so the lowest
    // foundation rests on the ground. One undo step.
    int SavDropToGround(List<SavView> vs)
    {
        var ops = new List<IUndoable>(); var done = new HashSet<SavView>();
        foreach (var v0 in vs)
        {
            var group = v0.E.BuildingId != 0 ? SavBuildingOf(v0) : new List<SavView> { v0.E.Parent == null ? v0 : _savOf[v0.E.Root] };
            if (group.Any(done.Contains)) continue;
            foreach (var g in group) { SavPromote(g); done.Add(g); }
            var feet = group.Where(g => g.E.IsBlock && (g.E.Path ?? "").Contains("foundation")).ToList();
            if (feet.Count == 0) feet = group;
            float dy = feet.Max(g => { var p = g.Pivot.GlobalPosition; return SavGround(p.X, p.Z) - p.Y; });
            if (Mathf.Abs(dy) < 0.01f) continue;
            foreach (var g in group)
            {
                if (g.Pivot == null) continue;
                var b = g.Pivot.GlobalTransform; var a = b; a.Origin.Y += dy;
                g.Pivot.GlobalTransform = a;
                ops.Add(new TransformOp(this, g.Ins, b, a));
            }
        }
        if (ops.Count > 0) Push(new CompositeOp("drop save entities to ground", ops));
        if (_selected != null) SetPrimaryBox(_selected);
        SavInspRefresh();
        SavMsg($"dropped {ops.Count} entit{(ops.Count == 1 ? "y" : "ies")} to the ground");
        return ops.Count;
    }
}
