using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Terrain Painter ▸ Custom Topology names + colours.
//   • Picking a bit that is still "UnusedN" (or starting a stroke on one) opens a small window: name + colour. The name goes into
//     the custom layer's bit names (topology_layer_lookup — saved in the map, readable by other editors); with no custom layer yet
//     one named "Custom" is created.
//   • Colours: per bit name, saved in the map's Rust Build data (<customTopology>) and in the preferences; the preferences also
//     remember the name given to each bit, which pre-fills the window and names the bits of newly created custom layers.
//   • While painting Custom Topology the terrain overlay draws every named bit of the active layer in its colour (the selected bit
//     fully, the others fainter); Layer View ▸ Custom Topology uses the same colours.
public partial class Main
{
    readonly Dictionary<string, Color> _custopColors = new(System.StringComparer.OrdinalIgnoreCase);
    readonly string[] _custopPrefNames = new string[31];
    PanelContainer _custopDlg; LineEdit _custopDlgName; ColorPickerButton _custopDlgColor; Label _custopDlgInfo; int _custopDlgBit = -1;

    static bool CustopUnused(string n) => string.IsNullOrWhiteSpace(n) || System.Text.RegularExpressions.Regex.IsMatch(n.Trim(), @"^Unused\d+$");
    static Color CustopDefaultColor(int bit) => Color.FromHsv(bit / 31f * 0.9f, 0.95f, 1f);
    CustomTopoLayer CustopActive => _activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count ? _customTopo[_activeCustomTopo] : null;

    Color CustopBitColor(CustomTopoLayer L, int bit)
    {
        string n = L?.layers != null && bit >= 0 && bit < L.layers.Length ? L.layers[bit] : null;
        return !CustopUnused(n) && _custopColors.TryGetValue(n.Trim(), out var c) ? c : CustopDefaultColor(bit);
    }

    // ---- prefs (Settings.cs hooks) ----
    void CustopLoadPrefs(ConfigFile cf)
    {
        if (cf.GetValue("custopo", "bits", new Godot.Collections.Dictionary()).AsGodotDictionary() is { } bits)
            foreach (var kv in bits) if (int.TryParse(kv.Key.ToString(), out int b) && b >= 0 && b < 31) _custopPrefNames[b] = kv.Value.ToString();
        if (cf.GetValue("custopo", "colors", new Godot.Collections.Dictionary()).AsGodotDictionary() is { } cols)
            foreach (var kv in cols) { string n = kv.Key.ToString(); if (!_custopColors.ContainsKey(n)) _custopColors[n] = Color.FromHtml(kv.Value.ToString()); }
    }
    void CustopSavePrefs(ConfigFile cf)
    {
        var bits = new Godot.Collections.Dictionary();
        for (int b = 0; b < 31; b++) if (!string.IsNullOrWhiteSpace(_custopPrefNames[b])) bits[b.ToString()] = _custopPrefNames[b];
        var cols = new Godot.Collections.Dictionary();
        foreach (var kv in _custopColors) cols[kv.Key] = kv.Value.ToHtml(false);
        cf.SetValue("custopo", "bits", bits);
        cf.SetValue("custopo", "colors", cols);
    }

    // CreateCustomTopo hook: a new layer starts with the bit names remembered in the preferences.
    void CustopApplyPrefNames(CustomTopoLayer L)
    {
        if (L?.layers == null) return;
        for (int b = 0; b < 31 && b < L.layers.Length; b++) if (CustopUnused(L.layers[b]) && !string.IsNullOrWhiteSpace(_custopPrefNames[b])) L.layers[b] = _custopPrefNames[b];
    }

    // ---- map Rust Build data (MapExt.cs hooks) ----
    int CustopWriteXml(XElement root)
    {
        var e = new XElement("customTopology");
        foreach (var L in _customTopo)
            for (int b = 0; L.layers != null && b < L.layers.Length && b < 31; b++)
                if (!CustopUnused(L.layers[b]) && _custopColors.TryGetValue(L.layers[b].Trim(), out var c))
                    e.Add(new XElement("bit", new XAttribute("layer", L.name ?? ""), new XAttribute("index", b), new XAttribute("name", L.layers[b].Trim()), new XAttribute("color", c.ToHtml(false))));
        if (!e.HasElements) return 0;
        root.Add(e);
        return e.Elements().Count();
    }
    void CustopLoadXml(XElement root)
    {
        foreach (var b in root?.Element("customTopology")?.Elements("bit") ?? Enumerable.Empty<XElement>())
        {
            string n = ((string)b.Attribute("name") ?? "").Trim(), c = (string)b.Attribute("color");
            if (n.Length > 0 && !string.IsNullOrEmpty(c)) _custopColors[n] = Color.FromHtml(c);
        }
    }

