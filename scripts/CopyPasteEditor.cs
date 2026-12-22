using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// CopyPaste Editor.
//
//  - Start screen tile / File ▸ CopyPaste Editor…: open an Oxide CopyPaste file (oxide/data/copypaste/*.json, the format Raidable
//    Bases loads its bases from), start an empty base, or generate a random raidable base (BaseGenerator.cs).
//  - Opening one: a blank flat map, the base pasted at its centre with the file's own relative transforms (no rotation, so
//    "pasteback" coordinates and every offset stay exactly as they were) and its IO wires restored (CopyPasteImport.cs).
//  - Lossless: every entity keeps the JSON it was read with. Saving writes the editor's transform, grade, building skin and IO
//    wiring over it and keeps every other field as it was (items, lock, flags, sign, vending, cctv, children, ownerid…), so a
//    file opened and saved again only changes what was edited. Entities the editor can't place (pillars, prefabs this client
//    doesn't have) are written back untouched.
//  - The panel: whole-base tools (grade, lock every door with one code, fill / clear the loot for a difficulty, arm turrets and
//    traps) and the selected entity: skin, flags, lock + code, container contents (any item, amount, skin, slot), turret / trap
//    ammo, a raw JSON editor for anything else, and the IO window for wiring. Every change is one undo step.
public partial class Main
{
    sealed class CbeSession
    {
        public string File, Name;
        public JsonObject Root;                         // the file as read (its "entities" are rebuilt on save)
        public Vector3 Origin;                          // Unity world point the entities are relative to
        public readonly Dictionary<Inst, JsonObject> Raw = new();
        public readonly List<JsonObject> Unplaced = new();   // read but not placed: written back verbatim
        public object World;
        public int SavedUndo;
    }
    CbeSession _cbe;
    bool _cbeTickOn, _cbeSync;
    PanelContainer _cbePanel; Label _cbeTitle, _cbeCounts, _cbeSelTitle, _cbeMsg; VBoxContainer _cbeSelBox;
    OptionButton _cbeGrade, _cbeDiff, _cbeWeapon; LineEdit _cbeCode;
    Inst _cbeSelShown; ulong _cbeCountsMs; int _cbeSelSig;
    HBoxContainer _cbeBadRow; Label _cbeBad; readonly List<Inst> _cbeBadList = new();
    static readonly string[] CbeDiffNames = { "Easy", "Medium", "Hard", "Expert", "Nightmare" };
    static string CbeCfgPath => UserFile("copypaste_editor.cfg");

