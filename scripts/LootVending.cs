using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ProtoBuf;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// Loot / vending profiles (standard map data, custom loot and vending container editors):
//   • Profiles are files in the user's preset folders — LootPresets\<name>.lprof / VendingPresets\<name>.vprof — each
//     an lz4net LZ4Stream (1 MB blocks) around a protobuf-net LootableContainerData / VendingContainerData (the same
//     classes the map blobs use). "Loot Profile Manager" / "Vending Profile Manager": preset dropdown + Load Preset /
//     New Preset, name, (loot) Respawn Rate / Refresh Rate / Items To Spawn min–max, Contents rows, the Item List
//     (every item by English name, click adds), Save Preset (errors and messages as in compatible editors).
//   • A selected prefab whose root has LootContainer (+ subclasses) / NPCVendingMachine shows "Use Custom Loot (Vending)
//     Preset" + preset dropdown + "Edit … Profiles" (other editors show these in the transform panel). The assignment is
//     the prefab's category: ":::" + profile name (empty = "Decor"); compatible editors read it back as category.Split(':')[3].
//   • Map data: compatible editors write every loaded profile into lootcontainerdata / vendingdata (XmlSerializer XML of
//     Serialized{Lootable,Vending}ContainerData). Here the map's own list (_loot / _vending, also what co-op syncs)
//     is written: profiles loaded from the map, saved in the managers this session, or assigned to a container
//     (assigning a folder profile copies it in) — so every profile a container names is in the map and an untouched
//     map saves byte-identical.
public partial class Main
{
    // ---------------------------------------------------------------- preset files (.lprof / .vprof)
    [ProtoContract] public sealed class PLootItem { [ProtoMember(1)] public string shortname; [ProtoMember(2)] public int minimum; [ProtoMember(3)] public int maximum; [ProtoMember(4)] public bool blueprint; [ProtoMember(20)] public string rbItem; }   // 20: LootItemDetails.cs item details
    [ProtoContract] public sealed class PLootFile
    {
        [ProtoMember(1)] public string filename = string.Empty;
        [ProtoMember(2)] public List<PLootItem> items = new();
        [ProtoMember(3)] public int respawnRateMin = 1; [ProtoMember(4)] public int respawnRateMax = 1;
        [ProtoMember(5)] public int refreshRateMin = 1; [ProtoMember(6)] public int refreshRateMax = 1;
        [ProtoMember(7)] public int spawnAmountMin = 1; [ProtoMember(8)] public int spawnAmountMax = 1;
    }
    [ProtoContract] public sealed class PVendItem
    {
        [ProtoMember(1)] public string sellItemShortname; [ProtoMember(2)] public int sellItemAmount; [ProtoMember(3)] public bool sellItemBlueprint;
        [ProtoMember(4)] public string currencyItemShortname; [ProtoMember(5)] public int currencyItemAmount; [ProtoMember(6)] public bool currencyItemBlueprint;
        [ProtoMember(7)] public int weight;
        [ProtoMember(20)] public string rbItem;   // LootItemDetails.cs item details of the sold item
    }
    [ProtoContract] public sealed class PVendFile { [ProtoMember(1)] public string filename = string.Empty; [ProtoMember(2)] public List<PVendItem> items = new(); }

    static string LootPresetDir => UserFile("LootPresets");
    static string VendPresetDir => UserFile("VendingPresets");
    const string LootExt = ".lprof", VendExt = ".vprof";   // standard profile file extensions

    static T ReadPresetFile<T>(string path) where T : class
    {
        try
        {
            using var fs = System.IO.File.OpenRead(path);
            var raw = Lz4NetFraming.DecompressAll(fs);
            using var ms = new System.IO.MemoryStream(raw);
            return Serializer.Deserialize<T>(ms);
        }
        catch (System.Exception ex) { GD.PrintErr($"[profiles] cannot read {path}: {ex.Message}"); return null; }
    }