    // ---- naming window ----
    // TerrainPanels.cs hooks: channel picked / layer type switched to Custom Topology.
    void CustopChannelPicked(int bit)
    {
        if (_paintLayerType != 4 || bit < 0 || bit > 30) return;
        var L = CustopActive;
        if (L == null || CustopUnused(L.layers?[bit])) CustopOpenDialog(bit);
    }
    // LMB hook: a stroke on an unnamed bit asks for the name first (erasing needs no name).
    bool CustopBlockStroke()
    {
        if (_paintLayerType != 4 || _paintTool == 1 || StrokeInvert) return false;
        var L = CustopActive; int bit = System.Math.Clamp(_paintLayer, 0, 30);
        if (L != null && !CustopUnused(L.layers?[bit])) return false;
        CustopOpenDialog(bit);
        return true;
    }

    void CustopOpenDialog(int bit)
    {
        if (_uiLayer == null) return;
        if (_custopDlg == null)
        {
            _custopDlg = new PanelContainer { Name = "CustomTopoName", Visible = false };
            var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
            _custopDlgInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
            vb.AddChild(_custopDlgInfo);
            var r1 = new HBoxContainer(); r1.AddChild(new Label { Text = "Name", CustomMinimumSize = new Vector2(70, 0) });
            _custopDlgName = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "e.g. Spawn area", MaxLength = 64 };
            _custopDlgName.TextSubmitted += _ => CustopDialogOk();
            r1.AddChild(_custopDlgName); vb.AddChild(r1);
            var r2 = new HBoxContainer(); r2.AddChild(new Label { Text = "Colour", CustomMinimumSize = new Vector2(70, 0) });
            _custopDlgColor = new ColorPickerButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 28), EditAlpha = false };
            r2.AddChild(_custopDlgColor); vb.AddChild(r2);
            var btns = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
            var cancel = new Button { Text = "Cancel" }; cancel.Pressed += () => _custopDlg.Visible = false;
            var ok = new Button { Text = "OK" }; ok.Pressed += CustopDialogOk;
            btns.AddChild(cancel); btns.AddChild(ok); vb.AddChild(btns);
            _custopDlg.AddChild(vb);
            _uiLayer.AddChild(_custopDlg);
            MakeFloating(_custopDlg, "Name Custom Topology", 320, 0);
            _custopDlg.Visible = false;
        }
        _custopDlgBit = bit;
        var L = CustopActive;
        string pref = _custopPrefNames[bit];
        _custopDlgInfo.Text = $"Bit {bit} of {(L != null ? $"custom layer '{L.name}'" : "a new custom layer 'Custom'")} is unused. Give it a name and a colour to paint it.";
        _custopDlgName.Text = string.IsNullOrWhiteSpace(pref) ? "" : pref;
        _custopDlgColor.Color = !string.IsNullOrWhiteSpace(pref) && _custopColors.TryGetValue(pref, out var pc) ? pc : CustopDefaultColor(bit);
        var vs = GetViewport().GetVisibleRect().Size;
        _custopDlg.Visible = true; _custopDlg.MoveToFront();
        _custopDlg.Position = ((vs - _custopDlg.GetCombinedMinimumSize()) * 0.5f).Round();
        _custopDlgName.CallDeferred(Control.MethodName.GrabFocus);
        _custopDlgName.CallDeferred(LineEdit.MethodName.SelectAll);
    }

    void CustopDialogOk()
    {
        string n = (_custopDlgName?.Text ?? "").Trim();
        if (n.Length == 0 || CustopUnused(n)) { if (_custopDlgInfo != null) _custopDlgInfo.Text = "Enter a name (not \"UnusedN\")."; return; }
        if (CustopName(_custopDlgBit, n, _custopDlgColor.Color) == null) _custopDlg.Visible = false;
    }

    // Names bit `bit` of the active custom layer (creating "Custom" when there is none), stores the colour, remembers both in the
    // preferences, refreshes the painter + overlay. Returns an error text or null.
    string CustopName(int bit, string name, Color col)
    {
        if (bit < 0 || bit > 30) return "bad bit";
        var L = CustopActive;
        if (L == null)
        {
            string ln = "Custom"; for (int i = 2; _customTopo.Any(c => string.Equals(c.name, ln, System.StringComparison.OrdinalIgnoreCase)); i++) ln = "Custom" + i;
            if (!CreateCustomTopo(ln)) return "could not create a custom layer";
            L = CustopActive;
        }
        for (int b = 0; b < L.layers.Length; b++)
            if (b != bit && string.Equals(L.layers[b]?.Trim(), name, System.StringComparison.OrdinalIgnoreCase)) { if (_custopDlgInfo != null) _custopDlgInfo.Text = $"'{name}' already names bit {b}."; return "duplicate"; }
        CustopRename(L, bit, name);
        _custopColors[name] = new Color(col.R, col.G, col.B, 1f);
        _custopPrefNames[bit] = name;
        _customTopoDirty = true;
        SavePrefs();
        _paintLayer = bit;
        SyncTerrainPanels();
        RefreshCustomTopoPanel();
        MarkLayerOverlayDirty(); _ovCtSig = null;
        if (_layerViewOn && _layerViewMode == 5) SetLayerView(5);
        GD.Print($"[custop] bit {bit} of '{L.name}' named '{name}' colour #{col.ToHtml(false)}");
        return null;
    }

    // ---- overlay (LayerOverlay.cs hooks) ----
    ImageTexture _ovCtTex; string _ovCtSig;
    // RGBA colour per texel of the active custom layer: the selected bit opaque, other named bits at 40 %, nothing else.
    void RefreshOverlayCustomTopo()
    {
        var L = CustopActive;
        if (L?.grid == null || L.res < 2 || _ovMat == null) return;
        int cr = L.res, sel = System.Math.Clamp(_paintLayer, 0, 30);
        var cols = new byte[31 * 4]; int named = 0;
        for (int b = 0; b < 31; b++)
        {
            bool isNamed = !CustopUnused(L.layers?[b]);
            if (!isNamed && b != sel) continue;
            named |= 1 << b;
            var c = CustopBitColor(L, b);
            cols[b * 4] = (byte)(c.R * 255f); cols[b * 4 + 1] = (byte)(c.G * 255f); cols[b * 4 + 2] = (byte)(c.B * 255f); cols[b * 4 + 3] = (byte)(b == sel ? 255 : 102);
        }
        var g = L.grid; var px = new byte[cr * cr * 4]; int selBit = 1 << sel;
        System.Threading.Tasks.Parallel.For(0, cr, r =>
        {
            for (int c = 0, o = r * cr; c < cr; c++)
            {
                int v = g[o + c] & named;
                if (v == 0) continue;
                int b = (v & selBit) != 0 ? sel : System.Numerics.BitOperations.TrailingZeroCount(v);
                System.Buffer.BlockCopy(cols, b * 4, px, (o + c) * 4, 4);
            }
        });
        var img = Image.CreateFromData(cr, cr, false, Image.Format.Rgba8, px);
        if (_ovCtTex != null && _ovCtTex.GetWidth() == cr) _ovCtTex.Update(img); else _ovCtTex = ImageTexture.CreateFromImage(img); img.Dispose();
        _ovMat.SetShaderParameter("ctopo_tex", _ovCtTex);
    }
    // names / colours / selected bit: a change re-bakes the overlay
    string CustopOverlaySig()
    {
        var L = CustopActive;
        if (L == null) return "";
        var sb = new System.Text.StringBuilder().Append(_activeCustomTopo).Append(':').Append(_paintLayer);
        for (int b = 0; b < 31; b++) if (!CustopUnused(L.layers?[b])) sb.Append('|').Append(L.layers[b]).Append(CustopBitColor(L, b).ToHtml(false));
        return sb.ToString();
    }
}