    // ================================================================ chooser
    void CbeShowDialog()
    {
        var (win, body, btns) = TerrainSetupDialog("CbeOpen", "CopyPaste Editor", 860);
        body.AddChild(new Label { Text = "Edit a base saved by the Oxide CopyPaste plugin (oxide/data/copypaste/*.json, also what Raidable Bases loads): building blocks, grades and skins, doors and locks, loot in every box, turrets, traps and IO wiring. It opens on a blank map of its own; Save writes it back with every other setting kept.", AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(1, 1, 1, 0.7f) });
        var dirRow = new HBoxContainer(); dirRow.AddThemeConstantOverride("separation", 6);
        var dirLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, Modulate = new Color(0.75f, 0.9f, 1f) };
        dirRow.AddChild(dirLbl);
        body.AddChild(dirRow);
        var search = new LineEdit { PlaceholderText = "Search bases…", ClearButtonEnabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 36) };
        body.AddChild(search);
        var list = new ItemList { CustomMinimumSize = new Vector2(0, 260), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, MaxColumns = 0, FixedColumnWidth = 200, SameColumnWidth = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        body.AddChild(list);
        var info = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Modulate = new Color(0.75f, 0.9f, 1f) };
        body.AddChild(info);
        string dir = CbeFolder();
        void Fill(string f)
        {
            list.Clear();
            dirLbl.Text = dir == "" ? "No folder chosen: Choose Folder… (e.g. your server's oxide/data/copypaste) or Open File…" : "Folder: " + dir;
            var words = (f ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in CbeFiles(dir))
            {
                string n = System.IO.Path.GetFileNameWithoutExtension(p);
                if (!words.All(n.ToLowerInvariant().Contains)) continue;
                int i = list.AddItem(n); list.SetItemMetadata(i, p); list.SetItemTooltip(i, p);
            }
            if (list.ItemCount > 0) list.Select(0);
            info.Text = list.ItemCount == 0 ? (dir == "" ? "" : "No .json files here.") : $"{list.ItemCount} bases";
        }
        list.ItemSelected += i =>
        {
            var p = (string)list.GetItemMetadata((int)i);
            try
            {
                var f = ParseCopyPaste(p);
                int n = 0, bl = 0, io = 0, tur = 0;
                void Count(List<CpEntity> l) { foreach (var e in l) { n++; if (e.Grade >= 0) bl++; if (e.IoId != 0) io++; if ((e.Prefab ?? "").Contains("turret")) tur++; Count(e.Children); } }
                Count(f.Entities);
                info.Text = $"{p}\n{n} entities · {bl} building blocks · {io} IO · {tur} turrets";
            }
            catch (Exception e) { info.Text = p + "\ncan't read: " + e.Message; }
        };
        void Go()
        {
            var sel = list.GetSelectedItems();
            if (sel.Length == 0) { info.Text = "Pick a base first."; return; }
            win.Visible = false;
            CbeRunGuarded(() => _ = CbeOpen((string)list.GetItemMetadata(sel[0])));
        }
        list.ItemActivated += _ => Go();
        search.TextChanged += t => Fill(t);
        search.TextSubmitted += _ => Go();
        StartScreenBtn(btns, "Cancel", () => win.Visible = false);
        StartScreenBtn(btns, "Choose Folder…", () => CbePickFolder(d => { dir = d; CbeSetFolder(d); Fill(search.Text); }), false, "The folder with your CopyPaste files (remembered)");
        StartScreenBtn(btns, "Open File…", () => CbePickFile(p => { win.Visible = false; CbeRunGuarded(() => _ = CbeOpen(p)); }), false, "A CopyPaste .json from any folder");
        StartScreenBtn(btns, "New Empty", () => { win.Visible = false; CbeRunGuarded(() => _ = CbeOpenJson(CbeEmptyRoot(), null, "new_base")); }, false, "Start a base from nothing (build it with the Building Planner)");
        StartScreenBtn(btns, "Generate Random…", () => { win.Visible = false; BgShowDialog(); }, false, "A new random raidable base for a difficulty (BaseGenerator)");
        StartScreenBtn(btns, "Open", Go, true);
        Fill("");
        win.Visible = true;
        search.CallDeferred(Control.MethodName.GrabFocus);
    }

    static string CbeFolder()
    {
        try { var cf = new ConfigFile(); if (cf.Load(CbeCfgPath) == Error.Ok) { var d = (string)cf.GetValue("cbe", "dir", ""); if (System.IO.Directory.Exists(d)) return d; } } catch { }
        return "";
    }
    static void CbeSetFolder(string d) { try { var cf = new ConfigFile(); cf.Load(CbeCfgPath); cf.SetValue("cbe", "dir", d ?? ""); cf.Save(CbeCfgPath); } catch { } }
    static List<string> CbeFiles(string dir)
    {
        try { if (dir != "" && System.IO.Directory.Exists(dir)) return System.IO.Directory.GetFiles(dir, "*.json").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(); } catch { }
        return new List<string>();
    }

    FileDialog _cbeDlg;
    void CbePickFile(Action<string> picked) => CbeDialog(FileDialog.FileModeEnum.OpenFile, "CopyPaste base to edit", "Open", picked);
    void CbePickFolder(Action<string> picked) => CbeDialog(FileDialog.FileModeEnum.OpenDir, "Folder with CopyPaste files", "Choose", picked);
    void CbePickSave(string name, Action<string> picked) => CbeDialog(FileDialog.FileModeEnum.SaveFile, "Save CopyPaste base", "Save", picked, name);
    void CbeDialog(FileDialog.FileModeEnum mode, string title, string ok, Action<string> picked, string file = null)
    {
        _cbeDlg?.QueueFree();
        _cbeDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = mode, Title = title, OkButtonText = ok, Filters = new[] { "*.json ; CopyPaste base" } };
        string d = CbeFolder(); if (d != "") _cbeDlg.CurrentDir = d;
        if (file != null) _cbeDlg.CurrentFile = file;
        _cbeDlg.FileSelected += p => { _cbeDlg.Hide(); picked(p); };
        _cbeDlg.DirSelected += p => { _cbeDlg.Hide(); picked(p); };
        AddChild(_cbeDlg);
        _cbeDlg.PopupCenteredRatio(0.7f);
    }

    // The editor opens its own blank map: ask first when the open map has edits that are not saved.
    void CbeRunGuarded(Action go)
    {
        // the open map with edits, or the base being edited with changes since it was saved (a generated base: never saved)
        bool dirty = _world != null && (_cbe == null ? _undoTop > 0 : _undoTop != _cbe.SavedUndo);
        if (!dirty) { HideStartMenu(); go(); return; }
        string what = _cbe != null ? (_cbe.File != null ? System.IO.Path.GetFileName(_cbe.File) : _cbe.Name + " (never saved)") : System.IO.Path.GetFileName(MapFile ?? "the open map");
        var d = new ConfirmationDialog { Title = "CopyPaste Editor", DialogText = $"The editor opens on a new blank map. Changes to {what} that are not saved will be lost.", OkButtonText = "Continue" };
        AddChild(d);
        d.Confirmed += () => { d.QueueFree(); HideStartMenu(); go(); };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }

    static JsonObject CbeEmptyRoot() => new()
    {
        ["default"] = new JsonObject { ["position"] = new JsonObject { ["x"] = "0", ["y"] = "0", ["z"] = "0" }, ["rotationy"] = "0", ["rotationdiff"] = "0" },
        ["entities"] = new JsonArray(),
        ["protocol"] = new JsonObject { ["items"] = 2, ["version"] = new JsonObject { ["Major"] = 4, ["Minor"] = 3, ["Patch"] = 0 } },
    };

    // ================================================================ opening
    public string CbeResult = "";
    public async Task<string> CbeOpen(string path)
    {
        JsonObject root;
        try { root = JsonNode.Parse(System.IO.File.ReadAllText(path), null, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject; }
        catch (Exception e) { Notify("CopyPaste Editor: can't read " + path + ": " + e.Message, LogError); return CbeResult = "FAIL read"; }
        if (root == null || root["entities"] is not JsonArray) { Notify("CopyPaste Editor: " + path + " has no \"entities\" — not a CopyPaste file", LogError); return CbeResult = "FAIL format"; }
        return await CbeOpenJson(root, path, System.IO.Path.GetFileNameWithoutExtension(path));
    }

    // root = the whole file; path = where Save writes (null = Save asks)
    public async Task<string> CbeOpenJson(JsonObject root, string path, string name, float ground = 20f)
    {
        CbeResult = "running";
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rustbuild_cbe_{System.Diagnostics.Process.GetCurrentProcess().Id}.json");
        CpFile f;
        try { System.IO.File.WriteAllText(tmp, root.ToJsonString()); f = ParseCopyPaste(tmp); }
        catch (Exception e) { Notify("CopyPaste Editor: " + e.Message, LogError); return CbeResult = "FAIL parse " + e.Message; }
        finally { try { System.IO.File.Delete(tmp); } catch { } }
        f.Path = path ?? name + ".json";
        // a map big enough for the base (it is relative to its copy origin)
        float r = 30f;
        foreach (var e in f.Entities) r = Mathf.Max(r, new Vector2(e.Pos.X, e.Pos.Z).Length() + 10f);
        int size = 1000; while (size < 2f * r + 300f && size < 4000) size += 1000;
        if (_cbe != null) CbeEnd();
        if (!await StartScreenBlank(size, ground, $"Opening {name} in the CopyPaste Editor…")) return CbeResult = "FAIL no map";
        // origin: the lowest foundation 1 m above the flat ground (the plugin's auto height), centre of the map, no rotation
        float minF = float.MaxValue;
        foreach (var e in f.Entities) if (CpIsFoundation(e.Prefab)) minF = Mathf.Min(minF, e.Pos.Y);
        if (minF == float.MaxValue) minF = f.Entities.Count > 0 ? f.Entities.Min(e => e.Pos.Y) : 0f;
        var origin = new Vector3(0f, SampleTerrain(0, 0) + 1f - minF, 0f);
        var s = new CbeSession { File = path, Name = name, Root = root, Origin = origin, World = _world };
        var cap = new List<(Inst ins, CpEntity e)>();
        _cbeCapture = cap;
        string res;
        try { res = await ImportCopyPasteCore(f, origin, 0f, new CpOpts { AutoHeight = false, Children = false, Group = false, CheckPlaced = false, Deployables = true }, null, null); }
        finally { _cbeCapture = null; }
        var placedE = new HashSet<CpEntity>();
        foreach (var (ins, e) in cap)
        {
            placedE.Add(e);
            JsonObject raw = null;
            try { raw = JsonNode.Parse(e.Raw ?? "{}") as JsonObject; } catch { }
            s.Raw[ins] = raw ?? new JsonObject();
            CbeApplyVisual(ins, s.Raw[ins], e);
        }
        foreach (var e in f.Entities)
            if (!placedE.Contains(e)) { try { if (JsonNode.Parse(e.Raw ?? "{}") is JsonObject o) s.Unplaced.Add(o); } catch { } }
        // the paste is the start of this file's history, not an edit
        _undoStack.Clear(); _undoTop = 0;
        _selection.Clear(); _selected = null;
        CbeBegin(s);
        FocusEntity(new Vector3(0, origin.Y + 3f, 0), Mathf.Clamp(r * 1.4f, 20f, 300f));
        CbeResult = $"ok {name}: {cap.Count} placed, {s.Unplaced.Count} kept unplaced | {res}";
        GD.Print("[cbe] " + CbeResult);
        return CbeResult;
    }

    // building skin of a block (grade skin id) and the flags the editor shows (open doors)
    void CbeApplyVisual(Inst ins, JsonObject raw, CpEntity e)
    {
        if (e.Skin != 0 && IsBlockInst(ins)) { var rec = (_bs.TryGetValue(ins, out var b) ? b.Clone() : new BsRec()); rec.Skin = e.Skin; BsSetRaw(ins, rec); }
    }

    // ================================================================ session + panel
    void CbeBegin(CbeSession s)
    {
        _cbe = s; s.SavedUndo = _undoTop;
        FreeFloating(_cbePanel);
        _cbePanel = new PanelContainer { Name = "CopyPasteEditor" };
        var scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, CustomMinimumSize = new Vector2(400, Mathf.Min(760, GetViewport().GetVisibleRect().Size.Y - 140)) };
        _cbePanel.AddChild(scroll);
        var vb = new VBoxContainer { CustomMinimumSize = new Vector2(380, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(vb);
        _cbeTitle = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        _cbeTitle.AddThemeFontSizeOverride("font_size", 15);
        vb.AddChild(_cbeTitle);
        _cbeCounts = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0), Modulate = new Color(0.75f, 0.9f, 1f) };
        vb.AddChild(_cbeCounts);
        // prefabs the game can't spawn (monuments, decor, rocks, volumes…): the CopyPaste plugin would skip them, so they are flagged
        // here and never saved
        _cbeBadRow = new HBoxContainer { Visible = false }; _cbeBadRow.AddThemeConstantOverride("separation", 6);
        _cbeBad = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(200, 0) };
        _cbeBad.AddThemeColorOverride("font_color", new Color(1f, 0.5f, 0.4f));
        _cbeBadRow.AddChild(_cbeBad);
        var bs = new Button { Text = "Select", FocusMode = Control.FocusModeEnum.None, TooltipText = "Select them" };
        bs.Pressed += () => { var l = _cbeBadList.Where(InstAlive).ToList(); if (l.Count == 0) return; Select(l[0]); _selection.Clear(); foreach (var i in l) _selection.Add(i); };
        _cbeBadRow.AddChild(bs);
        var br = new Button { Text = "Remove", FocusMode = Control.FocusModeEnum.None, TooltipText = "Delete them from the base (one undo step)" };
        br.Pressed += () => CbeMsg(CbeRemoveBad());
        _cbeBadRow.AddChild(br);
        vb.AddChild(_cbeBadRow);
        Button B(Container row, string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, CustomMinimumSize = new Vector2(0, 30), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; row.AddChild(b); return b; }
        HBoxContainer Row() { var h = new HBoxContainer(); h.AddThemeConstantOverride("separation", 6); vb.AddChild(h); return h; }
        var r1 = Row();
        StartScreenBigButtonStyle(B(r1, "Save", "Write the base back to its file (Ctrl+Z history stays)", () => CbeSaveUi(false)), StartScreenAccent);
        B(r1, "Save As…", "Save the base to a new .json file", () => CbeSaveUi(true));
        var r2 = Row();
        B(r2, "Open Another…", "CopyPaste Editor: open a different base", CbeShowDialog);
        B(r2, "Generate…", "A new random raidable base", BgShowDialog);
        B(r2, "Close Editor", "Stop editing (the map stays open)", CbeEnd);

        vb.AddChild(new HSeparator());
        vb.AddChild(SectionLabel("Whole base"));
        var g = Row();
        g.AddChild(new Label { Text = "Grade", CustomMinimumSize = new Vector2(64, 0) });
        _cbeGrade = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var n in new[] { "Twig", "Wood", "Stone", "Sheet Metal", "Armored (HQM)" }) _cbeGrade.AddItem(n);
        _cbeGrade.Selected = 3;
        g.AddChild(_cbeGrade);
        var g2 = Row();
        B(g2, "Grade Selection", "Every selected building block to this grade (one undo step)", () => CbeMsg(CbeGradeBlocks(ActiveSelection(), _cbeGrade.Selected)));
        B(g2, "Grade All Blocks", "Every building block of the base to this grade", () => CbeMsg(CbeGradeBlocks(instances.Where(InstAlive).ToList(), _cbeGrade.Selected)));
        var l1 = Row();
        l1.AddChild(new Label { Text = "Lock code", CustomMinimumSize = new Vector2(64, 0) });
        _cbeCode = new LineEdit { Text = "1234", MaxLength = 4, CustomMinimumSize = new Vector2(70, 0), TooltipText = "4-digit code for the code locks" };
        l1.AddChild(_cbeCode);
        B(l1, "Random", "A random code", () => _cbeCode.Text = new Random().Next(0, 10000).ToString("0000"));
        var l2 = Row();
        B(l2, "Lock All Doors", "A code lock with this code on every door, hatch, garage door and gate", () => CbeMsg(CbeLockAll(_cbeCode.Text, true)));
        B(l2, "Remove All Locks", "No lock on any door", () => CbeMsg(CbeLockAll(null, false)));
        var d1 = Row();
        d1.AddChild(new Label { Text = "Difficulty", CustomMinimumSize = new Vector2(64, 0) });
        _cbeDiff = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "How much and how good the loot is, and how turrets are armed" };
        foreach (var n in CbeDiffNames) _cbeDiff.AddItem(n);
        _cbeDiff.Selected = 1;
        d1.AddChild(_cbeDiff);
        var d2 = Row();
        B(d2, "Fill Loot", "Random loot of this difficulty in every box (the tool cupboard gets building resources); replaces what is in them", () => CbeMsg(CbeFillLoot(_cbeDiff.Selected, new Random())));
        B(d2, "Clear Loot", "Empty every box and cupboard (Raidable Bases then fills them from its own loot tables)", () => CbeMsg(CbeClearLoot()));
        var t1 = Row();
        t1.AddChild(new Label { Text = "Turret gun", CustomMinimumSize = new Vector2(64, 0) });
        _cbeWeapon = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var w in CbeTurretGuns) _cbeWeapon.AddItem(w.name);
        _cbeWeapon.Selected = 0;
        t1.AddChild(_cbeWeapon);
        var t2 = Row();
        B(t2, "Arm Turrets & Traps", "Auto turrets get this gun + ammo, shotgun traps handmade shells, flame turrets fuel, SAM sites rockets (by the difficulty above)", () => CbeMsg(CbeArmAll(_cbeWeapon.Selected, _cbeDiff.Selected)));
        B(t2, "Turrets On", "Auto turrets and SAM sites switched on (flag On)", () => CbeMsg(CbeSetFlagAll(p => p.Contains("autoturret") || p.Contains("sam_site"), "On", true)));
        var io = Row();
        B(io, "IO Wiring…", "The IO window: wire turrets, switches, batteries, door controllers… (wires are saved in the file's IOEntity data)", () => { if (_ioPanel == null) BuildIOPanel(); _ioPanel.Visible = true; _ioPanel.MoveToFront(); RefreshIOPanel(); });
        B(io, "Building Planner…", "Build walls, floors and roofs that snap like the game", () => { try { ToggleBuildPlanner(); } catch (Exception e) { CbeMsg(e.Message); } });

        vb.AddChild(new HSeparator());
        _cbeSelTitle = SectionLabel("Selected");
        vb.AddChild(_cbeSelTitle);
        _cbeSelBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; _cbeSelBox.AddThemeConstantOverride("separation", 5);
        vb.AddChild(_cbeSelBox);
        _cbeMsg = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0), Modulate = new Color(0.85f, 0.9f, 0.7f) };
        vb.AddChild(_cbeMsg);
        MakeFloating(_cbePanel, "CopyPaste Editor", 420, 0);
        var vs = GetViewport().GetVisibleRect().Size;
        _cbePanel.Position = new Vector2(Mathf.Max(8, vs.X - 440), 70);
        _cbePanel.Visible = true; _cbePanel.MoveToFront();
        _cbeSelShown = null; _cbeSelSig = -1;
        if (!_cbeTickOn) { _cbeTickOn = true; GetTree().ProcessFrame += CbeTick; }
        CbeRefresh();
        LtStartScan();   // LibraryFilter.cs: the library lists only entity prefabs while the editor is open
        RebuildPrefabTree(_search?.Text ?? "");
    }

    void CbeEnd()
    {
        bool was = _cbe != null;
        _cbe = null;
        if (was) RebuildPrefabTree(_search?.Text ?? "");   // the whole library again
        if (_cbePanel != null && IsInstanceValid(_cbePanel)) _cbePanel.Visible = false;
        if (_cbeTickOn) { _cbeTickOn = false; GetTree().ProcessFrame -= CbeTick; }
    }

    // results go to the status bar and the console (CompactWindows.cs keeps window status lines out of the window)
    void CbeMsg(string t) { if (_cbeMsg != null && IsInstanceValid(_cbeMsg)) _cbeMsg.Text = t ?? ""; if (!string.IsNullOrWhiteSpace(t)) Notify("CopyPaste Editor: " + t.Split('\n')[0], LogNotice, null, true); }

    void CbeRefresh()
    {
        if (_cbe == null || _cbeTitle == null) return;
        _cbeTitle.Text = (_cbe.File != null ? "Editing " + System.IO.Path.GetFileName(_cbe.File) : $"{_cbe.Name} (not saved yet)") + (_undoTop != _cbe.SavedUndo ? " •" : "");
        _cbeCountsMs = 0;
    }

    void CbeTick()
    {
        if (_cbe == null) return;
        if (_cbePanel == null || !IsInstanceValid(_cbePanel) || _world == null || !ReferenceEquals(_world, _cbe.World)) { CbeEnd(); return; }
        ulong now = Time.GetTicksMsec();
        if (now >= _cbeCountsMs)
        {
            _cbeCountsMs = now + 700;
            int blocks = 0, doors = 0, locked = 0, boxes = 0, filled = 0, tur = 0, traps = 0, io = 0;
            foreach (var ins in instances)
            {
                if (!InstAlive(ins)) continue;
                string p = InstPath(ins) ?? "";
                var raw = CbeRawOf(ins);
                if (IsBlockInst(ins)) blocks++;
                if (CbeIsDoor(p)) { doors++; if (raw?["lock"] is JsonObject) locked++; }
                if (CbeIsLootBox(p) || p.Contains("cupboard.tool")) { boxes++; if (raw?["items"] is JsonArray a && a.Count > 0) filled++; }
                if (p.Contains("autoturret") || p.Contains("sam_site")) tur++;
                if (CbeIsTrap(p)) traps++;
            }
            io = _io.Count(x => RecLive(x) && x.outputs.Any(c => c != null));
            _cbeBadList.Clear();
            foreach (var ins in instances) if (InstAlive(ins) && ins.Node.IsInsideTree() && !CbeSpawnable(InstPath(ins))) _cbeBadList.Add(ins);
            if (_cbeBadRow != null)
            {
                _cbeBadRow.Visible = _cbeBadList.Count > 0;
                if (_cbeBadList.Count > 0)
                    _cbeBad.Text = $"{_cbeBadList.Count} prefab(s) the game can't spawn ({string.Join(", ", _cbeBadList.Select(i => PrettyPrefabName(InstPath(i) ?? "?")).Distinct().Take(3))}{(_cbeBadList.Select(i => InstPath(i)).Distinct().Count() > 3 ? ", …" : "")}): not saved";
            }
            _cbeCounts.Text = $"{blocks} building blocks · {doors} doors ({locked} locked) · {boxes} boxes ({filled} with loot) · {tur} turrets · {traps} traps · {io} wired IO" + (_cbe.Unplaced.Count > 0 ? $" · {_cbe.Unplaced.Count} kept as they were (not shown)" : "");
            _cbeTitle.Text = (_cbe.File != null ? "Editing " + System.IO.Path.GetFileName(_cbe.File) : $"{_cbe.Name} (not saved yet)") + (_undoTop != _cbe.SavedUndo ? " •" : "");
        }
        var sel = ActiveSelection();
        var one = sel.Count == 1 && InstAlive(sel[0]) ? sel[0] : null;
        int sig = HashCode.Combine(one, sel.Count, _undoTop);
        if (sig != _cbeSelSig) { _cbeSelSig = sig; CbeBuildSelected(one, sel); }
    }

    // ================================================================ spawnable only
    // CopyPaste spawns every entity with GameManager.server.CreateEntity, which only makes prefabs whose root carries a BaseEntity
    // class (MapExtClasses.cs, from the server assembly): walls, doors, deployables, turrets, IO, vehicles, loot crates… Monuments,
    // rocks, decor, volumes, monument markers and effects are map prefabs: the plugin can't paste them.
    int _cbeSkipped;
    // Two catches: some prefab paths are also the name of a model asset, so the first lookup finds the bare model (sleeping bags,
    // landmines, high external walls): every root of that path is checked. And the class list can be older than the client
    // (LadderHatch): a root with Construction / Deployable is something players build or deploy, so an entity too.
    static readonly HashSet<string> CbePlaceableComponents = new() { "Construction", "Deployable" };
    readonly Dictionary<string, bool> _cbeSpawnCache = new(StringComparer.OrdinalIgnoreCase);
    bool CbeSpawnable(string path)
    {
        if (string.IsNullOrEmpty(path) || IsMonumentMarker(path) || bundles == null) return false;
        if (_cbeSpawnCache.TryGetValue(path, out var r)) return r;
        r = IsEntityPath(path);
        if (!r)
            try
            {
                foreach (var go in bundles.ResolveAllGameObjects(path))
                {
                    var cls = RootScriptClasses(go, out _);
                    if (cls.Any(c => EntityClassNames.Contains(c) || CbePlaceableComponents.Contains(c))) { r = true; break; }
                }
            }
            catch { }
        return _cbeSpawnCache[path] = r;
    }
    // placement gate (library, brush): true when allowed
    bool CbeAllows(string path)
    {
        if (_cbe == null || CbeSpawnable(path)) return true;
        Notify($"CopyPaste Editor: {PrettyPrefabName(path ?? "?")} can't be spawned in the game (not an entity), so it can't be part of a base.", LogWarn, null, true);
        return false;
    }
    // a custom prefab placed into a base: only its spawnable parts
    void CbeFilterGroup(List<RustBuild.MapIO.PrefabData> group, string name)
    {
        if (_cbe == null || group == null) return;
        int n = group.RemoveAll(p => !CbeSpawnable(pool?.TryGet(p.id)));
        if (n > 0) Notify($"CopyPaste Editor: {n} part(s) of {name} can't be spawned in the game and are left out.", LogWarn, null, true);
    }
    string CbeRemoveBad()
    {
        var l = _cbeBadList.Where(InstAlive).ToList();
        if (l.Count == 0) return "Nothing to remove.";
        var ops = new List<IUndoable>();
        foreach (var ins in l)
        {
            if (ins.Node.GetParent() is not Node3D parent) continue;
            ins.Deleted = true; deletedMapIndices.Add(ins.MapIndex);
            parent.RemoveChild(ins.Node);
            ops.Add(new DeleteOp(this, ins, parent));
        }
        Select(null);
        if (ops.Count > 0) Push(new CompositeOp($"remove non-spawnable x{ops.Count}", ops));
        _cbeCountsMs = 0;
        return $"Removed {ops.Count} prefab(s) the game can't spawn.";
    }

    // ================================================================ entity kinds
    static bool CbeIsDoor(string p) => p.Contains("/door.") && !p.Contains("doorway") && !p.Contains("controller") || p.Contains("garagedoor") || p.Contains("ladder.hatch") || p.Contains(".gate.") || p.Contains("gates.external") || p.Contains("shopfront");
    static bool CbeIsLootBox(string p) => p.Contains("box.wooden") || p.Contains("woodbox_deployed") || p.Contains("coffin") || p.Contains("locker.deployed") || p.Contains("fridge.deployed") || p.Contains("dropbox") || p.Contains("storage") && p.Contains("deployable") || p.Contains("vendingmachine") || p.Contains("small_stash");
    static bool CbeIsTrap(string p) => p.Contains("guntrap") || p.Contains("flameturret") || p.Contains("landmine") || p.Contains("beartrap") || p.Contains("teslacoil") || p.Contains("spikes");
    static bool CbeIsContainer(string p) => CbeIsLootBox(p) || p.Contains("cupboard.tool") || p.Contains("autoturret") || p.Contains("guntrap") || p.Contains("flameturret") || p.Contains("sam_site") || p.Contains("furnace") || p.Contains("refinery") || p.Contains("bbq") || p.Contains("campfire") || p.Contains("workbench") || p.Contains("repairbench") || p.Contains("researchtable") || p.Contains("mixingtable") || p.Contains("shelves") || p.Contains("planter") || p.Contains("composter") || p.Contains("generator.small") || p.Contains("fuelstorage") || p.Contains("waterbarrel") || p.Contains("weaponrack") || p.Contains("hitchtrough") || p.Contains("stocking");

    JsonObject CbeRawOf(Inst ins)
    {
        if (_cbe == null || ins == null) return null;
        if (_cbe.Raw.TryGetValue(ins, out var o)) return o;
        o = new JsonObject();   // placed in the editor: a new entity
        _cbe.Raw[ins] = o;
        return o;
    }

    // one undo step for an edit of entity JSON (several entities at once)
    sealed class CbeRawOp : IUndoable
    {
        readonly Main m; readonly List<(Inst ins, string before, string after)> list; readonly string label;
        public CbeRawOp(Main m, List<(Inst, string, string)> l, string label) { this.m = m; list = l; this.label = label; }
        public string Label => label;
        public void DoUndo() { foreach (var (i, b, _) in list) m.CbeSetRaw(i, b); m.CbeAfterEdit(); }
        public void DoRedo() { foreach (var (i, _, a) in list) m.CbeSetRaw(i, a); m.CbeAfterEdit(); }
    }
    void CbeSetRaw(Inst ins, string json)
    {
        if (_cbe == null) return;
        try { _cbe.Raw[ins] = JsonNode.Parse(json) as JsonObject ?? new JsonObject(); } catch { }
        ins.Modified = true;
    }
    void CbeAfterEdit() { _cbeSelSig = -1; _cbeCountsMs = 0; }

    // edit = changes the entity's JSON in place; returns how many changed (one undo step for all)
    int CbeEdit(IEnumerable<Inst> targets, Func<Inst, JsonObject, bool> edit, string label)
    {
        if (_cbe == null) return 0;
        var ops = new List<(Inst, string, string)>();
        foreach (var ins in targets.Where(InstAlive).Distinct().ToList())
        {
            var raw = CbeRawOf(ins);
            string before = raw.ToJsonString();
            var work = raw.DeepClone() as JsonObject;
            if (!edit(ins, work)) continue;
            string after = work.ToJsonString();
            if (after == before) continue;
            _cbe.Raw[ins] = work; ins.Modified = true;
            ops.Add((ins, before, after));
        }
        if (ops.Count > 0) { Push(new CbeRawOp(this, ops, label)); CbeAfterEdit(); }
        return ops.Count;
    }

    // ================================================================ whole-base tools
    string CbeGradeBlocks(List<Inst> targets, int grade)
    {
        var blocks = targets.Where(i => InstAlive(i) && IsBlockInst(i) && BlockGrade(i) != grade).ToList();
        if (blocks.Count == 0) return "No building blocks to change (select some, or use Grade All).";
        var ops = new List<IUndoable>();
        foreach (var b in blocks) { int before = BlockGrade(b); ApplyBlockGrade(b, grade); b.Modified = true; ops.Add(new BlockGradeOp(this, b, before, grade)); }
        Push(new CompositeOp($"grade x{blocks.Count}", ops));
        return $"{blocks.Count} building block(s) set to {GradeNames[grade]}.";
    }

    string CbeLockAll(string code, bool on)
    {
        if (on && (code == null || code.Length != 4 || !code.All(char.IsDigit))) return "The code must be 4 digits.";
        int n = CbeEdit(instances.Where(i => CbeIsDoor(InstPath(i) ?? "")), (ins, o) =>
        {
            if (!on) return o.Remove("lock");
            o["lock"] = new JsonObject { ["prefabname"] = CbeCodeLock, ["code"] = code };
            return true;
        }, on ? "lock all doors" : "remove locks");
        return n == 0 ? "No doors changed." : on ? $"{n} door(s) locked with code {code}." : $"Locks removed from {n} door(s).";
    }
    const string CbeCodeLock = "assets/prefabs/locks/keypad/lock.code.prefab";
    const string CbeKeyLock = "assets/prefabs/locks/keylock/lock.key.prefab";

    string CbeSetFlagAll(Func<string, bool> which, string flag, bool on)
    {
        int n = CbeEdit(instances.Where(i => which(InstPath(i) ?? "")), (ins, o) => CbeSetFlag(o, flag, on), $"flag {flag}");
        return $"{n} entity(ies) changed.";
    }
    static bool CbeSetFlag(JsonObject o, string flag, bool on)
    {
        var f = o["flags"] as JsonObject;
        if (on) { if (f == null) o["flags"] = f = new JsonObject(); f[flag] = true; }
        else if (f != null) f.Remove(flag);
        return true;
    }
    static bool CbeHasFlag(JsonObject o, string flag) => o?["flags"] is JsonObject f && f[flag] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    // ================================================================ selected entity
    void CbeBuildSelected(Inst one, List<Inst> sel)
    {
        if (_cbeSelBox == null || !IsInstanceValid(_cbeSelBox)) return;
        foreach (var c in _cbeSelBox.GetChildren()) { _cbeSelBox.RemoveChild(c); c.QueueFree(); }
        _cbeSelShown = one;
        Button B(Container row, string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, CustomMinimumSize = new Vector2(0, 28), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; row.AddChild(b); return b; }
        HBoxContainer Row() { var h = new HBoxContainer(); h.AddThemeConstantOverride("separation", 6); _cbeSelBox.AddChild(h); return h; }
        Label Note(string t) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0), Modulate = new Color(1, 1, 1, 0.6f) }; _cbeSelBox.AddChild(l); return l; }
        if (one == null)
        {
            _cbeSelTitle.Text = sel.Count > 1 ? $"Selected: {sel.Count} entities" : "Selected";
            if (sel.Count > 1)
            {
                var conts = sel.Where(i => CbeIsContainer(InstPath(i) ?? "")).ToList();
                var r = Row();
                B(r, "Copy Loot From First", "Every selected container gets the contents of the first selected one", () =>
                {
                    var src = CbeRawOf(sel[0])?["items"]?.ToJsonString() ?? "[]";
                    CbeMsg($"{CbeEdit(conts.Skip(1), (i, o) => { o["items"] = JsonNode.Parse(src); return true; }, "copy loot")} container(s) changed.");
                });
                B(r, "Clear Loot", "Empty the selected containers", () => CbeMsg($"{CbeEdit(conts, (i, o) => { o["items"] = new JsonArray(); return true; }, "clear loot")} container(s) emptied."));
                var r2 = Row();
                B(r2, "Lock Selected Doors", "Code lock with the code above on the selected doors", () => CbeMsg($"{CbeEdit(sel.Where(i => CbeIsDoor(InstPath(i) ?? "")), (i, o) => { o["lock"] = new JsonObject { ["prefabname"] = CbeCodeLock, ["code"] = _cbeCode.Text }; return true; }, "lock doors")} door(s) locked."));
                B(r2, "Set Skin…", "One skin ID for every selected entity", () => AskName("Skin ID for the selection", "0", t =>
                {
                    ulong v = WsParse(t);
                    CbeMsg($"{CbeSetSkin(sel, v)} entity(ies) changed.");
                }));
            }
            else Note("Click a part of the base to change it: building blocks get their grade and skin here (or in the inspector), doors a lock, boxes their loot, turrets and traps their gun and ammo. Shift / Ctrl select more for the group tools.");
            return;
        }
        string path = InstPath(one) ?? "?";
        var raw = CbeRawOf(one);
        _cbeSelTitle.Text = "Selected: " + PrettyPrefabName(path);
        Note(path);
        // ---- skin
        var sr = Row();
        sr.AddChild(new Label { Text = "Skin ID", CustomMinimumSize = new Vector2(64, 0) });
        ulong curSkin = IsBlockInst(one) && _bs.TryGetValue(one, out var bsr) ? bsr.Skin : CbeU(raw["skinid"]);
        var se = new LineEdit { Text = curSkin == 0 ? "" : curSkin.ToString(), PlaceholderText = "0 = default", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = IsBlockInst(one) ? "Building skin (Adobe, Brick, Brutalist, Shipping Container…) as the plugin saves it" : "Workshop / item skin ID of this entity" };
        sr.AddChild(se);
        void SetSkin() { if (_cbeSync) return; ulong v = WsParse(se.Text); if (v != curSkin) { curSkin = v; CbeMsg($"skin {(CbeSetSkin(new List<Inst> { one }, v) > 0 ? "set" : "unchanged")}"); } }
        se.TextSubmitted += _ => SetSkin(); se.FocusExited += SetSkin;
        if (!IsBlockInst(one)) { WsWatchEdit(se, true); SkinPickerEdit(se, SkKItem, null, false); }
        // ---- flags
        var fl = new HFlowContainer(); fl.AddThemeConstantOverride("h_separation", 8); _cbeSelBox.AddChild(fl);
        foreach (var f in CbeFlagsFor(path))
        {
            var cb = new CheckBox { Text = f, ButtonPressed = CbeHasFlag(raw, f), FocusMode = Control.FocusModeEnum.None, TooltipText = $"Entity flag {f} as the plugin saves it" };
            string ff = f;
            cb.Toggled += on => CbeEdit(new[] { one }, (i, o) => CbeSetFlag(o, ff, on), "flag " + ff);
            fl.AddChild(cb);
        }
        // ---- lock
        if (CbeIsDoor(path) || path.Contains("box.wooden") || path.Contains("locker") || path.Contains("cupboard.tool"))
        {
            var lr = Row();
            lr.AddChild(new Label { Text = "Lock", CustomMinimumSize = new Vector2(64, 0) });
            var lk = raw["lock"] as JsonObject;
            var lo = new OptionButton { FocusMode = Control.FocusModeEnum.None };
            lo.AddItem("None"); lo.AddItem("Code lock"); lo.AddItem("Key lock");
            string lp = lk?["prefabname"]?.ToString() ?? "";
            lo.Selected = lk == null ? 0 : lp.Contains("lock.key") ? 2 : 1;
            lr.AddChild(lo);
            var code = new LineEdit { Text = lk?["code"]?.ToString() ?? "", PlaceholderText = "code", MaxLength = 4, CustomMinimumSize = new Vector2(70, 0), Editable = lk != null };
            lr.AddChild(code);
            void ApplyLock()
            {
                int k = lo.Selected; string c = code.Text.Trim();
                CbeEdit(new[] { one }, (i, o) =>
                {
                    if (k == 0) return o.Remove("lock");
                    if (k == 1 && (c.Length != 4 || !c.All(char.IsDigit))) c = new Random().Next(0, 10000).ToString("0000");
                    var nl = o["lock"] as JsonObject ?? new JsonObject();
                    nl["prefabname"] = k == 1 ? CbeCodeLock : CbeKeyLock;
                    nl["code"] = k == 1 ? c : (int.TryParse(c, out var kc) ? kc : new Random().Next(1, 100000)).ToString();
                    o["lock"] = nl;
                    return true;
                }, "door lock");
            }
            lo.ItemSelected += _ => ApplyLock();
            code.TextSubmitted += _ => ApplyLock();
        }
        // ---- turret / trap
        if (path.Contains("autoturret"))
        {
            var tr = Row();
            var wo = new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            foreach (var w in CbeTurretGuns) wo.AddItem(w.name);
            tr.AddChild(wo);
            B(tr, "Arm", "This gun + ammo in the turret (replaces what it holds)", () => CbeMsg(CbeArm(new[] { one }, wo.Selected, _cbeDiff?.Selected ?? 1)));
            var auth = raw["autoturret"]?["authorizedPlayers"] as JsonArray;
            var ar = Row();
            ar.AddChild(new Label { Text = "Authorized", CustomMinimumSize = new Vector2(64, 0) });
            var ae = new LineEdit { Text = auth == null ? "" : string.Join(", ", auth.Select(a => a?.ToString())), PlaceholderText = "SteamIDs, comma separated", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Players the turret won't shoot (autoturret.authorizedPlayers)" };
            ae.TextSubmitted += t => CbeEdit(new[] { one }, (i, o) =>
            {
                var ids = new JsonArray();
                foreach (var s in t.Split(',', ' ', ';')) if (ulong.TryParse(s.Trim(), out var u)) ids.Add(u);
                if (ids.Count == 0) { o.Remove("autoturret"); return true; }
                o["autoturret"] = new JsonObject { ["authorizedPlayers"] = ids };
                return true;
            }, "turret authorized");
            ar.AddChild(ae);
        }
        else if (path.Contains("guntrap") || path.Contains("flameturret") || path.Contains("sam_site"))
        {
            var tr = Row();
            B(tr, path.Contains("guntrap") ? "Load Shells" : path.Contains("flameturret") ? "Fill Fuel" : "Load Rockets", "Ammo / fuel for this difficulty", () => CbeMsg(CbeArm(new[] { one }, 0, _cbeDiff?.Selected ?? 1)));
        }
        else if (path.Contains("sleepingbag") || path.Contains("bed_deployed"))
        {
            var br = Row();
            br.AddChild(new Label { Text = "Bag name", CustomMinimumSize = new Vector2(64, 0) });
            var be = new LineEdit { Text = raw["sleepingbag"]?["niceName"]?.ToString() ?? "", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            be.TextSubmitted += t => CbeEdit(new[] { one }, (i, o) => { var b = o["sleepingbag"] as JsonObject ?? new JsonObject { ["deployerUserID"] = 0, ["isPublic"] = false }; b["niceName"] = t; o["sleepingbag"] = b; return true; }, "bag name");
            br.AddChild(be);
        }
        // ---- contents
        if (CbeIsContainer(path) || raw["items"] is JsonArray { Count: > 0 })
        {
            _cbeSelBox.AddChild(SectionLabel("Contents"));
            var items = CbeItemsOf(raw);
            var il = new ItemList { CustomMinimumSize = new Vector2(360, Mathf.Clamp(26 * items.Count + 8, 60, 220)), FocusMode = Control.FocusModeEnum.None, SelectMode = ItemList.SelectModeEnum.Single, FixedIconSize = new Vector2I(24, 24) };
            ItemCatalog();
            foreach (var it in items)
            {
                var def = _items?.FirstOrDefault(d => d.Id == it.Id);
                int ix = il.AddItem($"{(def?.Name ?? "item " + it.Id)}  ×{it.Amount}" + (it.Pos >= 0 ? $"  [slot {it.Pos}]" : "") + (it.Skin != 0 ? $"  skin {it.Skin}" : ""), def != null ? OfIcon(def.Short) : null);
                il.SetItemTooltip(ix, def?.Short ?? it.Id.ToString());
            }
            _cbeSelBox.AddChild(il);
            var cr = Row();
            var amt = new SpinBox { MinValue = 1, MaxValue = 1000000, Value = 1, AllowGreater = true, TooltipText = "Amount of the selected stack", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cr.AddChild(amt);
            il.ItemSelected += ix => { if (ix < items.Count) amt.SetValueNoSignal(items[(int)ix].Amount); };
            amt.ValueChanged += v => { var s2 = il.GetSelectedItems(); if (s2.Length == 0) return; int k = s2[0]; CbeEdit(new[] { one }, (i, o) => { var l = CbeItemsOf(o); if (k >= l.Count) return false; l[k].Amount = (int)v; CbeSetItems(o, l); return true; }, "item amount"); };
            B(cr, "Add Item…", "Pick any game item", () => CbePickItem(def => CbeEdit(new[] { one }, (i, o) => { var l = CbeItemsOf(o); l.Add(new CbeItem { Id = def.Id, Amount = 1, Pos = CbeFreeSlot(l) }); CbeSetItems(o, l); return true; }, "add item")));
            var cr2 = Row();
            B(cr2, "Skin…", "Skin of the selected stack", () =>
            {
                var s2 = il.GetSelectedItems(); if (s2.Length == 0) { CbeMsg("Pick a stack first."); return; }
                int k = s2[0];
                AskName("Item skin ID", items[k].Skin.ToString(), t => CbeEdit(new[] { one }, (i, o) => { var l = CbeItemsOf(o); if (k >= l.Count) return false; l[k].Skin = WsParse(t); CbeSetItems(o, l); return true; }, "item skin"));
            });
            B(cr2, "Remove", "Remove the selected stack", () => { var s2 = il.GetSelectedItems(); if (s2.Length == 0) return; int k = s2[0]; CbeEdit(new[] { one }, (i, o) => { var l = CbeItemsOf(o); if (k >= l.Count) return false; l.RemoveAt(k); CbeSetItems(o, l); return true; }, "remove item"); });
            B(cr2, "Fill Random", "Random loot for the difficulty above", () => CbeMsg(CbeFillLootOn(new[] { one }, _cbeDiff?.Selected ?? 1, new Random())));
            B(cr2, "Clear", "Empty it", () => CbeEdit(new[] { one }, (i, o) => { o["items"] = new JsonArray(); return true; }, "clear loot"));
        }
        // ---- IO + raw
        var lr2 = Row();
        if (_io.Any(x => x.Inst == one && RecLive(x)))
            B(lr2, "IO Wiring…", "Wire this entity in the IO window", () => { if (_ioPanel == null) BuildIOPanel(); _ioPanel.Visible = true; _ioPanel.MoveToFront(); RefreshIOPanel(); });
        B(lr2, "Edit JSON…", "Every field the plugin saves for this entity (sign, vending, cctv, children…); position, rotation, grade and IO wires come from the editor", () => CbeEditJson(one));
        var extras = raw.Select(kv => kv.Key).Where(k => k is not ("prefabname" or "pos" or "rot" or "scale" or "grade" or "skinid" or "items" or "flags" or "lock" or "IOEntity" or "ownerid")).ToList();
        if (extras.Count > 0) Note("Also kept: " + string.Join(", ", extras));
    }

    static IEnumerable<string> CbeFlagsFor(string p)
    {
        if (CbeIsDoor(p)) return new[] { "Open", "Locked" };
        if (p.Contains("autoturret") || p.Contains("sam_site") || p.Contains("light") || p.Contains("lantern") || p.Contains("switch") || p.Contains("heater") || p.Contains("generator") || p.Contains("sign.neon")) return new[] { "On", "Reserved8" };
        if (p.Contains("furnace") || p.Contains("refinery") || p.Contains("campfire") || p.Contains("bbq")) return new[] { "On" };
        return Array.Empty<string>();
    }

    int CbeSetSkin(List<Inst> targets, ulong skin)
    {
        int n = 0;
        var blocks = targets.Where(i => InstAlive(i) && IsBlockInst(i)).ToList();
        if (blocks.Count > 0) n += BsEdit(blocks, (ins, r) => r.Skin = skin, "building skin");
        n += CbeEdit(targets.Where(i => !IsBlockInst(i)), (i, o) => { o["skinid"] = skin; return true; }, "skin");
        return n;
    }

    // ---------------------------------------------------------------- raw JSON editor
    void CbeEditJson(Inst ins)
    {
        var raw = CbeRawOf(ins);
        var d = new ConfirmationDialog { Title = "Entity JSON — " + PrettyPrefabName(InstPath(ins) ?? ""), OkButtonText = "Apply", MinSize = new Vector2I(640, 520) };
        var vb = new VBoxContainer();
        vb.AddChild(new Label { Text = "Position, rotation, scale, grade, prefab and IO wires are written from the editor when you save; everything else here goes into the file as it is.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(600, 0) });
        var te = new TextEdit { Text = raw.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), CustomMinimumSize = new Vector2(600, 400), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(te);
        var err = new Label { Modulate = new Color(1f, 0.5f, 0.45f) };
        vb.AddChild(err);
        d.AddChild(vb);
        d.Confirmed += () =>
        {
            try
            {
                if (JsonNode.Parse(te.Text) is not JsonObject o) { CbeMsg("Not a JSON object: nothing changed."); return; }
                CbeEdit(new[] { ins }, (i, w) => { w.Clear(); foreach (var kv in o.ToList()) { o.Remove(kv.Key); w[kv.Key] = kv.Value; } return true; }, "entity JSON");
                CbeMsg("JSON applied.");
            }
            catch (Exception e) { CbeMsg("JSON error: " + e.Message); }
            d.QueueFree();
        };
        d.Canceled += d.QueueFree;
        AddChild(d);
        d.PopupCentered();
    }

    // ---------------------------------------------------------------- item picker
    PopupPanel _cbeItemPop;
    void CbePickItem(Action<ItemDef> picked)
    {
        var cat = ItemCatalog();
        if (cat.Count == 0) { CbeMsg("No item list: the Rust client folder is needed."); return; }
        _cbeItemPop?.QueueFree();
        _cbeItemPop = new PopupPanel();
        var vb = new VBoxContainer { CustomMinimumSize = new Vector2(380, 460) };
        var se = new LineEdit { PlaceholderText = "Search items (name or shortname)…", ClearButtonEnabled = true };
        vb.AddChild(se);
        var il = new ItemList { SizeFlagsVertical = Control.SizeFlags.ExpandFill, FixedIconSize = new Vector2I(28, 28) };
        vb.AddChild(il);
        var shown = new List<ItemDef>();
        void Fill(string f)
        {
            il.Clear(); shown.Clear();
            var w = (f ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var d in cat)
            {
                string k = (d.Name + " " + d.Short).ToLowerInvariant();
                if (!w.All(k.Contains)) continue;
                shown.Add(d); int i = il.AddItem($"{d.Name}  ({d.Short})", OfIcon(d.Short));
                if (shown.Count >= 400) break;
            }
            if (il.ItemCount > 0) il.Select(0);
        }
        void Go(long ix) { if (ix < 0 || ix >= shown.Count) return; var d = shown[(int)ix]; _cbeItemPop.Hide(); picked(d); }
        se.TextChanged += t => Fill(t);
        se.TextSubmitted += _ => { var s = il.GetSelectedItems(); if (s.Length > 0) Go(s[0]); };
        il.ItemActivated += Go;
        _cbeItemPop.AddChild(vb);
        AddChild(_cbeItemPop);
        Fill("");
        _cbeItemPop.PopupCentered();
        se.CallDeferred(Control.MethodName.GrabFocus);
    }

    // ================================================================ items JSON
    sealed class CbeItem { public int Id, Amount = 1, Pos = -1; public ulong Skin; public JsonObject Raw; public (int ammo, int n)? Mag; }
    static ulong CbeU(JsonNode n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<ulong>(out var u)) return u;
        if (v.TryGetValue<long>(out var l)) return l > 0 ? (ulong)l : 0;
        if (v.TryGetValue<double>(out var d)) return d > 0 ? (ulong)d : 0;
        return v.TryGetValue<string>(out var s) && ulong.TryParse(s, out var p) ? p : 0;
    }
    static int CbeI(JsonNode n, int def = 0)
    {
        if (n is not JsonValue v) return def;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return v.TryGetValue<string>(out var s) && int.TryParse(s, out var p) ? p : def;
    }
    static List<CbeItem> CbeItemsOf(JsonObject ent)
    {
        var l = new List<CbeItem>();
        if (ent?["items"] is not JsonArray a) return l;
        foreach (var n in a)
            if (n is JsonObject o) l.Add(new CbeItem { Id = CbeI(o["id"]), Amount = CbeI(o["amount"], 1), Pos = o.ContainsKey("position") ? CbeI(o["position"], -1) : -1, Skin = CbeU(o["skinid"]), Raw = o });
        return l;
    }
    static void CbeSetItems(JsonObject ent, List<CbeItem> items)
    {
        var a = new JsonArray();
        foreach (var it in items)
        {
            // a new stack: the plugin's own fields (condition left out: the item keeps its full condition when pasted)
            var o = it.Raw?.DeepClone() as JsonObject ?? new JsonObject { ["fuel"] = 0, ["blueprintTarget"] = 0, ["blueprintAmount"] = 0, ["dataInt"] = 0, ["dataFloat"] = 0 };
            o["id"] = it.Id; o["amount"] = Math.Max(1, it.Amount); o["skinid"] = it.Skin; o["position"] = it.Pos;
            if (it.Mag is var (ammo, n)) o["magazine"] = new JsonObject { [ammo.ToString(CultureInfo.InvariantCulture)] = n };
            a.Add(o);
        }
        ent["items"] = a;
    }
    static int CbeFreeSlot(List<CbeItem> l) { int s = 0; while (l.Any(i => i.Pos == s)) s++; return s; }
    ItemDef CbeDef(string shortname) { ItemCatalog(); return shortname != null && _itemByShort != null && _itemByShort.TryGetValue(shortname, out var d) ? d : null; }

    // ================================================================ saving
    void CbeSaveUi(bool asNew)
    {
        if (_cbe == null) return;
        if (asNew || _cbe.File == null) { CbePickSave((_cbe.Name ?? "base") + ".json", p => CbeMsg(CbeSaveTo(p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? p : p + ".json"))); return; }
        CbeMsg(CbeSaveTo(_cbe.File));
    }

    public string CbeSaveTo(string target)
    {
        var s = _cbe;
        if (s == null) return "FAIL no session";
        JsonObject root;
        try { root = CbeBuildFile(s, out int n, out int wires); root["entities"] ??= new JsonArray(); GD.Print($"[cbe] {n} entities, {wires} wires"); }
        catch (Exception e) { GD.PrintErr("[cbe] " + e); return "Save failed: " + e.Message; }
        try
        {
            var dir = System.IO.Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(target, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) { return "Save failed: " + e.Message; }
        s.File = target.Replace('\\', '/'); s.Name = System.IO.Path.GetFileNameWithoutExtension(target);
        s.SavedUndo = _undoTop;
        CbeRefresh();
        Notify($"Saved {System.IO.Path.GetFileName(target)}", LogNotice, null, true);
        return $"Saved {target} ({(root["entities"] as JsonArray)?.Count ?? 0} entities)." + (_cbeSkipped > 0 ? $" {_cbeSkipped} prefab(s) the game can't spawn were left out." : "");
    }

    // The whole file: the root as read with its entities rebuilt (editor transform / grade / skin / IO over each entity's JSON).
    JsonObject CbeBuildFile(CbeSession s, out int count, out int wires)
    {
        SyncIOPositions();
        var ci = CultureInfo.InvariantCulture;
        string S(float v) => v.ToString("R", ci);
        JsonObject Vec(float x, float y, float z) => new() { ["x"] = S(x), ["y"] = S(y), ["z"] = S(z) };
        var all = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && !string.IsNullOrEmpty(InstPath(i))).ToList();
        var targets = all.Where(i => CbeSpawnable(InstPath(i))).ToList();   // only what CopyPaste can spawn (GameManager.CreateEntity)
        _cbeSkipped = all.Count - targets.Count;
        // IO ids: the file's own oldID where it is still unique, else new ones above every id in use
        var recOf = new Dictionary<Inst, IOEntityRec>();
        foreach (var t in targets) { var r = _io.FirstOrDefault(x => x.Inst == t && RecLive(x)); if (r != null) recOf[t] = r; }
        var ioId = new Dictionary<Inst, ulong>(); var used = new HashSet<ulong>();
        foreach (var t in recOf.Keys) { ulong old = CbeU(s.Raw.TryGetValue(t, out var ro) ? ro["IOEntity"]?["oldID"] : null); if (old != 0 && used.Add(old)) ioId[t] = old; }
        foreach (var u in s.Unplaced) { ulong old = CbeU(u["IOEntity"]?["oldID"]); if (old != 0) used.Add(old); }
        ulong next = used.Count > 0 ? used.Max() + 1 : 1;
        foreach (var t in recOf.Keys) if (!ioId.ContainsKey(t)) { while (used.Contains(next)) next++; ioId[t] = next; used.Add(next++); }
        Inst InstOf(IOConn c) { if (c == null) return null; int k = FindRecAt(c.fullPath, c.x, c.y, c.z); return k >= 0 ? _io[k].Inst : null; }
        var ents = new JsonArray();
        wires = 0;
        foreach (var t in targets)
        {
            var o = (s.Raw.TryGetValue(t, out var raw) ? raw.DeepClone() as JsonObject : null) ?? new JsonObject { ["skinid"] = 0, ["flags"] = new JsonObject() };
            var gt = t.Node.GlobalTransform;
            var u = new Vector3(gt.Origin.X, gt.Origin.Y, -gt.Origin.Z) - s.Origin;
            var eu = GodotQuatToUnityEuler(gt.Basis.GetRotationQuaternion());
            o["prefabname"] = InstPath(t);
            o["pos"] = Vec(u.X, u.Y, u.Z);
            o["rot"] = Vec(Mathf.DegToRad(eu.X), Mathf.DegToRad(eu.Y), Mathf.DegToRad(eu.Z));
            var sc = new Vector3(gt.Basis.X.Length(), gt.Basis.Y.Length(), gt.Basis.Z.Length());
            // a file without a scale gets the prefab root's own scale on paste (CopyPasteImport.cs): written only when it differs
            if (raw?["scale"] != null || (sc - PrefabRootScaleOf(InstPath(t))).Length() > 1e-3f) o["scale"] = Vec(sc.X, sc.Y, sc.Z); else o.Remove("scale");
            if (IsBlockInst(t)) { o["grade"] = BlockGrade(t); if (_bs.TryGetValue(t, out var br)) o["skinid"] = br.Skin; else if (raw == null) o["skinid"] = 0; }
            else o.Remove("grade");
            if (!o.ContainsKey("skinid")) o["skinid"] = 0;
            if (recOf.TryGetValue(t, out var r)) { o["IOEntity"] = CbeIoJson(r, raw?["IOEntity"] as JsonObject, ioId, InstOf, gt, ref wires); if (!string.IsNullOrEmpty(r.rcIdentifier)) { var cc = o["cctv"] as JsonObject ?? new JsonObject { ["yaw"] = 0, ["pitch"] = 0 }; cc["rcIdentifier"] = r.rcIdentifier; o["cctv"] = cc; } }
            ents.Add(o);
        }
        // read but not placed: kept as they were, unless this client knows the prefab and it isn't an entity (a monument, rock…)
        foreach (var u in s.Unplaced)
        {
            string up = u["prefabname"]?.ToString();
            if (!string.IsNullOrEmpty(up) && bundles?.ResolveGameObject(up) != null && !CbeSpawnable(up)) { _cbeSkipped++; continue; }
            ents.Add(u.DeepClone());
        }
        var root = s.Root.DeepClone() as JsonObject ?? CbeEmptyRoot();
        root["entities"] = ents;
        if (!root.ContainsKey("default")) root["default"] = CbeEmptyRoot()["default"].DeepClone();
        count = ents.Count;
        return root;
    }

    Vector3 PrefabRootScaleOf(string path) { var go = path != null ? bundles?.ResolveGameObject(path) : null; return go != null ? PrefabRootScale(go) : Vector3.One; }

    // IOEntity of one record: inputs / outputs from the editor's wires; an output that is wired as it was in the file keeps
    // its line points, slack and wire colour; every other field of the file's IOEntity is kept.
    JsonObject CbeIoJson(IOEntityRec r, JsonObject old, Dictionary<Inst, ulong> ioId, Func<IOConn, Inst> instOf, Transform3D gt, ref int wires)
    {
        var io = old?.DeepClone() as JsonObject ?? new JsonObject();
        var def = GetIODef(r.fullPath);
        var oldOuts = old?["outputs"] as JsonArray; var oldIns = old?["inputs"] as JsonArray;
        ulong oldSelf = CbeU(old?["oldID"]);
        var inputs = new JsonArray();
        for (int s = 0; s < r.inputs.Count; s++)
        {
            var c = r.inputs[s]; var src = instOf(c);
            bool on = c != null && src != null && ioId.ContainsKey(src);
            var o = (oldIns != null && s < oldIns.Count ? oldIns[s]?.DeepClone() as JsonObject : null) ?? new JsonObject { ["niceName"] = def != null && s < def.Inputs.Count ? def.Inputs[s].Name : "", ["wireColour"] = 0 };
            o["connectedID"] = on ? ioId[src] : 0UL; o["connectedToSlot"] = on ? c.connectedTo : 0;
            o["type"] = def != null && s < def.Inputs.Count ? def.Inputs[s].Type : (c?.type ?? CbeI(o["type"]));
            inputs.Add(o);
        }
        var outputs = new JsonArray();
        var inv = gt.AffineInverse();
        for (int s = 0; s < r.outputs.Count; s++)
        {
            var c = r.outputs[s]; var dst = instOf(c);
            bool on = c != null && dst != null && ioId.ContainsKey(dst);
            var prev = oldOuts != null && s < oldOuts.Count ? oldOuts[s] as JsonObject : null;
            var o = prev?.DeepClone() as JsonObject ?? new JsonObject { ["niceName"] = def != null && s < def.Outputs.Count ? def.Outputs[s].Name : "", ["wireColour"] = 0 };
            bool same = on && prev != null && CbeI(prev["connectedToSlot"]) == c.connectedTo && prev["linePoints"] is JsonArray { Count: >= 2 } && _cbeOldIdOf(dst) == CbeU(prev["connectedID"]);
            if (on)
            {
                wires++;
                if (!same)
                {
                    int ti = FindRecAt(c.fullPath, c.x, c.y, c.z);
                    var a = inv * SlotWorld(r, false, s); var b = inv * SlotWorld(_io[ti], true, c.connectedTo);   // linePoints are local to the output entity
                    JsonObject N(Vector3 v) => new() { ["x"] = v.X, ["y"] = v.Y, ["z"] = -v.Z };
                    o["linePoints"] = new JsonArray { N(a), N(b) }; o["slackLevels"] = new JsonArray { 0f, 0f }; o["lineAnchors"] = new JsonArray();
                }
            }
            else { o["linePoints"] = new JsonArray(); o.Remove("slackLevels"); o.Remove("lineAnchors"); }
            o["connectedID"] = on ? ioId[dst] : 0UL; o["connectedToSlot"] = on ? c.connectedTo : 0;
            o["type"] = on ? c.type : def != null && s < def.Outputs.Count ? def.Outputs[s].Type : CbeI(o["type"]);
            outputs.Add(o);
        }
        io["inputs"] = inputs; io["outputs"] = outputs; io["oldID"] = ioId[r.Inst];
        if (r.timerLength > 0) io["timerLength"] = r.timerLength; else io.Remove("timerLength");
        if (r.frequency != 0) io["frequency"] = r.frequency; else io.Remove("frequency");
        if (r.branchAmount != 0) io["branchAmount"] = r.branchAmount; else io.Remove("branchAmount");
        if (r.targetCounterNumber != 0) io["targetNumber"] = r.targetCounterNumber; else io.Remove("targetNumber");
        return io;
    }
    ulong _cbeOldIdOf(Inst ins) => ins != null && _cbe != null && _cbe.Raw.TryGetValue(ins, out var o) ? CbeU(o["IOEntity"]?["oldID"]) : 0;

}
