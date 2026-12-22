using Godot;
using AssetStudio;
using System.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main
{
    // ---- Vending entity-blob editor (read-modify-write of the "vendingdata" XML blob) ----
    sealed class VendItem
    {
        public string sellItem; public int sellAmount; public bool sellBP; public string x;   // x: LootItemDetails.cs item details (JSON)
        public string currency; public int currencyAmount; public bool currencyBP; public int weight;
        public VendItem Clone() => (VendItem)MemberwiseClone();
    }
    sealed class VendContainer
    {
        public string filename; public List<VendItem> items = new();
        public bool noDynamicPrice;   // the server extension's "bypass dynamic pricing" (kept from maps of the other editor; <rbNoDynamicPrice>)
        public VendContainer Clone() { var c = new VendContainer { filename = filename, noDynamicPrice = noDynamicPrice }; foreach (var it in items) c.items.Add(it.Clone()); return c; }
    }

    void LoadVendingData(WorldData w)
    {
        _vendingMapData = null; _vending = null; _vendingDirty = false;
        foreach (var m in w.maps)
        {
            if (m.data == null) continue;
            string id = BlobCrypto.DecryptName(m.name, _loadedPrefabCount);
            if (id != "vendingdata") continue;
            XDocument doc;
            try { doc = XDocument.Parse(System.Text.Encoding.UTF8.GetString(m.data)); } catch { continue; }
            var list = new List<VendContainer>();
            foreach (var c in doc.Root?.Element("entities")?.Elements("VendingContainerData") ?? Enumerable.Empty<XElement>())
            {
                var vc = new VendContainer { filename = c.Element("filename")?.Value ?? "", noDynamicPrice = ParseBool(c.Element("rbNoDynamicPrice")?.Value) };
                foreach (var it in c.Element("items")?.Elements("VendingItemData") ?? Enumerable.Empty<XElement>())
                    vc.items.Add(new VendItem
                    {
                        sellItem = it.Element("sellItemShortname")?.Value ?? "",
                        sellAmount = ParseInt(it.Element("sellItemAmount")?.Value),
                        sellBP = ParseBool(it.Element("sellItemBlueprint")?.Value),
                        currency = it.Element("currencyItemShortname")?.Value ?? "",
                        currencyAmount = ParseInt(it.Element("currencyItemAmount")?.Value),
                        currencyBP = ParseBool(it.Element("currencyItemBlueprint")?.Value),
                        weight = ParseInt(it.Element("weight")?.Value),
                        x = LootItemDetailsFromXml(it),   // LootItemDetails.cs
                    });
                list.Add(vc);
            }
            _vending = list; _vendingMapData = m;
            GD.Print($"[vending] loaded {list.Count} container(s)");
            RefreshVendingPanel();
            return;
        }
        RefreshVendingPanel();
    }

    // Rebuild the vendingdata XML from _vending and write it back into the blob's MapData.data.
    void WriteVendingBlob()
    {
        if (_vendingMapData == null || _vending == null) return;
        _vendingMapData.data = BuildVendingXml();
    }

    byte[] BuildVendingXml()
    {
        var root = new XElement("SerializedVendingContainerData",
            new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"));
        var entities = new XElement("entities");
        foreach (var c in _vending)
        {
            var items = new XElement("items");
            foreach (var it in c.items)
                items.Add(new XElement("VendingItemData",
                    new XElement("sellItemShortname", it.sellItem),
                    new XElement("sellItemAmount", it.sellAmount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new XElement("sellItemBlueprint", it.sellBP ? "true" : "false"),
                    new XElement("currencyItemShortname", it.currency),
                    new XElement("currencyItemAmount", it.currencyAmount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new XElement("currencyItemBlueprint", it.currencyBP ? "true" : "false"),
                    new XElement("weight", it.weight.ToString(System.Globalization.CultureInfo.InvariantCulture)), LootItemDetailsXmlEl(it.x)));   // LootItemDetails.cs: item details
            entities.Add(new XElement("VendingContainerData", new XElement("filename", c.filename), items, c.noDynamicPrice ? new XElement("rbNoDynamicPrice", "true") : null));
        }
        root.Add(entities);
        var doc = new XDocument(new XDeclaration("1.0", null, null), root);
        var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = true, IndentChars = "  ", CloseOutput = false };
        using var ms = new System.IO.MemoryStream();
        using (var xw = System.Xml.XmlWriter.Create(ms, settings)) doc.Save(xw);
        return ms.ToArray();
    }

    void DebugVendingEdit()
    {
        if (_vending == null || _vending.Count == 0) { GD.Print("[vending] no vendingdata blob on this map"); return; }
        var it = _vending[0].items.Count > 0 ? _vending[0].items[0] : null;
        if (it == null) { GD.Print("[vending] first container has no items"); return; }
        var before = _vending.Select(x => x.Clone()).ToList();
        int oldAmt = it.currencyAmount;
        it.currencyAmount = 777;
        _vendingDirty = true;
        WriteVendingBlob();
        RefreshVendingPanel();
        Push(new EntityOp<VendContainer>("vending edit", _vending, before, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); }));
        GD.Print($"[vending] edited '{_vending[0].filename}' item0 currencyAmount {oldAmt} -> {it.currencyAmount} (blob rewritten, dirty={_vendingDirty})");
    }

    void DebugVendingDelete()
    {
        if (_vending == null || _vending.Count == 0) { GD.Print("[vending] no vendingdata blob on this map"); return; }
        var before = _vending.Select(x => x.Clone()).ToList();
        var c = _vending[0]; _vending.RemoveAt(0);
        _vendingDirty = true;
        WriteVendingBlob(); RefreshVendingPanel();
        Push(new EntityOp<VendContainer>("vending delete", _vending, before, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); }));
        GD.Print($"[vending] deleted '{c.filename}' remaining={_vending.Count}");
    }

    static readonly string[] VendEditFields = { "sellItem", "sellAmount", "sellBlueprint", "currency", "currencyAmount", "currencyBlueprint", "weight" };

    // Per-field vending item edit.
    // Returns true when applied; a failed numeric parse changes nothing and pushes no undo.
    bool EditVendField(int ci, int ii, string field, string val)
    {
        if (_vending == null || ci < 0 || ci >= _vending.Count) return false;
        var c = _vending[ci];
        if (ii < 0 || ii >= c.items.Count) return false;
        var it = c.items[ii];
        var before = _vending.Select(x => x.Clone()).ToList();
        string oldV;
        switch (field)
        {
            case "sellItem": oldV = it.sellItem; it.sellItem = val; break;
            case "sellAmount": if (!int.TryParse(val, out var sa)) return false; oldV = it.sellAmount.ToString(); it.sellAmount = sa; break;
            case "sellBlueprint": oldV = it.sellBP.ToString(); it.sellBP = ParseBool(val); break;
            case "currency": oldV = it.currency; it.currency = val; break;
            case "currencyAmount": if (!int.TryParse(val, out var ca)) return false; oldV = it.currencyAmount.ToString(); it.currencyAmount = ca; break;
            case "currencyBlueprint": oldV = it.currencyBP.ToString(); it.currencyBP = ParseBool(val); break;
            case "weight": if (!int.TryParse(val, out var wt)) return false; oldV = it.weight.ToString(); it.weight = wt; break;
            default: return false;
        }
        _vendingDirty = true;
        WriteVendingBlob();
        RefreshVendingPanel();
        Push(new EntityOp<VendContainer>("vending edit", _vending, before, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); }));
        GD.Print($"[vending] '{c.filename}' item{ii} {field}: {oldV} -> {val}");
        return true;
    }

    void DebugVendFieldEdit()
    {
        if (_vending == null || _vending.Count == 0 || _vending[0].items.Count == 0)
        { GD.Print("[vending] no editable container on this map"); return; }
        EditVendField(0, 0, "currencyAmount", "999");
    }

    // ---- Vending container/item LIST management (add/remove). Each op is undoable. ----
    void AddVendContainer(string name)
    {
        _vending ??= new List<VendContainer>();
        if (string.IsNullOrWhiteSpace(name)) name = $"custom_vend_{_vending.Count + 1}";
        var before = _vending.Select(x => x.Clone()).ToList();
        _vending.Add(new VendContainer { filename = name });
        _vendingDirty = true; WriteVendingBlob();
        if (_vendingPanel != null) _vendingPanel.Visible = true;
        RefreshVendingPanel();
        if (_vendEditC != null) _vendEditC.Selected = _vending.Count - 1;
        Push(new EntityOp<VendContainer>("vending add container", _vending, before, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); }));
        GD.Print($"[vending] +container '{name}' total={_vending.Count} mapData={(_vendingMapData == null ? "new" : "existing")}");
    }
    void RemoveVendContainer(int ci)
    {
        if (_vending == null || _vending.Count == 0) return;
        if (ci < 0 || ci >= _vending.Count) ci = _vending.Count - 1;
        var before = _vending.Select(x => x.Clone()).ToList();
        var c = _vending[ci]; _vending.RemoveAt(ci);
        _vendingDirty = true; WriteVendingBlob();
        RefreshVendingPanel();
        Push(new EntityOp<VendContainer>("vending remove container", _vending, before, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); }));
        GD.Print($"[vending] -container '{c.filename}' total={_vending.Count}");
    }
    void AddVendItem(int ci)
    {
        if (_vending == null || ci < 0 || ci >= _vending.Count) return;
        var before = _vending.Select(x => x.Clone()).ToList();
        _vending[ci].items.Add(new VendItem { sellItem = "rock", sellAmount = 1, currency = "scrap", currencyAmount = 1, weight = 1 });
        _vendingDirty = true; WriteVendingBlob();
        RefreshVendingPanel();
        if (_vendEditI != null) _vendEditI.Selected = _vending[ci].items.Count - 1; // vending OptionButton has no "(container)" row
        Push(new EntityOp<VendContainer>("vending add item", _vending, before, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); }));
        GD.Print($"[vending] +item in '{_vending[ci].filename}' items={_vending[ci].items.Count}");
    }
    void RemoveVendItem(int ci, int ii)
    {
        if (_vending == null || ci < 0 || ci >= _vending.Count) return;
        var c = _vending[ci];
        if (ii < 0 || ii >= c.items.Count) return;
        var before = _vending.Select(x => x.Clone()).ToList();
        c.items.RemoveAt(ii);
        _vendingDirty = true; WriteVendingBlob();
        RefreshVendingPanel();
        Push(new EntityOp<VendContainer>("vending remove item", _vending, before, _vending.Select(x => x.Clone()).ToList(), () => { _vendingDirty = true; WriteVendingBlob(); RefreshVendingPanel(); }));
        GD.Print($"[vending] -item {ii} from '{c.filename}' items={c.items.Count}");
    }

    void RebuildVendItemOptions()
    {
        if (_vendEditI == null) return;
        _vendEditI.Clear();
        int ci = _vendEditC != null ? (int)_vendEditC.Selected : -1;
        if (_vending != null && ci >= 0 && ci < _vending.Count)
            for (int i = 0; i < _vending[ci].items.Count; i++) _vendEditI.AddItem(i.ToString());
        _vendEditI.Selected = _vendEditI.ItemCount > 0 ? 0 : -1;
    }

    void BuildVendingPanel()
    {
        if (_uiLayer == null) _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 };
        var vs = GetViewport().GetVisibleRect().Size;
        _vendingPanel = new PanelContainer { Name = "Vending", Position = new Vector2(vs.X - 340, vs.Y - 330), CustomMinimumSize = new Vector2(320, 290), Visible = false };
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(320, 290) };
        var v = new VBoxContainer();
        v.AddChild(new Label { Text = "Vending Containers [` hide]" });
        _vendingLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Off };
        v.AddChild(_vendingLabel);
        // Per-field editor row : container + item + field + value + Apply.
        v.AddChild(new HSeparator());
        var vrow = new HBoxContainer();
        _vendEditC = new OptionButton { CustomMinimumSize = new Vector2(110, 0) };
        _vendEditI = new OptionButton { CustomMinimumSize = new Vector2(44, 0) };
        _vendEditF = new OptionButton { CustomMinimumSize = new Vector2(130, 0) };
        foreach (var f in VendEditFields) _vendEditF.AddItem(f);
        _vendEditF.Selected = 0;
        _vendEditC.ItemSelected += _ => RebuildVendItemOptions();
        vrow.AddChild(_vendEditC); vrow.AddChild(_vendEditI); vrow.AddChild(_vendEditF);
        v.AddChild(vrow);
        var vrow2 = new HBoxContainer();
        _vendEditVal = new LineEdit { CustomMinimumSize = new Vector2(160, 0), PlaceholderText = "new value" };
        var vapply = new Button { Text = "Apply" };
        vapply.Pressed += () =>
        {
            int ci = (int)_vendEditC.Selected, ii = (int)_vendEditI.Selected, fi = (int)_vendEditF.Selected;
            if (ci < 0 || ii < 0 || fi < 0) return;
            EditVendField(ci, ii, VendEditFields[fi], _vendEditVal.Text);
        };
        vrow2.AddChild(_vendEditVal); vrow2.AddChild(vapply);
        v.AddChild(vrow2);
        // Container/item LIST management (add/remove).
        var vrow3 = new HBoxContainer();
        _vendNewName = new LineEdit { CustomMinimumSize = new Vector2(110, 0), PlaceholderText = "new container" };
        var vaddc = new Button { Text = "+ Cont" }; vaddc.TooltipText = "Add a new vending container (name from field, blank = auto)";
        vaddc.Pressed += () => { AddVendContainer(_vendNewName?.Text ?? ""); if (_vendNewName != null) _vendNewName.Text = ""; };
        var vdelc = new Button { Text = "- Cont" }; vdelc.TooltipText = "Remove the selected vending container";
        vdelc.Pressed += () => RemoveVendContainer((int)_vendEditC.Selected);
        var vaddi = new Button { Text = "+ Item" }; vaddi.TooltipText = "Add a trade row to the selected container";
        vaddi.Pressed += () => AddVendItem((int)_vendEditC.Selected);
        var vdeli = new Button { Text = "- Item" }; vdeli.TooltipText = "Remove the selected trade row";
        vdeli.Pressed += () => RemoveVendItem((int)_vendEditC.Selected, (int)_vendEditI.Selected);
        vrow3.AddChild(_vendNewName); vrow3.AddChild(vaddc); vrow3.AddChild(vdelc); vrow3.AddChild(vaddi); vrow3.AddChild(vdeli);
        v.AddChild(vrow3);
        scroll.AddChild(v);
        _vendingPanel.AddChild(scroll);
        _vendingWin = MakeFloating(_vendingPanel, "Vending", 320, 330);
        RefreshVendingPanel();
    }

    void RefreshVendingPanel()
    {
        if (_vendingLabel == null) return;
        if (_vending == null || _vending.Count == 0) { _vendingLabel.Text = "(no vendingdata on this map)"; _vendEditC?.Clear(); _vendEditI?.Clear(); return; }
        var sb = new System.Text.StringBuilder();
        foreach (var c in _vending)
        {
            sb.AppendLine($"[{c.filename}] {c.items.Count} item(s)");
            foreach (var it in c.items)
                sb.AppendLine($"  {it.sellAmount}x {it.sellItem} -> {it.currencyAmount} {it.currency}");
        }
        _vendingLabel.Text = sb.ToString().TrimEnd();
        if (_vendEditC != null)
        {
            int sel = (int)_vendEditC.Selected;
            _vendEditC.Clear();
            if (_vending != null) foreach (var c in _vending) _vendEditC.AddItem(c.filename);
            _vendEditC.Selected = sel >= 0 && sel < _vendEditC.ItemCount ? sel : (_vendEditC.ItemCount > 0 ? 0 : -1);
            RebuildVendItemOptions();
        }
    }

    // ---- Loot entity-blob editor (read / create-write of the "lootcontainerdata" XML blob) ----
    // Schema = XmlSerializer of SerializedLootableContainerData:
    //   { List<LootableContainerData> entities } ; LootableContainerData { filename, items, respawnRateMin/Max,
    //   refreshRateMin/Max, spawnAmountMin/Max } ; LootableItemData { shortname, minimum, maximum, blueprint }.
    // A loot container is a PRESET (loot table) keyed by filename, NOT a world-positioned entity.
    sealed class LootItem
    {
        public string shortname; public int minimum; public int maximum; public bool blueprint; public string x;   // x: LootItemDetails.cs item details (JSON)
        public LootItem Clone() => (LootItem)MemberwiseClone();
    }
    sealed class LootContainer
    {
        public string filename; public List<LootItem> items = new();
        public int respawnRateMin = 1, respawnRateMax = 1, refreshRateMin = 1, refreshRateMax = 1, spawnAmountMin = 1, spawnAmountMax = 1;
        public LootContainer Clone() { var c = new LootContainer { filename = filename, respawnRateMin = respawnRateMin, respawnRateMax = respawnRateMax, refreshRateMin = refreshRateMin, refreshRateMax = refreshRateMax, spawnAmountMin = spawnAmountMin, spawnAmountMax = spawnAmountMax }; foreach (var it in items) c.items.Add(it.Clone()); return c; }
    }

    void LoadLootData(WorldData w)
    {
        _lootMapData = null; _loot = null; _lootDirty = false;
        foreach (var m in w.maps)
        {
            if (m.data == null) continue;
            string id = BlobCrypto.DecryptName(m.name, _loadedPrefabCount);
            if (id != "lootcontainerdata") continue;
            XDocument doc;
            try { doc = XDocument.Parse(System.Text.Encoding.UTF8.GetString(m.data)); } catch { continue; }
            var list = new List<LootContainer>();
            foreach (var c in doc.Root?.Element("entities")?.Elements("LootableContainerData") ?? Enumerable.Empty<XElement>())
            {
                var lc = new LootContainer
                {
                    filename = c.Element("filename")?.Value ?? "",
                    respawnRateMin = ParseInt(c.Element("respawnRateMin")?.Value, 1),
                    respawnRateMax = ParseInt(c.Element("respawnRateMax")?.Value, 1),
                    refreshRateMin = ParseInt(c.Element("refreshRateMin")?.Value, 1),
                    refreshRateMax = ParseInt(c.Element("refreshRateMax")?.Value, 1),
                    spawnAmountMin = ParseInt(c.Element("spawnAmountMin")?.Value, 1),
                    spawnAmountMax = ParseInt(c.Element("spawnAmountMax")?.Value, 1),
                };
                foreach (var it in c.Element("items")?.Elements("LootableItemData") ?? Enumerable.Empty<XElement>())
                    lc.items.Add(new LootItem
                    {
                        shortname = it.Element("shortname")?.Value ?? "",
                        minimum = ParseInt(it.Element("minimum")?.Value, 1),
                        maximum = ParseInt(it.Element("maximum")?.Value, 1),
                        blueprint = ParseBool(it.Element("blueprint")?.Value),
                        x = LootItemDetailsFromXml(it),   // LootItemDetails.cs
                    });
                list.Add(lc);
            }
            _loot = list; _lootMapData = m;
            GD.Print($"[loot] loaded {list.Count} container preset(s)");
            RefreshLootPanel();
            return;
        }
        RefreshLootPanel();
    }

    // Build the lootcontainerdata XML from _loot (XmlSerializer field order). Returns UTF8 no-BOM bytes.
    byte[] BuildLootXml()
    {
        var root = new XElement("SerializedLootableContainerData",
            new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"));
        var entities = new XElement("entities");
        foreach (var c in _loot)
        {
            var items = new XElement("items");
            foreach (var it in c.items)
                items.Add(new XElement("LootableItemData",
                    new XElement("shortname", it.shortname),
                    new XElement("minimum", it.minimum.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new XElement("maximum", it.maximum.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new XElement("blueprint", it.blueprint ? "true" : "false"), LootItemDetailsXmlEl(it.x)));   // LootItemDetails.cs: item details
            entities.Add(new XElement("LootableContainerData",
                new XElement("filename", c.filename),
                items,
                new XElement("respawnRateMin", c.respawnRateMin.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new XElement("respawnRateMax", c.respawnRateMax.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new XElement("refreshRateMin", c.refreshRateMin.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new XElement("refreshRateMax", c.refreshRateMax.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new XElement("spawnAmountMin", c.spawnAmountMin.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new XElement("spawnAmountMax", c.spawnAmountMax.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }
        root.Add(entities);
        var doc = new XDocument(new XDeclaration("1.0", null, null), root);
        var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = true, IndentChars = "  ", CloseOutput = false };
        using var ms = new System.IO.MemoryStream();
        using (var xw = System.Xml.XmlWriter.Create(ms, settings)) doc.Save(xw);
        return ms.ToArray();
    }

    // Harness-testable: add a sample loot preset (2 items) and mark dirty. NZNaval has no loot blob → CREATE path.
    void DebugAddLoot()
    {
        _loot ??= new List<LootContainer>();
        var before = _loot.Select(x => x.Clone()).ToList();
        var lc = new LootContainer
        {
            filename = $"testloot_{_loot.Count + 1}",
            respawnRateMin = 900, respawnRateMax = 1800,
            refreshRateMin = 3600, refreshRateMax = 7200,
            spawnAmountMin = 1, spawnAmountMax = 3,
        };
        lc.items.Add(new LootItem { shortname = "wood", minimum = 5, maximum = 20, blueprint = false });
        lc.items.Add(new LootItem { shortname = "stones", minimum = 2, maximum = 10, blueprint = false });
        _loot.Add(lc);
        _lootDirty = true;
        if (_lootPanel != null) { _lootPanel.Visible = true; }
        RefreshLootPanel();
        Push(new EntityOp<LootContainer>("loot add", _loot, before, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); }));
        GD.Print($"[loot] added preset '{lc.filename}' items={lc.items.Count} total={_loot.Count} dirty=True mapData={(_lootMapData == null ? "new" : "existing")}");
    }

    void DebugLootDelete()
    {
        _loot ??= new List<LootContainer>();
        if (_loot.Count == 0) { DebugAddLoot(); DebugAddLoot(); }
        var before = _loot.Select(x => x.Clone()).ToList();
        var c = _loot[_loot.Count - 1]; _loot.RemoveAt(_loot.Count - 1);
        _lootDirty = true;
        RefreshLootPanel();
        Push(new EntityOp<LootContainer>("loot delete", _loot, before, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); }));
        GD.Print($"[loot] deleted preset '{c.filename}' total={_loot.Count} mapData={(_lootMapData == null ? "new" : "existing")}");
    }

    // ---- Loot container/item LIST management (add/remove). Each op is undoable. ----
    void AddLootContainer(string name)
    {
        _loot ??= new List<LootContainer>();
        if (string.IsNullOrWhiteSpace(name)) name = $"custom_loot_{_loot.Count + 1}";
        var before = _loot.Select(x => x.Clone()).ToList();
        var lc = new LootContainer { filename = name, respawnRateMin = 900, respawnRateMax = 1800, refreshRateMin = 3600, refreshRateMax = 7200, spawnAmountMin = 1, spawnAmountMax = 3 };
        _loot.Add(lc);
        _lootDirty = true;
        if (_lootPanel != null) _lootPanel.Visible = true;
        RefreshLootPanel();
        if (_lootEditC != null) _lootEditC.Selected = _loot.Count - 1;
        Push(new EntityOp<LootContainer>("loot add container", _loot, before, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); }));
        GD.Print($"[loot] +container '{name}' total={_loot.Count} mapData={(_lootMapData == null ? "new" : "existing")}");
    }
    void RemoveLootContainer(int ci)
    {
        if (_loot == null || _loot.Count == 0) return;
        if (ci < 0 || ci >= _loot.Count) ci = _loot.Count - 1;
        var before = _loot.Select(x => x.Clone()).ToList();
        var c = _loot[ci]; _loot.RemoveAt(ci);
        _lootDirty = true;
        RefreshLootPanel();
        Push(new EntityOp<LootContainer>("loot remove container", _loot, before, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); }));
        GD.Print($"[loot] -container '{c.filename}' total={_loot.Count}");
    }
    void AddLootItem(int ci)
    {
        if (_loot == null || ci < 0 || ci >= _loot.Count) return;
        var before = _loot.Select(x => x.Clone()).ToList();
        _loot[ci].items.Add(new LootItem { shortname = "rock", minimum = 1, maximum = 1, blueprint = false });
        _lootDirty = true;
        RefreshLootPanel();
        if (_lootEditI != null) _lootEditI.Selected = _loot[ci].items.Count; // OptionButton row = item index + 1 ("(container)" at 0)
        Push(new EntityOp<LootContainer>("loot add item", _loot, before, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); }));
        GD.Print($"[loot] +item in '{_loot[ci].filename}' items={_loot[ci].items.Count}");
    }
    void RemoveLootItem(int ci, int ii)
    {
        if (_loot == null || ci < 0 || ci >= _loot.Count) return;
        var c = _loot[ci];
        if (ii < 0 || ii >= c.items.Count) return;
        var before = _loot.Select(x => x.Clone()).ToList();
        c.items.RemoveAt(ii);
        _lootDirty = true;
        RefreshLootPanel();
        Push(new EntityOp<LootContainer>("loot remove item", _loot, before, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); }));
        GD.Print($"[loot] -item {ii} from '{c.filename}' items={c.items.Count}");
    }

    // Verifier: loot + vending list management (add/remove container + item), then undo all and confirm counts restore.
    void DebugLootVendOps()
    {
        _loot ??= new List<LootContainer>();
        _vending ??= new List<VendContainer>();
        int ln0 = _loot.Count, vn0 = _vending.Count, u0 = _undoTop;
        AddLootContainer("dbg_loot_ops"); int lci = _loot.Count - 1;
        int li0 = _loot[lci].items.Count; AddLootItem(lci); AddLootItem(lci); int li1 = _loot[lci].items.Count;
        RemoveLootItem(lci, _loot[lci].items.Count - 1); int li2 = _loot[lci].items.Count;
        RemoveLootContainer(lci); int ln1 = _loot.Count;
        AddVendContainer("dbg_vend_ops"); int vci = _vending.Count - 1;
        int vi0 = _vending[vci].items.Count; AddVendItem(vci); AddVendItem(vci); int vi1 = _vending[vci].items.Count;
        RemoveVendItem(vci, _vending[vci].items.Count - 1); int vi2 = _vending[vci].items.Count;
        RemoveVendContainer(vci); int vn1 = _vending.Count;
        for (int i = 0; i < 10; i++) Undo();
        int lnU = _loot.Count, vnU = _vending.Count;
        GD.Print($"[lootvendops] loot cont {ln0}->{ln1}(eq={ln0 == ln1}) items {li0}->{li1}->{li2}(exp +2,-1) | vend cont {vn0}->{vn1}(eq={vn0 == vn1}) items {vi0}->{vi1}->{vi2} | after 10x undo loot={lnU}(exp {ln0}) vend={vnU}(exp {vn0}) undoDepth={_undoTop}(exp {u0})");
    }

    void BuildLootPanel()
    {
        if (_uiLayer == null) _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 };
        var vs = GetViewport().GetVisibleRect().Size;
        _lootPanel = new PanelContainer { Name = "Loot", Position = new Vector2(vs.X - 340, vs.Y - 480), CustomMinimumSize = new Vector2(320, 210), Visible = false };
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(320, 210) };
        var v = new VBoxContainer();
        v.AddChild(new Label { Text = "Loot Container Presets" });
        _lootLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Off };
        v.AddChild(_lootLabel);
        // Per-field editor row : container + item/(container) + field + value + Apply.
        v.AddChild(new HSeparator());
        var lrow = new HBoxContainer();
        _lootEditC = new OptionButton { CustomMinimumSize = new Vector2(110, 0) };
        _lootEditI = new OptionButton { CustomMinimumSize = new Vector2(70, 0) };
        _lootEditF = new OptionButton { CustomMinimumSize = new Vector2(120, 0) };
        foreach (var f in LootEditFields) _lootEditF.AddItem(f);
        _lootEditF.Selected = 0;
        _lootEditC.ItemSelected += _ => RebuildLootItemOptions();
        lrow.AddChild(_lootEditC); lrow.AddChild(_lootEditI); lrow.AddChild(_lootEditF);
        v.AddChild(lrow);
        var lrow2 = new HBoxContainer();
        _lootEditVal = new LineEdit { CustomMinimumSize = new Vector2(160, 0), PlaceholderText = "new value" };
        var lapply = new Button { Text = "Apply" };
        lapply.Pressed += () =>
        {
            int ci = (int)_lootEditC.Selected, iSel = (int)_lootEditI.Selected, fi = (int)_lootEditF.Selected;
            if (ci < 0 || iSel < 0 || fi < 0) return;
            EditLootField(ci, iSel - 1, LootEditFields[fi], _lootEditVal.Text); // index 0 = "(container)" → ii=-1
        };
        lrow2.AddChild(_lootEditVal); lrow2.AddChild(lapply);
        v.AddChild(lrow2);
        // Container/item LIST management (add/remove).
        var lrow3 = new HBoxContainer();
        _lootNewName = new LineEdit { CustomMinimumSize = new Vector2(110, 0), PlaceholderText = "new container" };
        var laddc = new Button { Text = "+ Cont" }; laddc.TooltipText = "Add a new loot container preset (name from field, blank = auto)";
        laddc.Pressed += () => { AddLootContainer(_lootNewName?.Text ?? ""); if (_lootNewName != null) _lootNewName.Text = ""; };
        var ldelc = new Button { Text = "- Cont" }; ldelc.TooltipText = "Remove the selected container preset";
        ldelc.Pressed += () => RemoveLootContainer((int)_lootEditC.Selected);
        var laddi = new Button { Text = "+ Item" }; laddi.TooltipText = "Add an item row to the selected container";
        laddi.Pressed += () => AddLootItem((int)_lootEditC.Selected);
        var ldeli = new Button { Text = "- Item" }; ldeli.TooltipText = "Remove the selected item row";
        ldeli.Pressed += () => RemoveLootItem((int)_lootEditC.Selected, (int)_lootEditI.Selected - 1);
        lrow3.AddChild(_lootNewName); lrow3.AddChild(laddc); lrow3.AddChild(ldelc); lrow3.AddChild(laddi); lrow3.AddChild(ldeli);
        v.AddChild(lrow3);
        scroll.AddChild(v);
        _lootPanel.AddChild(scroll);
        _lootWin = MakeFloating(_lootPanel, "Loot", 320, 480);
        RefreshLootPanel();
    }

    void RefreshLootPanel()
    {
        if (_lootLabel == null) return;
        if (_loot == null || _loot.Count == 0) { _lootLabel.Text = "(no lootcontainerdata on this map)"; _lootEditC?.Clear(); _lootEditI?.Clear(); return; }
        var sb = new System.Text.StringBuilder();
        foreach (var c in _loot)
        {
            sb.AppendLine($"[{c.filename}] {c.items.Count} item(s) respawn {c.respawnRateMin}-{c.respawnRateMax}s");
            foreach (var it in c.items)
                sb.AppendLine($"  {it.minimum}-{it.maximum}x {it.shortname}{(it.blueprint ? " (bp)" : "")}");
        }
        _lootLabel.Text = sb.ToString().TrimEnd();
        if (_lootEditC != null)
        {
            int sel = (int)_lootEditC.Selected;
            _lootEditC.Clear();
            if (_loot != null) foreach (var c in _loot) _lootEditC.AddItem(c.filename);
            _lootEditC.Selected = sel >= 0 && sel < _lootEditC.ItemCount ? sel : (_lootEditC.ItemCount > 0 ? 0 : -1);
            RebuildLootItemOptions();
        }
    }

    static readonly string[] LootEditFields = { "filename", "respawnRateMin", "respawnRateMax", "refreshRateMin", "refreshRateMax", "spawnAmountMin", "spawnAmountMax", "shortname", "minimum", "maximum", "blueprint" };

    void RebuildLootItemOptions()
    {
        if (_lootEditI == null) return;
        _lootEditI.Clear();
        _lootEditI.AddItem("(container)"); // index 0 → ii = -1
        int ci = _lootEditC != null ? (int)_lootEditC.Selected : -1;
        if (_loot != null && ci >= 0 && ci < _loot.Count)
            for (int i = 0; i < _loot[ci].items.Count; i++) _lootEditI.AddItem(i.ToString());
        _lootEditI.Selected = 0;
    }

    // Per-field loot edit. ii=-1 edits container fields.
    // Returns true when applied; a failed numeric parse changes nothing and pushes no undo.
    bool EditLootField(int ci, int ii, string field, string val)
    {
        if (_loot == null || ci < 0 || ci >= _loot.Count) return false;
        var c = _loot[ci];
        var before = _loot.Select(x => x.Clone()).ToList();
        string oldV;
        if (ii >= 0)
        {
            if (ii >= c.items.Count) return false;
            var it = c.items[ii];
            switch (field)
            {
                case "shortname": oldV = it.shortname; it.shortname = val; break;
                case "minimum": if (!int.TryParse(val, out var mn)) return false; oldV = it.minimum.ToString(); it.minimum = mn; break;
                case "maximum": if (!int.TryParse(val, out var mx)) return false; oldV = it.maximum.ToString(); it.maximum = mx; break;
                case "blueprint": oldV = it.blueprint.ToString(); it.blueprint = ParseBool(val); break;
                default: return false;
            }
        }
        else
        {
            switch (field)
            {
                case "filename": oldV = c.filename; c.filename = val; break;
                case "respawnRateMin": if (!int.TryParse(val, out var r1)) return false; oldV = c.respawnRateMin.ToString(); c.respawnRateMin = r1; break;
                case "respawnRateMax": if (!int.TryParse(val, out var r2)) return false; oldV = c.respawnRateMax.ToString(); c.respawnRateMax = r2; break;
                case "refreshRateMin": if (!int.TryParse(val, out var f1)) return false; oldV = c.refreshRateMin.ToString(); c.refreshRateMin = f1; break;
                case "refreshRateMax": if (!int.TryParse(val, out var f2)) return false; oldV = c.refreshRateMax.ToString(); c.refreshRateMax = f2; break;
                case "spawnAmountMin": if (!int.TryParse(val, out var s1)) return false; oldV = c.spawnAmountMin.ToString(); c.spawnAmountMin = s1; break;
                case "spawnAmountMax": if (!int.TryParse(val, out var s2)) return false; oldV = c.spawnAmountMax.ToString(); c.spawnAmountMax = s2; break;
                default: return false;
            }
        }
        _lootDirty = true;
        RefreshLootPanel();
        Push(new EntityOp<LootContainer>("loot edit", _loot, before, _loot.Select(x => x.Clone()).ToList(), () => { _lootDirty = true; RefreshLootPanel(); }));
        GD.Print($"[loot] '{c.filename}' {(ii >= 0 ? "item" + ii : "container")} {field}: {oldV} -> {val}");
        return true;
    }

    void DebugLootFieldEdit()
    {
        if (_loot == null || _loot.Count == 0) DebugAddLoot();
        if (_loot == null || _loot.Count == 0) { GD.Print("[loot] no containers to edit"); return; }
        EditLootField(0, -1, "respawnRateMin", "1234");
        if (_loot[0].items.Count > 0) EditLootField(0, 0, "maximum", "42");
    }

    static int ParseInt(string s) => int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
    static int ParseInt(string s, int def) => int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def;
    static bool ParseBool(string s) => s == "true" || s == "True" || s == "1";

    // ---- NPC entity-blob editor (read-modify-CREATE of the "npcspawnpoints" XML blob) ----
    // Schema (XmlSerializer of ProtoBuf.SerializedNPCData): <SerializedNPCData><npcSpawners>
    //   <SerializedNPCSpawner><npcType/><respawnMin/><respawnMax/><position><x/><y/><z/></position><category/>
    //   </SerializedNPCSpawner></npcSpawners></SerializedNPCData>. npcType = NPC type enum (0..6).
    //   Rust Build's own elements after <category> (XmlSerializer readers skip them; written only when set): rbHealth (the
    //   NPC's health), rbDamageScale (× the damage it deals), rbAimCone (aim cone scale, lower = more accurate), rbCorpseLoot
    //   (a map loot profile its corpse is filled from). They reach the server as the NPCSpawner record's Health / DamageScale /
    //   AimConeScale / CorpseLoot (ExtensionData.cs; the plugin reads them here). 0 / empty = the game's own.
    sealed class NpcSpawner
    {
        public int npcType; public int respawnMin; public int respawnMax; public float ux, uy, uz; public string category = "";
        public float health, damageScale, aimCone; public string corpseLoot = "";
        public bool HasCombat => health > 0f || (damageScale > 0f && damageScale != 1f) || aimCone > 0f || !string.IsNullOrEmpty(corpseLoot);
        public bool Same(NpcSpawner o) => o != null && npcType == o.npcType && respawnMin == o.respawnMin && respawnMax == o.respawnMax && health == o.health && damageScale == o.damageScale && aimCone == o.aimCone && (corpseLoot ?? "") == (o.corpseLoot ?? "");
        public NpcSpawner Clone() => (NpcSpawner)MemberwiseClone();
    }

    void LoadNpcData(WorldData w)
    {
        _npcMapData = null; _npc.Clear(); _npcDirty = false;
        foreach (var m in w.maps)
        {
            if (m.data == null) continue;
            string id = BlobCrypto.DecryptName(m.name, _loadedPrefabCount);
            if (id != "npcspawnpoints") continue;
            XDocument doc;
            try { doc = XDocument.Parse(System.Text.Encoding.UTF8.GetString(m.data)); } catch { continue; }
            foreach (var s in doc.Root?.Element("npcSpawners")?.Elements("SerializedNPCSpawner") ?? Enumerable.Empty<XElement>())
            {
                var pos = s.Element("position");
                _npc.Add(new NpcSpawner
                {
                    npcType = ParseInt(s.Element("npcType")?.Value),
                    respawnMin = ParseInt(s.Element("respawnMin")?.Value),
                    respawnMax = ParseInt(s.Element("respawnMax")?.Value),
                    ux = ParseF(pos?.Element("x")?.Value), uy = ParseF(pos?.Element("y")?.Value), uz = ParseF(pos?.Element("z")?.Value),
                    category = s.Element("category")?.Value ?? "",
                    health = System.Math.Max(0f, ParseF(s.Element("rbHealth")?.Value)), damageScale = System.Math.Max(0f, ParseF(s.Element("rbDamageScale")?.Value)),
                    aimCone = System.Math.Max(0f, ParseF(s.Element("rbAimCone")?.Value)), corpseLoot = s.Element("rbCorpseLoot")?.Value?.Trim() ?? "",
                });
            }
            _npcMapData = m;
            GD.Print($"[npc] loaded {_npc.Count} spawner(s)");
            break;
        }
        RebuildNpcMarkers();
        RefreshNpcPanel();
    }

    byte[] BuildNpcXml()
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var root = new XElement("SerializedNPCData",
            new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"));
        var spawners = new XElement("npcSpawners");
        foreach (var s in _npc)
        {
            var x = new XElement("SerializedNPCSpawner",
                new XElement("npcType", s.npcType.ToString(ci)),
                new XElement("respawnMin", s.respawnMin.ToString(ci)),
                new XElement("respawnMax", s.respawnMax.ToString(ci)),
                new XElement("position",
                    new XElement("x", s.ux.ToString(ci)),
                    new XElement("y", s.uy.ToString(ci)),
                    new XElement("z", s.uz.ToString(ci))),
                new XElement("category", s.category ?? ""));
            // NPC settings (written only when set, so a map without them saves as before)
            if (s.health > 0f) x.Add(new XElement("rbHealth", s.health.ToString(ci)));
            if (s.damageScale > 0f && s.damageScale != 1f) x.Add(new XElement("rbDamageScale", s.damageScale.ToString(ci)));
            if (s.aimCone > 0f) x.Add(new XElement("rbAimCone", s.aimCone.ToString(ci)));
            if (!string.IsNullOrEmpty(s.corpseLoot)) x.Add(new XElement("rbCorpseLoot", s.corpseLoot));
            spawners.Add(x);
        }
        root.Add(spawners);
        var doc = new XDocument(new XDeclaration("1.0", null, null), root);
        var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = true, IndentChars = "  ", CloseOutput = false };
        using var ms = new System.IO.MemoryStream();
        using (var xw = System.Xml.XmlWriter.Create(ms, settings)) doc.Save(xw);
        return ms.ToArray();
    }

    void EnsureNpcMarkerRoot() { if (_npcMarkerRoot == null) { _npcMarkerRoot = new Node3D { Name = "NpcMarkers" }; world.AddChild(_npcMarkerRoot); } }
    void AddNpcMarker(Vector3 gpos) => EntSyncNpc();   // spawners are selectable proxies (EntityProxies.cs)
    void RebuildNpcMarkers() => EntSyncNpc();

    void PlaceNpc(Vector3 hit)
    {
        var before = _npc.Select(x => x.Clone()).ToList();
        _npc.Add(new NpcSpawner { npcType = _npcType, respawnMin = _npcRespawnMin, respawnMax = _npcRespawnMax, ux = hit.X, uy = hit.Y, uz = -hit.Z, category = "Decor" });
        _npcDirty = true;
        AddNpcMarker(hit);
        RefreshNpcPanel();
        Push(new EntityOp<NpcSpawner>("npc place", _npc, before, _npc.Select(x => x.Clone()).ToList(), () => { _npcDirty = true; RebuildNpcMarkers(); RefreshNpcPanel(); }));
        GD.Print($"[npc] placed {NpcTypeNames[_npcType]} at Unity ({hit.X:F1},{hit.Y:F1},{-hit.Z:F1}) total={_npc.Count}");
    }
    void PlaceNpcAtScreen(Vector2 mouse)
    {
        if (_cam == null) return;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[npc] no terrain under cursor"); return; }
        PlaceNpc(hit);
    }

    void DebugNpcPlace()
    {
        PlaceNpcAtWorld(-1000, -1000); PlaceNpcAtWorld(-950, -1000);
        GD.Print($"[npc] DEBUG placed 2 type={NpcTypeNames[_npcType]} total={_npc.Count} dirty={_npcDirty} mapData={(_npcMapData == null ? "new" : "existing")}");
    }
    void PlaceNpcAtWorld(float x, float z) { float y = SampleTerrain(x, z); PlaceNpc(new Vector3(x, y, z)); }

    void DeleteNpc(int i)
    {
        if (i < 0 || i >= _npc.Count) return;
        var before = _npc.Select(x => x.Clone()).ToList();
        var e = _npc[i]; _npc.RemoveAt(i);
        _npcDirty = true;
        RebuildNpcMarkers(); RefreshNpcPanel();
        Push(new EntityOp<NpcSpawner>("npc delete", _npc, before, _npc.Select(x => x.Clone()).ToList(), () => { _npcDirty = true; RebuildNpcMarkers(); RefreshNpcPanel(); }));
        GD.Print($"[npc] deleted #{i} {NpcTypeNames[Mathf.Clamp(e.npcType, 0, 6)]} at ({e.ux:F0},{e.uy:F0},{e.uz:F0}) total={_npc.Count}");
    }
    void DebugNpcDelete()
    {
        if (_npc.Count == 0) { PlaceNpcAtWorld(-1000, -1000); PlaceNpcAtWorld(-950, -1000); }
        DeleteNpc(_npc.Count - 1);
        GD.Print($"[npc] DEBUG place2+delete1 -> total={_npc.Count} dirty={_npcDirty} mapData={(_npcMapData == null ? "new" : "existing")}");
    }

    void BuildNpcPanel()
    {
        if (_uiLayer == null) _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 };
        var vs = GetViewport().GetVisibleRect().Size;
        _npcPanel = new PanelContainer { Name = "Npc", Position = new Vector2(vs.X - 340, vs.Y - 470), CustomMinimumSize = new Vector2(320, 240), Visible = false };
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(320, 240) };
        var v = new VBoxContainer();
        v.AddChild(new Label { Text = "NPC Spawners [Z mode]" });
        _npcLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Off };
        v.AddChild(_npcLabel);
        v.AddChild(new HSeparator());
        var nrow = new HBoxContainer();
        _npcEditI = new OptionButton { CustomMinimumSize = new Vector2(90, 0) };
        _npcEditF = new OptionButton { CustomMinimumSize = new Vector2(100, 0) };
        foreach (var f in NpcEditFields) _npcEditF.AddItem(f);
        _npcEditVal = new LineEdit { CustomMinimumSize = new Vector2(80, 0), PlaceholderText = "value" };
        var napply = new Button { Text = "Apply" };
        napply.Pressed += () => { if (_npcEditI.Selected >= 0) EditNpcField((int)_npcEditI.Selected, NpcEditFields[(int)_npcEditF.Selected], _npcEditVal.Text); };
        nrow.AddChild(_npcEditI); nrow.AddChild(_npcEditF); nrow.AddChild(_npcEditVal); nrow.AddChild(napply);
        v.AddChild(nrow);
        scroll.AddChild(v);
        _npcPanel.AddChild(scroll);
        _npcWin = MakeFloating(_npcPanel, "NPC Spawner", 320, 470);
        RefreshNpcPanel();
    }
    void RefreshNpcPanel()
    {
        if (_npcLabel == null) return;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"current type: {NpcTypeNames[_npcType]}  (Z place mode, - cycle type)");
        if (_npc.Count == 0) sb.AppendLine("(no spawners placed)");
        else foreach (var s in _npc) sb.AppendLine($"  {NpcTypeNames[Mathf.Clamp(s.npcType, 0, 6)]} ({s.ux:F0},{s.uy:F0},{s.uz:F0}) respawn {s.respawnMin}-{s.respawnMax}");
        _npcLabel.Text = sb.ToString().TrimEnd();
        if (_npcEditI != null)
        {
            int sel = (int)_npcEditI.Selected;
            _npcEditI.Clear();
            for (int n = 0; n < _npc.Count; n++) _npcEditI.AddItem($"#{n} {NpcTypeNames[Mathf.Clamp(_npc[n].npcType, 0, NpcTypeNames.Length - 1)]}");
            _npcEditI.Selected = sel >= 0 && sel < _npc.Count ? sel : (_npc.Count > 0 ? 0 : -1);
        }
    }

    // Click a placed marker -> select that entity in the edit dropdown (plain click; Alt+click still deletes).
    void SelectNpcMarker(int ix)
    {
        if (ix < 0 || ix >= _npc.Count) return;
        if (_npcPanel != null) _npcPanel.Visible = true;
        if (_npcEditI != null) _npcEditI.Selected = ix;
        var s = _npc[ix];
        HighlightMarker(_npcMarkerRoot, ix, new Color(1, 0.2f, 0.2f));
        GD.Print($"[npc] selected #{ix} {NpcTypeNames[Mathf.Clamp(s.npcType, 0, NpcTypeNames.Length - 1)]} at ({s.ux:F0},{s.uy:F0},{s.uz:F0}) respawn {s.respawnMin}-{s.respawnMax} (edit fields + Apply)");
    }
    void SelectVehicleMarker(int ix)
    {
        if (ix < 0 || ix >= _vehicle.Count) return;
        if (_vehiclePanel != null) _vehiclePanel.Visible = true;
        if (_vehEditI != null) _vehEditI.Selected = ix;
        var v = _vehicle[ix];
        HighlightMarker(_vehicleMarkerRoot, ix, new Color(0.2f, 0.5f, 1));
        GD.Print($"[vehicle] selected #{ix} id={v.id} at ({v.ux:F0},{v.uy:F0},{v.uz:F0}) yaw={v.rotY:F0} (edit fields + Apply)");
    }
    // Tint the picked marker's mesh bright green (per-instance override); reset the others to their base emissive color.
    void HighlightMarker(Node3D root, int ix, Color baseColor)
    {
        if (root == null) return;
        var kids = root.GetChildren();
        for (int i = 0; i < kids.Count; i++)
        {
            if (kids[i] is not MeshInstance3D mi) continue;
            Color c = i == ix ? new Color(0.2f, 1f, 0.4f) : baseColor;
            mi.MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = c, EmissionEnabled = true, Emission = c };
        }
    }

    // Per-field NPC editing (round 44): same clone-before + EntityOp pattern as vending/loot.
    static readonly string[] NpcEditFields = { "npcType", "respawnMin", "respawnMax", "category", "x", "y", "z" };
    bool EditNpcField(int i, string field, string val)
    {
        if (i < 0 || i >= _npc.Count) return false;
        var before = _npc.Select(x => x.Clone()).ToList();
        var s = _npc[i];
        string old;
        switch (field)
        {
            case "npcType": { if (!int.TryParse(val, out var t) || t < 0 || t >= NpcTypeNames.Length) return false; old = s.npcType.ToString(); s.npcType = t; break; }
            case "respawnMin": { if (!int.TryParse(val, out var a)) return false; old = s.respawnMin.ToString(); s.respawnMin = a; break; }
            case "respawnMax": { if (!int.TryParse(val, out var b)) return false; old = s.respawnMax.ToString(); s.respawnMax = b; break; }
            case "category": old = s.category; s.category = val; break;
            case "x": { if (!float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) return false; old = s.ux.ToString(); s.ux = f; break; }
            case "y": { if (!float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) return false; old = s.uy.ToString(); s.uy = f; break; }
            case "z": { if (!float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) return false; old = s.uz.ToString(); s.uz = f; break; }
            default: return false;
        }
        _npcDirty = true;
        RebuildNpcMarkers(); RefreshNpcPanel();
        Push(new EntityOp<NpcSpawner>("npc edit", _npc, before, _npc.Select(x => x.Clone()).ToList(), () => { _npcDirty = true; RebuildNpcMarkers(); RefreshNpcPanel(); }));
        GD.Print($"[npc] #{i} {field}: {old} -> {val}");
        return true;
    }
    void DebugNpcFieldEdit()
    {
        if (_npc.Count == 0) DebugNpcPlace();
        EditNpcField(0, "respawnMin", "4321");
        EditNpcField(0, "npcType", "4");
    }
    // Harness-testable marker-click selection: place 2 spawners, aim the camera straight down over npc[0],
    // then pick at screen center (exercises the real PickMarker + SelectNpcMarker path, no modifier needed).
    void DebugNpcSelect()
    {
        if (_npc.Count == 0) DebugNpcPlace();
        _npcMode = true; if (_npcPanel != null) _npcPanel.Visible = true;
        var s = _npc[0];
        var gpos = new Vector3(s.ux, s.uy, -s.uz);   // marker world pos = (ux, uy, -uz)
        _yaw = 0f; _pitch = -1.5707f; _moveSpeed = 40f;
        _cam.GlobalPosition = gpos + Vector3.Up * 120f;
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0);   // set now so ProjectRay uses it (else _Process updates next frame)
        var vs = GetViewport().GetVisibleRect().Size;
        int ix = PickMarker(_npcMarkerRoot, vs * 0.5f);
        GD.Print($"[npc] DEBUG select: cam over npc0 godot({gpos.X:F0},{gpos.Z:F0}) pick(center)=#{ix} of {_npc.Count}");
        if (ix >= 0) SelectNpcMarker(ix);
    }


    // ---- Vehicle entity-blob editor (vehiclespawnpoints) ----
    sealed class VehicleSpawn { public uint id; public string category = "Decor"; public float ux, uy, uz; public float rotX, rotY, rotZ; public VehicleSpawn Clone() => (VehicleSpawn)MemberwiseClone(); }

    void LoadVehicleData(WorldData w)
    {
        _vehicleMapData = null; _vehicle.Clear(); _vehicleDirty = false;
        foreach (var m in w.maps)
        {
            if (m.data == null) continue;
            string id = BlobCrypto.DecryptName(m.name, _loadedPrefabCount);
            if (id != "vehiclespawnpoints") continue;
            XDocument doc;
            try { doc = XDocument.Parse(System.Text.Encoding.UTF8.GetString(m.data)); } catch { continue; }
            foreach (var p in doc.Root?.Element("vehicles")?.Elements("PrefabData") ?? Enumerable.Empty<XElement>())
            {
                var pos = p.Element("position"); var rot = p.Element("rotation");
                _vehicle.Add(new VehicleSpawn
                {
                    id = ParseUint(p.Element("id")?.Value),
                    category = p.Element("category")?.Value ?? "Vehicle",
                    ux = ParseF(pos?.Element("x")?.Value), uy = ParseF(pos?.Element("y")?.Value), uz = ParseF(pos?.Element("z")?.Value),
                    rotX = ParseF(rot?.Element("x")?.Value), rotY = ParseF(rot?.Element("y")?.Value), rotZ = ParseF(rot?.Element("z")?.Value),
                });
            }
            _vehicleMapData = m;
            GD.Print($"[vehicle] loaded {_vehicle.Count} vehicle(s)");
            break;
        }
        RebuildVehicleMarkers();
        RefreshVehiclePanel();
    }

    static uint ParseUint(string s) { uint.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var r); return r; }

    byte[] BuildVehicleXml()
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var root = new XElement("SerializedVehicleData",
            new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"));
        var vehicles = new XElement("vehicles");
        foreach (var v in _vehicle)
            vehicles.Add(new XElement("PrefabData",
                new XElement("category", v.category ?? "Vehicle"),
                new XElement("id", v.id.ToString(ci)),
                new XElement("position",
                    new XElement("x", v.ux.ToString(ci)),
                    new XElement("y", v.uy.ToString(ci)),
                    new XElement("z", v.uz.ToString(ci))),
                new XElement("rotation",
                    new XElement("x", v.rotX.ToString(ci)),
                    new XElement("y", v.rotY.ToString(ci)),
                    new XElement("z", v.rotZ.ToString(ci))),
                new XElement("scale",
                    new XElement("x", "1"),
                    new XElement("y", "1"),
                    new XElement("z", "1"))));
        root.Add(vehicles);
        var doc = new XDocument(new XDeclaration("1.0", null, null), root);
        var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = true, IndentChars = "  ", CloseOutput = false };
        using var ms = new System.IO.MemoryStream();
        using (var xw = System.Xml.XmlWriter.Create(ms, settings)) doc.Save(xw);
        return ms.ToArray();
    }

    void EnsureVehicleMarkerRoot() { if (_vehicleMarkerRoot == null) { _vehicleMarkerRoot = new Node3D { Name = "VehicleMarkers" }; world.AddChild(_vehicleMarkerRoot); } }
    void AddVehicleMarker(Vector3 gpos) => EntSyncVehicles();   // vehicles are their real prefab models (EntityProxies.cs)
    void RebuildVehicleMarkers() => EntSyncVehicles();

    void PlaceVehicle(Vector3 hit, float rotY = 0f)
    {
        var before = _vehicle.Select(x => x.Clone()).ToList();
        _vehicle.Add(new VehicleSpawn { id = VehicleTypeIds[_vehicleType], category = "Decor", ux = hit.X, uy = hit.Y, uz = -hit.Z, rotY = rotY });
        _vehicleDirty = true;
        AddVehicleMarker(hit);
        RefreshVehiclePanel();
        Push(new EntityOp<VehicleSpawn>("vehicle place", _vehicle, before, _vehicle.Select(x => x.Clone()).ToList(), () => { _vehicleDirty = true; RebuildVehicleMarkers(); RefreshVehiclePanel(); }));
        GD.Print($"[vehicle] placed {VehicleTypeNames[_vehicleType]} (id={VehicleTypeIds[_vehicleType]}) at Unity ({hit.X:F1},{hit.Y:F1},{-hit.Z:F1}) yaw={rotY:F0} total={_vehicle.Count}");
    }
    void PlaceVehicleAtScreen(Vector2 mouse)
    {
        if (_cam == null) return;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[vehicle] no terrain under cursor"); return; }
        PlaceVehicle(hit);
    }
    void PlaceVehicleAtWorld(float x, float z, float rotY = 0f) { float y = SampleTerrain(x, z); PlaceVehicle(new Vector3(x, y, z), rotY); }

    void DeleteVehicle(int i)
    {
        if (i < 0 || i >= _vehicle.Count) return;
        var before = _vehicle.Select(x => x.Clone()).ToList();
        var v = _vehicle[i]; _vehicle.RemoveAt(i);
        _vehicleDirty = true;
        RebuildVehicleMarkers(); RefreshVehiclePanel();
        Push(new EntityOp<VehicleSpawn>("vehicle delete", _vehicle, before, _vehicle.Select(x => x.Clone()).ToList(), () => { _vehicleDirty = true; RebuildVehicleMarkers(); RefreshVehiclePanel(); }));
        GD.Print($"[vehicle] deleted #{i} id={v.id} at ({v.ux:F0},{v.uy:F0},{v.uz:F0}) total={_vehicle.Count}");
    }
    void DebugVehicleDelete()
    {
        if (_vehicle.Count == 0) { PlaceVehicleAtWorld(-1000, -1000, 0f); PlaceVehicleAtWorld(-950, -1000, 90f); }
        DeleteVehicle(_vehicle.Count - 1);
        GD.Print($"[vehicle] DEBUG place2+delete1 -> total={_vehicle.Count} dirty={_vehicleDirty} mapData={(_vehicleMapData == null ? "new" : "existing")}");
    }

    void DebugVehiclePlace()
    {
        PlaceVehicleAtWorld(-1000, -1000, 0f); PlaceVehicleAtWorld(-950, -1000, 90f);
        GD.Print($"[vehicle] DEBUG placed 2 type={VehicleTypeNames[_vehicleType]} total={_vehicle.Count} dirty={_vehicleDirty} mapData={(_vehicleMapData == null ? "new" : "existing")}");
    }

    void BuildVehiclePanel()
    {
        if (_uiLayer == null) _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 };
        var vs = GetViewport().GetVisibleRect().Size;
        _vehiclePanel = new PanelContainer { Name = "Vehicle", Position = new Vector2(vs.X - 340, vs.Y - 226), CustomMinimumSize = new Vector2(320, 206), Visible = false };
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(320, 206) };
        var v = new VBoxContainer();
        v.AddChild(new Label { Text = "Vehicle Spawns [Q mode]" });
        _vehicleLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Off };
        v.AddChild(_vehicleLabel);
        v.AddChild(new HSeparator());
        var wrow = new HBoxContainer();
        _vehEditI = new OptionButton { CustomMinimumSize = new Vector2(90, 0) };
        _vehEditF = new OptionButton { CustomMinimumSize = new Vector2(90, 0) };
        foreach (var f in VehEditFields) _vehEditF.AddItem(f);
        _vehEditVal = new LineEdit { CustomMinimumSize = new Vector2(80, 0), PlaceholderText = "value" };
        var wapply = new Button { Text = "Apply" };
        wapply.Pressed += () => { if (_vehEditI.Selected >= 0) EditVehicleField((int)_vehEditI.Selected, VehEditFields[(int)_vehEditF.Selected], _vehEditVal.Text); };
        wrow.AddChild(_vehEditI); wrow.AddChild(_vehEditF); wrow.AddChild(_vehEditVal); wrow.AddChild(wapply);
        v.AddChild(wrow);
        scroll.AddChild(v);
        _vehiclePanel.AddChild(scroll);
        _vehicleWin = MakeFloating(_vehiclePanel, "Vehicle Spawn", 320, 226);
        RefreshVehiclePanel();
    }
    void RefreshVehiclePanel()
    {
        if (_vehicleLabel == null) return;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"current: {VehicleTypeNames[_vehicleType]}  (Q place mode, - cycle type)");
        if (_vehicle.Count == 0) sb.AppendLine("(no vehicles placed)");
        else foreach (var v in _vehicle)
            { string nm = VehicleTypeNames.Length > 0 ? Array.FindIndex(VehicleTypeIds, x => x == v.id) is int ix && ix >= 0 ? VehicleTypeNames[ix] : "?" : "?"; sb.AppendLine($"  {nm} id={v.id} ({v.ux:F0},{v.uy:F0},{v.uz:F0}) yaw={v.rotY:F0}"); }
        _vehicleLabel.Text = sb.ToString().TrimEnd();
        if (_vehEditI != null)
        {
            int sel = (int)_vehEditI.Selected;
            _vehEditI.Clear();
            for (int n = 0; n < _vehicle.Count; n++) _vehEditI.AddItem($"#{n} id={_vehicle[n].id}");
            _vehEditI.Selected = sel >= 0 && sel < _vehicle.Count ? sel : (_vehicle.Count > 0 ? 0 : -1);
        }
    }

    // Per-field vehicle editing (round 44). "type" maps to VehicleTypeIds; "id" is the raw uint.
    static readonly string[] VehEditFields = { "type", "id", "category", "x", "y", "z", "rotY" };
    bool EditVehicleField(int i, string field, string val)
    {
        if (i < 0 || i >= _vehicle.Count) return false;
        var before = _vehicle.Select(x => x.Clone()).ToList();
        var v = _vehicle[i];
        string old;
        switch (field)
        {
            case "type": { if (!int.TryParse(val, out var t) || t < 0 || t >= VehicleTypeIds.Length) return false; old = v.id.ToString(); v.id = VehicleTypeIds[t]; break; }
            case "id": { if (!uint.TryParse(val, out var id)) return false; old = v.id.ToString(); v.id = id; break; }
            case "category": old = v.category; v.category = val; break;
            case "x": { if (!float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) return false; old = v.ux.ToString(); v.ux = f; break; }
            case "y": { if (!float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) return false; old = v.uy.ToString(); v.uy = f; break; }
            case "z": { if (!float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) return false; old = v.uz.ToString(); v.uz = f; break; }
            case "rotY": { if (!float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) return false; old = v.rotY.ToString(); v.rotY = f; break; }
            default: return false;
        }
        _vehicleDirty = true;
        RebuildVehicleMarkers(); RefreshVehiclePanel();
        Push(new EntityOp<VehicleSpawn>("vehicle edit", _vehicle, before, _vehicle.Select(x => x.Clone()).ToList(), () => { _vehicleDirty = true; RebuildVehicleMarkers(); RefreshVehiclePanel(); }));
        GD.Print($"[vehicle] #{i} {field}: {old} -> {val}");
        return true;
    }

    // ---- IO entity editor (ioentitydata) ----
    // An IO entity is a PLACED prefab that carries an IOEntity component. Its typed input/output slots
    // (niceName, IOType, handlePosition) are read from the bundle. SerializedIOEntity.inputs/outputs are
    // indexed by slot (null = unconnected) and each entry's connectedTo is the OTHER entity's slot index —
    // exactly how map files store them (SerializedIOEntity(IOEntity)) and reads them (RegisterOutput by slot).
    // Records are matched to prefabs by fullPath + exact position, so they follow the prefab when it moves.
    static readonly string[] IOTypeNames = { "Electric", "Fluidic", "Kinetic", "Generic", "Industrial" };
    static readonly Color[] IOTypeColors = { new Color(0.95f, 0.78f, 0.15f), new Color(0.2f, 0.55f, 1f), new Color(0.85f, 0.45f, 0.15f), new Color(0.75f, 0.75f, 0.75f), new Color(0.55f, 0.85f, 0.55f) };
    static Color IOTypeColor(int t) => t >= 0 && t < IOTypeColors.Length ? IOTypeColors[t] : IOTypeColors[3];
    static string IOTypeName(int t) => t >= 0 && t < IOTypeNames.Length ? IOTypeNames[t] : $"type{t}";
    sealed class IOSlotDef { public string Name; public int Type; public Vector3 Handle; }   // Handle: Godot space, local to the prefab root
    sealed class IODef { public readonly List<IOSlotDef> Inputs = new(), Outputs = new(); public string Class = ""; public System.Collections.IDictionary Fields; }
    readonly Dictionary<string, IODef> _ioDefs = new(StringComparer.OrdinalIgnoreCase);
    int _wireSlot = -1;                 // output slot of _wireSource while a wire is pending
    int _wireTarget = -1;               // target record while the input-slot popup is open
    PopupMenu _ioSlotMenu;
    Node3D _ioHandleRoot;
    VBoxContainer _ioSlotBox;
    readonly List<int> _ioMarkerRec = new();   // _ioMarkers[i] -> _io index (orphan records only)
    int IOSelected => _ioEditI != null && _ioEditI.Selected >= 0 && _ioEditI.Selected < _io.Count ? (int)_ioEditI.Selected : -1;

    IODef GetIODef(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return null;
        if (_ioDefs.TryGetValue(path, out var d)) return d;
        d = null;
        try
        {
            var go = ResolveDataGo(path);
            if (go != null) { int budget = 400; d = FindIODef(go, GTransform.Identity, ref budget, new HashSet<long>()); }
        }
        catch (Exception ex) { GD.Print($"[io] slot read failed {path}: {ex.Message}"); }
        d ??= IOFallbackDef(path);   // DoorControllerCheck.cs: wheel switch
        _ioDefs[path] = d;
        return d;
    }

    IODef FindIODef(GameObject go, GTransform local, ref int budget, HashSet<long> visited)
    {
        if (go == null || budget-- <= 0) return null;
        go.EnsureLinks();
        var ut = go.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return null;
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb) continue;
            System.Collections.IDictionary t;
            try { t = mb.ToType() as System.Collections.IDictionary; } catch { continue; }
            if (t == null || !t.Contains("inputs") || !t.Contains("outputs")) continue;
            if (t["inputs"] is not System.Collections.IList ins || t["outputs"] is not System.Collections.IList outs) continue;
            var def = new IODef { Class = mb.m_Script.TryGet(out var ms) ? ms.m_ClassName ?? "" : "", Fields = t };
            ReadIOSlots(ins, def.Inputs, local);
            ReadIOSlots(outs, def.Outputs, local);
            return def;
        }
        if (visited.Count > 0 && go.m_Components.Any(c => c.TryGet(out var cc) && cc is MonoBehaviour)) return null;   // entity components live on the root
        foreach (var cr in ut.m_Children)
            if (cr.TryGet(out Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo))
            {
                var r = FindIODef(cgo, local * LocalTransform(ct), ref budget, visited);
                if (r != null) return r;
            }
        return null;
    }

    static void ReadIOSlots(System.Collections.IList src, List<IOSlotDef> dst, GTransform local)
    {
        foreach (var o in src)
        {
            if (o is not System.Collections.IDictionary s) { dst.Add(new IOSlotDef { Name = "Slot", Handle = local.Origin }); continue; }
            var hp = GetVec3(s, "handlePosition", Vector3.Zero);
            string name = s.Contains("niceName") ? s["niceName"] as string : null;
            int type = 0;
            try { if (s.Contains("type")) type = Convert.ToInt32(s["type"]); } catch { }
            dst.Add(new IOSlotDef { Name = string.IsNullOrEmpty(name) ? "Slot" : name, Type = type, Handle = local * new Vector3(hp.X, hp.Y, -hp.Z) });
        }
    }

    string InstPath(Inst ins) => ins == null ? null : (ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id));

    // Unity-space position exactly as SaveTo writes it (unmodified map prefabs keep their original floats).
    static Vector3 InstUnityPos(Inst ins)
    {
        if (!ins.Modified && ins.Orig?.position != null) return new Vector3(ins.Orig.position.x, ins.Orig.position.y, ins.Orig.position.z);
        var p = ins.Node.GlobalTransform.Origin;
        return new Vector3(p.X, p.Y, -p.Z);
    }

    static bool InstAlive(Inst ins) => ins != null && !ins.Deleted && ins.Node != null && GodotObject.IsInstanceValid(ins.Node);
    static bool RecLive(IOEntityRec r) => r.Inst == null || IOInTree(r.Inst);   // orphans (no prefab found) are kept as loaded

    // Link each record to the placed prefab with the same path at (nearly) the same position.
    void LinkIO()
    {
        var want = new HashSet<string>(_io.Select(r => r.fullPath ?? ""), StringComparer.OrdinalIgnoreCase);
        var byPath = new Dictionary<string, List<Inst>>(StringComparer.OrdinalIgnoreCase);
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            var p = InstPath(ins);
            if (p == null || !want.Contains(p)) continue;
            if (!byPath.TryGetValue(p, out var l)) byPath[p] = l = new List<Inst>();
            l.Add(ins);
        }
        int linked = 0;
        foreach (var r in _io)
        {
            r.Inst = null;
            if (!byPath.TryGetValue(r.fullPath ?? "", out var list)) continue;
            float best = 0.05f;
            var rp = new Vector3(r.ux, r.uy, r.uz);
            foreach (var ins in list)
            {
                float d = (InstUnityPos(ins) - rp).Length();
                if (d < best) { best = d; r.Inst = ins; }
            }
            if (r.Inst != null) linked++;
        }
        GD.Print($"[io] linked {linked}/{_io.Count} IO record(s) to placed prefabs");
    }

    // Keep record positions (and every connection that points at them) equal to their prefab's position.
    void SyncIOPositions()
    {
        foreach (var r in _io)
        {
            if (!IOInTree(r.Inst)) continue;
            var u = InstUnityPos(r.Inst);
            if (u.X == r.ux && u.Y == r.uy && u.Z == r.uz) continue;
            foreach (var o in _io)
                foreach (var c in o.inputs.Concat(o.outputs))
                    if (c != null && c.fullPath == r.fullPath && c.x == r.ux && c.y == r.uy && c.z == r.uz) { c.x = u.X; c.y = u.Y; c.z = u.Z; }
            r.ux = u.X; r.uy = u.Y; r.uz = u.Z;
            _ioDirty = true;
        }
    }

    int FindRecAt(string path, float x, float y, float z)
    {
        for (int i = 0; i < _io.Count; i++)
        {
            var r = _io[i];
            if (r.fullPath == path && Mathf.Abs(r.ux - x) < 0.01f && Mathf.Abs(r.uy - y) < 0.01f && Mathf.Abs(r.uz - z) < 0.01f) return i;
        }
        return -1;
    }

    static void EnsureSlotCount(IOEntityRec r, IODef d)
    {
        if (d == null) return;
        while (r.inputs.Count < d.Inputs.Count) r.inputs.Add(null);
        while (r.outputs.Count < d.Outputs.Count) r.outputs.Add(null);
    }

    // Record index for a placed prefab (creates the record on first use). -1 = prefab has no IOEntity.
    int EnsureRec(Inst ins)
    {
        if (!InstAlive(ins) || SavProxySet.Contains(ins)) return -1;   // server save entities are not map IO (SaveEdit.cs)
        for (int i = 0; i < _io.Count; i++) if (_io[i].Inst == ins) return i;
        var p = InstPath(ins);
        var d = GetIODef(p);
        if (d == null) return -1;
        var u = InstUnityPos(ins);
        int orphan = FindRecAt(p, u.X, u.Y, u.Z);
        if (orphan >= 0) { _io[orphan].Inst = ins; EnsureSlotCount(_io[orphan], d); return orphan; }
        var rec = new IOEntityRec { fullPath = p, ux = u.X, uy = u.Y, uz = u.Z, Inst = ins };
        EnsureSlotCount(rec, d);
        IOApplyDefaults(rec, d);
        _io.Add(rec);
        _ioDirty = true;
        return _io.Count - 1;
    }

}