    static bool WritePresetFile<T>(string path, T data)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            using var pm = new System.IO.MemoryStream();
            Serializer.Serialize(pm, data);
            pm.Position = 0;
            using var fs = System.IO.File.Create(path);
            Lz4NetFraming.CompressAll(pm, fs, 1048576);
            return true;
        }
        catch (System.Exception ex) { GD.PrintErr($"[profiles] cannot write {path}: {ex.Message}"); return false; }
    }

    static LootContainer LootFromFile(PLootFile f, string name) => new()
    {
        filename = name, respawnRateMin = f.respawnRateMin, respawnRateMax = f.respawnRateMax, refreshRateMin = f.refreshRateMin, refreshRateMax = f.refreshRateMax,
        spawnAmountMin = f.spawnAmountMin, spawnAmountMax = f.spawnAmountMax,
        items = f.items.Select(i => new LootItem { shortname = i.shortname ?? "", minimum = i.minimum, maximum = i.maximum, blueprint = i.blueprint, x = string.IsNullOrEmpty(i.rbItem) ? null : i.rbItem }).ToList(),
    };
    static PLootFile LootToFile(LootContainer c) => new()
    {
        filename = c.filename ?? "", respawnRateMin = c.respawnRateMin, respawnRateMax = c.respawnRateMax, refreshRateMin = c.refreshRateMin, refreshRateMax = c.refreshRateMax,
        spawnAmountMin = c.spawnAmountMin, spawnAmountMax = c.spawnAmountMax,
        items = c.items.Select(i => new PLootItem { shortname = i.shortname, minimum = i.minimum, maximum = i.maximum, blueprint = i.blueprint, rbItem = i.x }).ToList(),
    };
    static VendContainer VendFromFile(PVendFile f, string name) => new()
    {
        filename = name,
        items = f.items.Select(i => new VendItem { sellItem = i.sellItemShortname ?? "", sellAmount = i.sellItemAmount, sellBP = i.sellItemBlueprint, currency = i.currencyItemShortname ?? "", currencyAmount = i.currencyItemAmount, currencyBP = i.currencyItemBlueprint, weight = i.weight, x = string.IsNullOrEmpty(i.rbItem) ? null : i.rbItem }).ToList(),
    };
    static PVendFile VendToFile(VendContainer c) => new()
    {
        filename = c.filename ?? "",
        items = c.items.Select(i => new PVendItem { sellItemShortname = i.sellItem, sellItemAmount = i.sellAmount, sellItemBlueprint = i.sellBP, currencyItemShortname = i.currency, currencyItemAmount = i.currencyAmount, currencyItemBlueprint = i.currencyBP, weight = i.weight, rbItem = i.x }).ToList(),
    };

    // Load: every *.ext in the folder, filename = file name without extension.
    List<LootContainer> LootFolderPresets()
    {
        var l = new List<LootContainer>();
        try
        {
            System.IO.Directory.CreateDirectory(LootPresetDir);
            foreach (var f in System.IO.Directory.GetFiles(LootPresetDir, "*" + LootExt).OrderBy(x => x))
            { var d = ReadPresetFile<PLootFile>(f); if (d != null) l.Add(LootFromFile(d, System.IO.Path.GetFileNameWithoutExtension(f))); }
        }
        catch (System.Exception ex) { GD.PrintErr($"[loot] presets: {ex.Message}"); }
        return l;
    }
    List<VendContainer> VendFolderPresets()
    {
        var l = new List<VendContainer>();
        try
        {
            System.IO.Directory.CreateDirectory(VendPresetDir);
            foreach (var f in System.IO.Directory.GetFiles(VendPresetDir, "*" + VendExt).OrderBy(x => x))
            { var d = ReadPresetFile<PVendFile>(f); if (d != null) l.Add(VendFromFile(d, System.IO.Path.GetFileNameWithoutExtension(f))); }
        }
        catch (System.Exception ex) { GD.PrintErr($"[vending] presets: {ex.Message}"); }
        return l;
    }

    // Library = the map's profiles, then folder profiles not in the map (by name).
    List<LootContainer> LootLibrary()
    {
        var l = (_loot ?? new()).ToList();
        foreach (var f in LootFolderPresets()) if (!l.Any(x => x.filename == f.filename)) l.Add(f);
        return l;
    }
    List<VendContainer> VendLibrary()
    {
        var l = (_vending ?? new()).ToList();
        foreach (var f in VendFolderPresets()) if (!l.Any(x => x.filename == f.filename)) l.Add(f);
        return l;
    }

    // ---------------------------------------------------------------- item catalog (ItemDefinition on *.item.prefab roots)
    public sealed class ItemDef { public string Short, Name, Path; public int Cat, Id; }
    List<ItemDef> _items; Dictionary<string, ItemDef> _itemByShort;

    static string PhraseText(object o)
    {
        if (o is string s) return s;
        if (o is not System.Collections.IDictionary d) return null;
        foreach (System.Collections.DictionaryEntry e in d) if (e.Key is string k && k.ToLowerInvariant().Contains("english") && e.Value is string v && v.Length > 0) return v;
        foreach (System.Collections.DictionaryEntry e in d) if (e.Key is string k && k.ToLowerInvariant().Contains("translated") && e.Value is string v && v.Length > 0) return v;
        return null;
    }

    List<ItemDef> ItemCatalog()
    {
        if (_items != null) return _items;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var list = new List<ItemDef>();
        bool dumped = false;
        if (bundles != null && pool != null)
            foreach (var p in pool.Paths.Where(p => p.EndsWith(".item.prefab")))
            {
                GameObject go = null; try { go = ResolveDataGo(p); } catch { }
                if (go == null) continue;
                try
                {
                    go.EnsureLinks();
                    foreach (var cp in go.m_Components)
                    {
                        if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "ItemDefinition") continue;
                        if (mb.ToType() is not System.Collections.IDictionary t) continue;
                        string sn = t["shortname"] as string;
                        if (string.IsNullOrEmpty(sn)) continue;
                        if (!dumped && t["displayName"] is System.Collections.IDictionary dd) { dumped = true; GD.Print("[items] displayName fields: " + string.Join(",", dd.Keys.Cast<object>())); }
                        string nm = PhraseText(t["displayName"]);
                        int cat = 0, iid = 0; try { cat = System.Convert.ToInt32(t["category"]); } catch { } try { iid = System.Convert.ToInt32(t["itemid"]); } catch { }
                        list.Add(new ItemDef { Path = p, Short = sn, Name = string.IsNullOrEmpty(nm) ? sn : nm, Cat = cat, Id = iid });
                        break;
                    }
                }
                catch (System.Exception ex) { GD.PrintErr($"[items] {p}: {ex.Message}"); }
            }
        _items = list.GroupBy(i => i.Short).Select(g => g.First()).OrderBy(i => i.Name, System.StringComparer.OrdinalIgnoreCase).ToList();
        _itemByShort = _items.ToDictionary(i => i.Short);
        GD.Print($"[items] {_items.Count} item definitions in {sw.ElapsedMilliseconds} ms");
        return _items;
    }
    string ItemName(string sn) { ItemCatalog(); return sn != null && _itemByShort.TryGetValue(sn, out var d) ? d.Name : sn ?? "?"; }

    // ---------------------------------------------------------------- profile managers (one window each)
    sealed class ProfEd
    {
        public bool Vend; public PanelContainer Panel; public OptionButton Preset; public LineEdit Name, Search; public VBoxContainer Rows; public ItemList Items;
        public LineEdit RespMin, RespMax, RefMin, RefMax, AmtMin, AmtMax; public Label Msg;
        public LootContainer Loot = new(); public VendContainer Vending = new();
        public List<string> PresetNames = new(); public List<ItemDef> Shown = new();
    }
    ProfEd _lootEd, _vendEd;

    bool ProfileEditorShown(bool vend) => (vend ? _vendEd : _lootEd)?.Panel.Visible == true;

    void ToggleProfileEditor(bool vend)
    {
        var e = vend ? _vendEd : _lootEd;
        if (e == null) { e = BuildProfileEditor(vend); if (vend) _vendEd = e; else _lootEd = e; }
        e.Panel.Visible = !e.Panel.Visible;
        if (e.Panel.Visible) { e.Msg.Text = ""; ProfFillPresets(e); ProfFillItems(e); ProfFillRows(e); e.Panel.MoveToFront(); }
        GD.Print($"[{(vend ? "vending" : "loot")}] profile manager={e.Panel.Visible}");
    }

    ProfEd BuildProfileEditor(bool vend)
    {
        var e = new ProfEd { Vend = vend };
        var vs = GetViewport().GetVisibleRect().Size;
        int w = 700;   // non-modal windows stay under 45 % of the screen (WindowCaps.cs)
        e.Panel = new PanelContainer { Name = vend ? "VendingProfileManager" : "LootProfileManager", Position = new Vector2(Mathf.Max(10, (vs.X - w) / 2), 70), CustomMinimumSize = new Vector2(w, 560), Visible = false };
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 6);
        e.Preset = new OptionButton { CustomMinimumSize = new Vector2(170, 0), FitToLongestItem = false, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Profiles in this map and in your " + (vend ? "VendingPresets" : "LootPresets") + " folder" };
        var load = new Button { Text = "Load Preset" }; load.Pressed += () => ProfLoadPreset(e, e.Preset.Selected);
        var nw = new Button { Text = "New Preset" }; nw.Pressed += () => ProfNew(e);
        var rm = new Button { Text = "Remove From Map", TooltipText = "Remove the selected profile from this map's data (the preset file is kept)" }; rm.Pressed += () => ProfRemoveFromMap(e);
        var folder = new Button { Text = "Open Folder", TooltipText = vend ? VendPresetDir : LootPresetDir };
        folder.Pressed += () => { System.IO.Directory.CreateDirectory(vend ? VendPresetDir : LootPresetDir); OS.ShellOpen(vend ? VendPresetDir : LootPresetDir); };
        top.AddChild(e.Preset); top.AddChild(load); top.AddChild(nw); top.AddChild(rm); top.AddChild(folder);
        v.AddChild(top);
        e.Name = new LineEdit { PlaceholderText = "Enter a name...", CustomMinimumSize = new Vector2(300, 0) };
        e.Name.TextChanged += t => { if (vend) e.Vending.filename = t; else e.Loot.filename = t; };
        var nameRow = new HBoxContainer(); nameRow.AddChild(new Label { Text = "Profile name", CustomMinimumSize = new Vector2(120, 0) }); nameRow.AddChild(e.Name);
        v.AddChild(nameRow);
        if (!vend)
        {
            var g = new GridContainer { Columns = 3 }; g.AddThemeConstantOverride("h_separation", 8);
            LineEdit Num(string tip, System.Action<int> set)
            {
                var le = new LineEdit { CustomMinimumSize = new Vector2(90, 0), TooltipText = tip };
                le.TextChanged += t => { if (int.TryParse(t, out var x)) set(x); };
                g.AddChild(le); return le;
            }
            g.AddChild(new Label { Text = "Respawn Rate :", CustomMinimumSize = new Vector2(120, 0) });
            e.RespMin = Num("The minimum amount of time in minutes from when a container is destroyed until it respawns", x => e.Loot.respawnRateMin = x);
            e.RespMax = Num("The maximum amount of time in minutes from when a container is destroyed until it respawns", x => e.Loot.respawnRateMax = x);
            g.AddChild(new Label { Text = "Refresh Rate :" });
            e.RefMin = Num("The minimum amount of time in minutes between loot in this container is refreshed", x => e.Loot.refreshRateMin = x);
            e.RefMax = Num("The maximum amount of time in minutes between loot in this container is refreshed", x => e.Loot.refreshRateMax = x);
            g.AddChild(new Label { Text = "Items To Spawn :" });
            e.AmtMin = Num("The minimum amount of items to spawn in the containers with this profile", x => e.Loot.spawnAmountMin = x);
            e.AmtMax = Num("The maximum amount of items to spawn in the containers with this profile", x => e.Loot.spawnAmountMax = x);
            v.AddChild(g);
        }
        var body = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; body.AddThemeConstantOverride("separation", 10);
        var left = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 2f };
        left.AddChild(new Label { Text = "Contents" });
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 300), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        e.Rows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(e.Rows); left.AddChild(scroll);
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1f, CustomMinimumSize = new Vector2(200, 0) };
        right.AddChild(new Label { Text = "Item List" });
        e.Search = new LineEdit { PlaceholderText = "Search..." };
        e.Search.TextChanged += _ => ProfFillItems(e);
        right.AddChild(e.Search);
        e.Items = new ItemList { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(200, 280), TooltipText = "Click an item to add it to the contents" };
        e.Items.ItemClicked += (ix, _, btn) => { if (btn == (long)MouseButton.Left && ix >= 0 && ix < e.Shown.Count) ProfAddItem(e, e.Shown[(int)ix].Short); };
        right.AddChild(e.Items);
        body.AddChild(left); body.AddChild(right);
        v.AddChild(body);
        var bottom = new HBoxContainer(); bottom.AddThemeConstantOverride("separation", 10);
        var save = new Button { Text = "Save Preset", CustomMinimumSize = new Vector2(140, 0) }; save.Pressed += () => ProfSave(e);
        e.Msg = new Label { Text = "", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        bottom.AddChild(save); bottom.AddChild(e.Msg);
        v.AddChild(bottom);
        e.Panel.AddChild(v);
        MakeFloating(e.Panel, vend ? "Vending Profile Manager" : "Loot Profile Manager", w, 600);
        ProfNew(e);
        return e;
    }

    void ProfMsg(ProfEd e, string m, bool err) { e.Msg.Text = m; e.Msg.AddThemeColorOverride("font_color", err ? new Color(1f, 0.55f, 0.45f) : new Color(0.6f, 0.95f, 0.6f)); if (_status != null) _status.Text = m; GD.Print($"[{(e.Vend ? "vending" : "loot")}] {m}"); }

    void ProfFillPresets(ProfEd e, string select = null)
    {
        e.PresetNames = e.Vend ? VendLibrary().Select(x => x.filename).ToList() : LootLibrary().Select(x => x.filename).ToList();
        var inMap = new HashSet<string>(e.Vend ? (_vending ?? new()).Select(x => x.filename) : (_loot ?? new()).Select(x => x.filename));
        e.Preset.Clear();
        foreach (var n in e.PresetNames) e.Preset.AddItem(inMap.Contains(n) ? n : n + "  (preset file)");
        int ix = select != null ? e.PresetNames.IndexOf(select) : -1;
        e.Preset.Selected = ix >= 0 ? ix : (e.PresetNames.Count > 0 ? 0 : -1);
    }

    void ProfFillItems(ProfEd e)
    {
        string f = (e.Search.Text ?? "").Trim().ToLowerInvariant();
        e.Items.Clear(); e.Shown.Clear();
        foreach (var it in ItemCatalog())
        {
            if (f.Length > 0 && !it.Name.ToLowerInvariant().Contains(f) && !it.Short.Contains(f)) continue;
            e.Shown.Add(it);
            int ix = e.Items.AddItem(it.Name);
            e.Items.SetItemTooltip(ix, it.Short);
        }
    }

    void FillItemOptions(OptionButton ob, string selected)
    {
        int sel = -1, i = 0;
        foreach (var it in ItemCatalog()) { ob.AddItem(it.Name); ob.SetItemMetadata(i, it.Short); if (it.Short == selected) sel = i; i++; }
        if (sel < 0 && !string.IsNullOrEmpty(selected)) { ob.AddItem(selected); ob.SetItemMetadata(i, selected); sel = i; }
        ob.Selected = sel;
    }

    void ProfFillRows(ProfEd e)
    {
        foreach (var c in e.Rows.GetChildren()) { e.Rows.RemoveChild(c); c.QueueFree(); }
        if (!e.Vend)
        {
            var head = new HBoxContainer();
            head.AddChild(new Label { Text = "Item", CustomMinimumSize = new Vector2(150, 0) });
            head.AddChild(new Label { Text = "Min", CustomMinimumSize = new Vector2(70, 0) });
            head.AddChild(new Label { Text = "Max", CustomMinimumSize = new Vector2(70, 0) });
            head.AddChild(new Label { Text = "Blueprint" });
            e.Rows.AddChild(head);
            for (int i = 0; i < e.Loot.items.Count; i++)
            {
                var it = e.Loot.items[i]; int ix = i;
                var r = new HBoxContainer { Name = $"Row{i}" };
                r.AddChild(new Label { Text = ItemName(it.shortname), CustomMinimumSize = new Vector2(150, 0), TooltipText = it.shortname, AutowrapMode = TextServer.AutowrapMode.WordSmart });
                var mn = new LineEdit { Text = it.minimum.ToString(), CustomMinimumSize = new Vector2(70, 0) }; mn.TextChanged += t => { if (int.TryParse(t, out var x)) it.minimum = x; };
                var mx = new LineEdit { Text = it.maximum.ToString(), CustomMinimumSize = new Vector2(70, 0) }; mx.TextChanged += t => { if (int.TryParse(t, out var x)) it.maximum = x; };
                var bp = new CheckBox { ButtonPressed = it.blueprint, TooltipText = "Is Blueprint" }; bp.Toggled += on => it.blueprint = on;
                var del = new Button { Text = "✕", TooltipText = "Remove" }; del.Pressed += () => { e.Loot.items.RemoveAt(ix); ProfFillRows(e); };
                r.AddChild(mn); r.AddChild(mx); r.AddChild(bp); r.AddChild(del);
                LootItemDetailsRowButton(r, it.shortname, () => it.x, s => { it.x = s; ProfFillRows(e); }, false, false);   // LootItemDetailsUi.cs: item details
                e.Rows.AddChild(r);
            }
        }
        else
        {
            for (int i = 0; i < e.Vending.items.Count; i++)
            {
                var it = e.Vending.items[i]; int ix = i;
                var box = new VBoxContainer { Name = $"Row{i}" };
                var r1 = new HBoxContainer(); r1.AddThemeConstantOverride("separation", 6);
                r1.AddChild(new Label { Text = "Selling:", CustomMinimumSize = new Vector2(60, 0) });
                r1.AddChild(new Label { Text = ItemName(it.sellItem), CustomMinimumSize = new Vector2(150, 0), TooltipText = it.sellItem, AutowrapMode = TextServer.AutowrapMode.WordSmart });
                r1.AddChild(new Label { Text = "Amount", TooltipText = "The amount of the item being sold is given for each purchase" });
                var sa = new LineEdit { Text = it.sellAmount.ToString(), CustomMinimumSize = new Vector2(70, 0), TooltipText = "The amount of the item being sold is given for each purchase" }; sa.TextChanged += t => { if (int.TryParse(t, out var x)) it.sellAmount = x; };
                var sbp = new CheckBox { Text = "Is Blueprint", ButtonPressed = it.sellBP }; sbp.Toggled += on => it.sellBP = on;
                r1.AddChild(sa); r1.AddChild(sbp);
                r1.AddChild(new Label { Text = "Weight", TooltipText = "The higher this number is the more likely this will be chosen" });
                var wt = new LineEdit { Text = it.weight.ToString(), CustomMinimumSize = new Vector2(60, 0), TooltipText = "The higher this number is the more likely this will be chosen" }; wt.TextChanged += t => { if (int.TryParse(t, out var x)) it.weight = x; };
                r1.AddChild(wt);
                var del = new Button { Text = "✕", TooltipText = "Remove" }; del.Pressed += () => { e.Vending.items.RemoveAt(ix); ProfFillRows(e); };
                r1.AddChild(del);
                var r2 = new HBoxContainer(); r2.AddThemeConstantOverride("separation", 6);
                r2.AddChild(new Label { Text = "Cost:", CustomMinimumSize = new Vector2(60, 0) });
                var cur = new OptionButton { CustomMinimumSize = new Vector2(150, 0), FitToLongestItem = false, ClipText = true };
                FillItemOptions(cur, it.currency);
                cur.ItemSelected += s => it.currency = cur.GetItemMetadata((int)s).AsString();
                r2.AddChild(cur);
                r2.AddChild(new Label { Text = "Amount", TooltipText = "The amount of the item being used as currency is taken for each purchase" });
                var ca = new LineEdit { Text = it.currencyAmount.ToString(), CustomMinimumSize = new Vector2(70, 0), TooltipText = "The amount of the item being used as currency is taken for each purchase" }; ca.TextChanged += t => { if (int.TryParse(t, out var x)) it.currencyAmount = x; };
                var cbp = new CheckBox { Text = "Is Blueprint", ButtonPressed = it.currencyBP }; cbp.Toggled += on => it.currencyBP = on;
                r2.AddChild(ca); r2.AddChild(cbp);
                var r3 = new HBoxContainer(); r3.AddThemeConstantOverride("separation", 6); r3.AddChild(new Label { Text = "", CustomMinimumSize = new Vector2(60, 0) });
                LootItemDetailsRowButton(r3, it.sellItem, () => it.x, s => { it.x = s; ProfFillRows(e); }, false, false, true);   // LootItemDetailsUi.cs: details of the sold item
                box.AddChild(r1); box.AddChild(r2); box.AddChild(r3); box.AddChild(new HSeparator());
                e.Rows.AddChild(box);
            }
        }
    }

    void ProfShowHeader(ProfEd e)
    {
        e.Name.Text = e.Vend ? e.Vending.filename : e.Loot.filename;
        if (!e.Vend)
        {
            e.RespMin.Text = e.Loot.respawnRateMin.ToString(); e.RespMax.Text = e.Loot.respawnRateMax.ToString();
            e.RefMin.Text = e.Loot.refreshRateMin.ToString(); e.RefMax.Text = e.Loot.refreshRateMax.ToString();
            e.AmtMin.Text = e.Loot.spawnAmountMin.ToString(); e.AmtMax.Text = e.Loot.spawnAmountMax.ToString();
        }
    }

    void ProfNew(ProfEd e)
    {
        e.Loot = new LootContainer { filename = "" }; e.Vending = new VendContainer { filename = "" };
        ProfShowHeader(e); ProfFillRows(e); e.Msg.Text = "";
    }

    bool ProfLoadPreset(ProfEd e, long ix)
    {
        if (ix < 0 || ix >= e.PresetNames.Count) return false;
        string n = e.PresetNames[(int)ix];
        if (e.Vend) { var c = VendLibrary().FirstOrDefault(x => x.filename == n); if (c == null) return false; e.Vending = c.Clone(); }
        else { var c = LootLibrary().FirstOrDefault(x => x.filename == n); if (c == null) return false; e.Loot = c.Clone(); }
        ProfShowHeader(e); ProfFillRows(e); e.Msg.Text = "";
        return true;
    }

    void ProfAddItem(ProfEd e, string sn)
    {
        if (e.Vend) e.Vending.items.Add(new VendItem { sellItem = sn, sellAmount = 1, sellBP = false, currency = "scrap", currencyAmount = 1, currencyBP = false, weight = 1 });   // VendingItemData(item, scrap)
        else e.Loot.items.Add(new LootItem { shortname = sn, minimum = 1, maximum = 1, blueprint = false });                                                                  // LootableItemData(item)
        ProfFillRows(e);
    }

    // SavePreset: contents + name required; writes the preset file and the map's copy (one undo step for the map data).
    string ProfSave(ProfEd e)
    {
        string name = (e.Name.Text ?? "").Trim();
        if (!e.Vend)
        {
            static int P(LineEdit le, int d) => int.TryParse(le.Text, out var x) ? x : d;
            var l = e.Loot;
            l.respawnRateMin = P(e.RespMin, l.respawnRateMin); l.respawnRateMax = P(e.RespMax, l.respawnRateMax);
            l.refreshRateMin = P(e.RefMin, l.refreshRateMin); l.refreshRateMax = P(e.RefMax, l.refreshRateMax);
            l.spawnAmountMin = P(e.AmtMin, l.spawnAmountMin); l.spawnAmountMax = P(e.AmtMax, l.spawnAmountMax);
        }
        int count = e.Vend ? e.Vending.items.Count : e.Loot.items.Count;
        if (count == 0) { ProfMsg(e, "You must add items to the contents list", true); return "nocontents"; }
        if (name.Length == 0) { ProfMsg(e, e.Vend ? "You must enter a name for this vending profile" : "You must enter a name for this loot profile", true); return "noname"; }
        if (name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Contains(':')) { ProfMsg(e, "The profile name can not contain : \\ / * ? \" < > |", true); return "badname"; }
        if (e.Vend)
        {
            e.Vending.filename = name;
            if (!WritePresetFile(System.IO.Path.Combine(VendPresetDir, name + VendExt), VendToFile(e.Vending))) { ProfMsg(e, "Could not write the preset file", true); return "io"; }
            VendPutInMap(e.Vending.Clone(), "save vending profile");
            ProfMsg(e, "Saved vending profile!", false);
        }
        else
        {
            e.Loot.filename = name;
            if (!WritePresetFile(System.IO.Path.Combine(LootPresetDir, name + LootExt), LootToFile(e.Loot))) { ProfMsg(e, "Could not write the preset file", true); return "io"; }
            LootPutInMap(e.Loot.Clone(), "save loot profile");
            ProfMsg(e, "Saved loot profile!", false);
        }
        ProfFillPresets(e, name);
        RefreshLvAssign();
        return null;
    }

    void ProfRemoveFromMap(ProfEd e)
    {
        int ix = e.Preset.Selected; if (ix < 0 || ix >= e.PresetNames.Count) return;
        string n = e.PresetNames[ix];
        if (e.Vend)
        {
            if (_vending == null || !_vending.Any(x => x.filename == n)) { ProfMsg(e, $"'{n}' is not in this map", true); return; }
            var b = _vending.Select(x => x.Clone()).ToList(); _vending.RemoveAll(x => x.filename == n);
            _vendingDirty = true; WriteVendingBlob();
            Push(new EntityOp<VendContainer>("remove vending profile", _vending, b, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); RefreshLvAssign(); }));
        }
        else
        {
            if (_loot == null || !_loot.Any(x => x.filename == n)) { ProfMsg(e, $"'{n}' is not in this map", true); return; }
            var b = _loot.Select(x => x.Clone()).ToList(); _loot.RemoveAll(x => x.filename == n);
            _lootDirty = true;
            Push(new EntityOp<LootContainer>("remove loot profile", _loot, b, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); RefreshLvAssign(); }));
        }
        ProfMsg(e, $"Removed '{n}' from this map", false);
        ProfFillPresets(e); RefreshLvAssign();
    }

    // Insert or replace a profile in the map list (undoable). Returns false when it was already identical.
    bool LootPutInMap(LootContainer c, string label)
    {
        _loot ??= new List<LootContainer>();
        int i = _loot.FindIndex(x => x.filename == c.filename);
        if (i >= 0 && LootSame(_loot[i], c)) return false;
        var b = _loot.Select(x => x.Clone()).ToList();
        if (i >= 0) _loot[i] = c; else _loot.Add(c);
        _lootDirty = true;
        Push(new EntityOp<LootContainer>(label, _loot, b, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); RefreshLvAssign(); }));
        RefreshLootPanel();
        return true;
    }
    bool VendPutInMap(VendContainer c, string label)
    {
        _vending ??= new List<VendContainer>();
        int i = _vending.FindIndex(x => x.filename == c.filename);
        if (i >= 0 && VendSame(_vending[i], c)) return false;
        var b = _vending.Select(x => x.Clone()).ToList();
        if (i >= 0) _vending[i] = c; else _vending.Add(c);
        _vendingDirty = true; WriteVendingBlob();
        Push(new EntityOp<VendContainer>(label, _vending, b, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); RefreshLvAssign(); }));
        RefreshVendingPanel();
        return true;
    }
    static bool LootSame(LootContainer a, LootContainer b) => a.filename == b.filename && a.respawnRateMin == b.respawnRateMin && a.respawnRateMax == b.respawnRateMax && a.refreshRateMin == b.refreshRateMin && a.refreshRateMax == b.refreshRateMax && a.spawnAmountMin == b.spawnAmountMin && a.spawnAmountMax == b.spawnAmountMax
        && a.items.Count == b.items.Count && a.items.Zip(b.items).All(p => p.First.shortname == p.Second.shortname && p.First.minimum == p.Second.minimum && p.First.maximum == p.Second.maximum && p.First.blueprint == p.Second.blueprint && p.First.x == p.Second.x);
    static bool VendSame(VendContainer a, VendContainer b) => a.filename == b.filename && a.noDynamicPrice == b.noDynamicPrice && a.items.Count == b.items.Count
        && a.items.Zip(b.items).All(p => p.First.sellItem == p.Second.sellItem && p.First.sellAmount == p.Second.sellAmount && p.First.sellBP == p.Second.sellBP && p.First.currency == p.Second.currency && p.First.currencyAmount == p.Second.currencyAmount && p.First.currencyBP == p.Second.currencyBP && p.First.weight == p.Second.weight && p.First.x == p.Second.x);

    // ---------------------------------------------------------------- assignment on the selected container (VendingLootTools)
    PanelContainer _lvPanel; Label _lvTitle; CheckBox _lvUse; OptionButton _lvPreset; Button _lvEdit; Label _lvNote;
    List<string> _lvNames = new(); int _lvKind; bool _lvFilling;

    // MLBEAKFLOIE(category): Split(':'), [3] = the profile ("":::name" → ["","","","name"]).
    static string CategoryProfile(string cat)
    {
        if (string.IsNullOrEmpty(cat)) return "";
        var a = cat.Split(':');
        return a.Length > 3 ? a[3] : "";
    }

    List<Inst> LvTargets(int kind) => _selection.Concat(_selected != null ? new[] { _selected } : System.Array.Empty<Inst>()).Distinct()
        .Where(i => InstAlive(i) && !EntProxySet.Contains(i) && !IsBlockInst(i) && EntKind(InstPath(i)) == kind).ToList();

    void LvOnSelect(Inst ins)
    {
        int k = ins != null && InstAlive(ins) && !EntProxySet.Contains(ins) ? EntKind(InstPath(ins)) : 0;
        if (k != 1 && k != 2) { if (_lvPanel != null) _lvPanel.Visible = false; return; }
        if (_lvPanel == null) BuildLvPanel();
        _lvKind = k; _lvPanel.Visible = true;
        RefreshLvAssign();
    }

    void BuildLvPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _lvPanel = new PanelContainer { Name = "LootVendingAssign", Position = new Vector2(vs.X - 360, 560), CustomMinimumSize = new Vector2(330, 0), Visible = false };
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        _lvTitle = new Label();
        _lvUse = new CheckBox { Text = "Use Custom Loot Preset" };
        _lvUse.Toggled += on => { if (!_lvFilling) LvApply(on); };
        _lvPreset = new OptionButton { CustomMinimumSize = new Vector2(300, 0) };
        _lvPreset.ItemSelected += _ => { if (!_lvFilling && _lvUse.ButtonPressed) LvApply(true); };
        _lvEdit = new Button { Text = "Edit Loot Profiles" };
        _lvEdit.Pressed += () => { var e = _lvKind == 2 ? _vendEd : _lootEd; if (e == null || !e.Panel.Visible) ToggleProfileEditor(_lvKind == 2); };
        _lvNote = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        _lvNote.AddThemeColorOverride("font_color", new Color(0.75f, 0.8f, 0.9f));
        v.AddChild(_lvTitle); v.AddChild(_lvUse); v.AddChild(_lvPreset); v.AddChild(_lvEdit); v.AddChild(_lvNote);
        _lvPanel.AddChild(v);
        MakeFloating(_lvPanel, "Loot / Vending", 330, 0);
    }

    void RefreshLvAssign()
    {
        if (_lvPanel == null || !_lvPanel.Visible) return;
        var targets = LvTargets(_lvKind);
        if (targets.Count == 0) { _lvPanel.Visible = false; return; }
        bool vend = _lvKind == 2;
        _lvFilling = true;
        _lvUse.Text = vend ? "Use Custom Vending Preset" : "Use Custom Loot Preset";
        _lvUse.TooltipText = vend ? "Select a custom vending profile to assign to this vending machine" : "Select a custom loot profile to assign to this loot container";
        _lvEdit.Text = vend ? "Edit Vending Profiles" : "Edit Loot Profiles";
        _lvTitle.Text = targets.Count == 1 ? $"{(vend ? "Vending machine" : "Loot container")}: {InstName(targets[0])}" : $"{targets.Count} {(vend ? "vending machines" : "loot containers")} selected";
        _lvNames = vend ? VendLibrary().Select(x => x.filename).ToList() : LootLibrary().Select(x => x.filename).ToList();
        string cur = CategoryProfile(CoopCatOf(targets[0]));
        bool mixed = targets.Any(t => CategoryProfile(CoopCatOf(t)) != cur);
        if (cur.Length > 0 && !_lvNames.Contains(cur)) _lvNames.Add(cur);
        _lvPreset.Clear();
        var inMap = new HashSet<string>(vend ? (_vending ?? new()).Select(x => x.filename) : (_loot ?? new()).Select(x => x.filename));
        foreach (var n in _lvNames) _lvPreset.AddItem(inMap.Contains(n) ? n : (n == cur ? n + "  (missing!)" : n + "  (preset file)"));
        _lvPreset.Selected = cur.Length > 0 ? _lvNames.IndexOf(cur) : (_lvNames.Count > 0 ? 0 : -1);
        _lvUse.ButtonPressed = cur.Length > 0;
        _lvUse.Disabled = _lvNames.Count == 0;
        _lvNote.Text = _lvNames.Count == 0 ? $"No {(vend ? "vending" : "loot")} profiles yet — create one in the profile manager."
            : mixed ? "The selection uses different profiles; choosing one sets all of them."
            : cur.Length > 0 ? $"Saved as category \":::{cur}\"." : "Uses the game's default contents.";
        _lvFilling = false;
    }

    sealed class CategoryOp : IUndoable
    {
        readonly Main m; readonly List<(Inst ins, string before, string after)> l; readonly string label;
        public CategoryOp(Main m, string label, List<(Inst, string, string)> l) { this.m = m; this.label = label; this.l = l; }
        public string Label => label;
        public void DoUndo() { foreach (var (i, b, _) in l) m.SetInstCategory(i, b); m.RefreshLvAssign(); }
        public void DoRedo() { foreach (var (i, _, a) in l) m.SetInstCategory(i, a); m.RefreshLvAssign(); }
    }

    void SetInstCategory(Inst ins, string cat)
    {
        if (string.IsNullOrEmpty(cat)) cat = "Decor";
        if (ins.MapIndex >= 0 && _world != null && ins.MapIndex < _world.prefabs.Count) _world.prefabs[ins.MapIndex].category = cat;
        if (ins.Orig == null) { ins.Modified = true; ins.Orig = new RustBuild.MapIO.PrefabData { id = ins.Id }; }
        ins.Orig.category = cat;
    }

    void LvApply(bool use)
    {
        int ix = _lvPreset.Selected;
        string prof = use && ix >= 0 && ix < _lvNames.Count ? _lvNames[ix] : "";
        AssignProfile(LvTargets(_lvKind), _lvKind == 2, prof);
        RefreshLvAssign();
    }

    // Standard assignment: category = ":::" + profile, or "Decor" when none.
    int AssignProfile(List<Inst> targets, bool vend, string prof)
    {
        if (targets.Count == 0) return 0;
        var ops = new List<IUndoable>();
        if (prof.Length > 0)
        {   // the map must carry every profile a container names
            if (vend && (_vending == null || !_vending.Any(x => x.filename == prof))) { var c = VendFolderPresets().FirstOrDefault(x => x.filename == prof); if (c != null) VendPutInMap(c, "add vending profile"); }
            if (!vend && (_loot == null || !_loot.Any(x => x.filename == prof))) { var c = LootFolderPresets().FirstOrDefault(x => x.filename == prof); if (c != null) LootPutInMap(c, "add loot profile"); }
        }
        string cat = prof.Length > 0 ? ":::" + prof : "Decor";
        var l = new List<(Inst, string, string)>();
        foreach (var t in targets) { string b = CoopCatOf(t); if (b != cat) { l.Add((t, b, cat)); SetInstCategory(t, cat); } }
        if (l.Count > 0) Push(new CategoryOp(this, vend ? "vending profile" : "loot profile", l));
        GD.Print($"[{(vend ? "vending" : "loot")}] {l.Count} container(s) -> {(prof.Length > 0 ? cat : "default contents")}");
        return l.Count;
    }
}
