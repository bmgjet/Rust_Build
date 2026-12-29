using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Terrain Tool and Terrain Painter panels (top-bar buttons, T / G keys).
//   • Brush size is in texels of the map being edited (heightmap for the Terrain Tool; splat / biome / alpha /
//     topology map for the Painter), so a size means the same number of map cells on any map size.
//   • Opacity 0–100 %, rotation 0–360°, 16 brush stamps.
//   • Brushes apply every frame while the mouse button is held (not only when the mouse moves).
//   • Hold Alt (or Shift) to invert: lower the terrain, or erase alpha / topology.
//   • Painter tools: Paint Brush (all layers), Erase (alpha, topology), Blend (splat, biome: smooths the layer
//     weights toward their neighbourhood), Replace (splat, biome: swap one channel for another).
//     Cap Opacity stops Paint at the opacity value instead of building up to 100 %.
//   • Alpha is binary in the game (terrain shown or cut away): Paint cuts the terrain away, Erase restores it.
public partial class Main
{
    static readonly string[] PaintToolNames = { "Paint Brush", "Erase", "Blend", "Replace", "Cond. Paint", "Cond. Erase", "Cliff", "Above Terrain", "Flatten" };   // the last two: water map
    static readonly string[] SculptOpHelp =
    {
        "Raise the terrain height using the brush shape as a stencil.\nHold ALT to invert the brush and lower the terrain.",
        "Flatten toward the height where the stroke started, or to the fixed height below.\nAlt+click samples the height under the cursor.",
        "Smooth the terrain, averaging nearby heights.",
        "Sharpen the terrain, exaggerating ridges and hollows.",
        "Cut the terrain into flat terraces (step size in Advanced Options).",
        "Erode the terrain, wearing down peaks into their surroundings.",
        "Pinch the terrain toward the brush centre, steepening ridges.",
        "Twist the terrain around the brush centre.",
        "Smudge the terrain in the direction the brush moves.",
        "Flatten bumps while keeping the overall slope.",
        "Copy terrain from a source point.\nHold ALT and click to set the source.",
        "Click two points to lay a flat bridge between them.",
        "Hydraulic erosion: water droplets carve channels downhill.",
        "Ridge erosion: deepen valleys more than peaks rise.",
        "Terrace erosion: stepped levels with bevelled risers.",
        "Stamp a landform shape or a PNG heightmap (options below). One stamp per click.",
    };

    int _paintTool;            // index into PaintToolNames
    bool _capOpacity, _clearOtherTopo;
    int _sculptSizeTex = 20, _paintSizeTex = 20;   // brush diameter in map texels
    float _strokeK = 1f, _strokeDt = 1f / 60f;    // per-frame stroke rate (see TickTerrainStrokes)
    const float SculptRaiseRate = 25f;             // m/s at the brush centre at 100 % opacity

    PanelContainer _ttPanel, _tpPanel;
    OptionButton _ttOp, _tpLayer, _tpTool, _tpChannel;
    Label _ttHelp, _tpHelp;
    HSlider _ttSize, _ttOpacity, _ttRot, _tpSize, _tpOpacity, _tpRot;
    SpinBox _ttSizeBox, _ttOpacityBox, _ttRotBox, _tpSizeBox, _tpOpacityBox, _tpRotBox;
    CheckBox _tpCap, _tpClearOtherTopo, _ttAuto;
    readonly List<Button> _brushBtnsExtra = new();
    bool _panelSync;

    bool StrokeInvert => Input.IsKeyPressed(Key.Alt) || Input.IsKeyPressed(Key.Shift);

    float HeightTexel => _heightRes > 1 ? _heightSize / (float)(_heightRes - 1) : 1f;
    float PaintTexel(int type) => type switch
    {
        1 => _biomeRes > 0 ? _heightSize / (float)_biomeRes : 1f,
        2 => _alphaRes > 0 ? _heightSize / (float)_alphaRes : 1f,
        WaterLayer => WaterTexel(),   // WaterMapEditor.cs
        3 or 4 => _topoRes > 0 ? _heightSize / (float)_topoRes : 1f,
        _ => _splatRes > 0 ? _splatSize / (float)_splatRes : 1f,
    };
    void ApplySculptSize() => _sculptRadius = Mathf.Max(HeightTexel * 0.5f, _sculptSizeTex * HeightTexel * 0.5f);
    void ApplyPaintSize() => _paintRadius = Mathf.Max(PaintTexel(_paintLayerType) * 0.5f, _paintSizeTex * PaintTexel(_paintLayerType) * 0.5f);

    // ---- shared widgets ----
    (HSlider, SpinBox) SliderRow(VBoxContainer box, string label, double min, double max, double step, double val, System.Action<double> set)
    {
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(64, 0) });
        var s = new HSlider { MinValue = min, MaxValue = max, Step = step, Value = val, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0) };
        var b = new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = val, CustomMinimumSize = new Vector2(76, 0) };
        s.ValueChanged += v => { if (_panelSync) return; _panelSync = true; b.Value = v; _panelSync = false; set(v); };
        b.ValueChanged += v => { if (_panelSync) return; _panelSync = true; s.Value = v; _panelSync = false; set(v); };
        row.AddChild(s); row.AddChild(b);
        box.AddChild(row);
        return (s, b);
    }

    static Label Header(string t)
    {
        var l = new Label { Text = t };
        l.AddThemeColorOverride("font_color", new Color(0.75f, 0.85f, 1f));
        return l;
    }

    void BrushGrid(VBoxContainer box)
    {
        box.AddChild(Header("BRUSH TYPE"));
        var grid = new GridContainer { Columns = 4 };
        for (int i = 0; i < BrushShapeNames.Length; i++)
        {
            int k = i;
            var b = new Button { CustomMinimumSize = new Vector2(52, 52), TooltipText = BrushShapeNames[i], Icon = MakeBrushThumb(i), ExpandIcon = true, FocusMode = Control.FocusModeEnum.None };
            b.Pressed += () => SetBrushShape(k);
            grid.AddChild(b); _brushBtnsExtra.Add(b);
        }
        box.AddChild(grid);
        UpdateBrushHighlight();
    }

    PanelContainer NewToolWindow(string name)
    {
        var vs = GetViewport().GetVisibleRect().Size;
        return new PanelContainer { Name = name, Position = new Vector2(Mathf.Max(300f, vs.X - 760f), 64), Size = new Vector2(340, 520) };
    }

    // ---- Terrain Tool ----
    void BuildTerrainToolPanel()
    {
        _ttPanel = NewToolWindow("TerrainToolPanel");
        var box = new VBoxContainer();
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = "Modification Type", CustomMinimumSize = new Vector2(130, 0) });
        _ttOp = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var n in SculptOpNames) _ttOp.AddItem(n);
        _ttOp.ItemSelected += i => { _sculptOp = (int)i; if (_sculptOp == 11) { _bridgeASet = false; _bridgeDown = false; } SyncTerrainPanels(); };
        row.AddChild(_ttOp);
        box.AddChild(row);
        _ttHelp = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        _ttHelp.AddThemeColorOverride("font_color", new Color(0.8f, 0.82f, 0.86f));
        box.AddChild(_ttHelp);
        box.AddChild(Header("BRUSH OPTIONS"));
        (_ttSize, _ttSizeBox) = SliderRow(box, "Size", 1, MaxBrushTex, 1, _sculptSizeTex, v => { _sculptSizeTex = (int)v; ApplySculptSize(); });
        _ttSize.ExpEdit = true;   // 1…5000: logarithmic so small sizes stay easy to pick
        (_ttOpacity, _ttOpacityBox) = SliderRow(box, "Opacity", 1, 100, 1, Mathf.Clamp(_sculptStrength, 1, 100), v => _sculptStrength = (float)v);
        (_ttRot, _ttRotBox) = SliderRow(box, "Rotation", 0, 360, 1, _brushRotation, v => _brushRotation = (float)v);
        BrushGrid(box);
        _ttAuto = new CheckBox { Text = "Auto-Adjust Prefab Height", ButtonPressed = _autoAdjustPrefab };
        _ttAuto.Toggled += on => _autoAdjustPrefab = on;
        box.AddChild(_ttAuto);
        BuildTerrainTools3Section(box);   // flatten height + stamp options (TerrainToolExtras.cs)
        var adv = new Button { Text = "Advanced Options" };
        adv.Pressed += () => { if (_toolPanel != null) _toolPanel.Visible = !_toolPanel.Visible; };
        box.AddChild(adv);
        _ttPanel.AddChild(box);
        _uiLayer.AddChild(_ttPanel);
        MakeFloating(_ttPanel, "Terrain Tool", 340, 520);
        _ttPanel.VisibilityChanged += () => { if (!_ttPanel.Visible && _sculptMode) { _sculptMode = false; _sculpting = false; } };
        _ttPanel.Visible = false;
    }

    // ---- Terrain Painter ----
    void BuildTerrainPainterPanel()
    {
        _tpPanel = NewToolWindow("TerrainPainterPanel");
        var box = new VBoxContainer();
        OptionButton Row(string label)
        {
            var r = new HBoxContainer();
            r.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(90, 0) });
            var o = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            r.AddChild(o); box.AddChild(r);
            return o;
        }
        _tpLayer = Row("Layer");
        foreach (var n in PaintLayerTypeNames) _tpLayer.AddItem(n);
        _tpLayer.ItemSelected += i => { _paintLayerType = (int)i; _paintLayer = 0; if (!PaintToolAllowed(_paintTool, _paintLayerType)) _paintTool = 0; ApplyPaintSize(); SyncTerrainPanels(); };
        _tpTool = Row("Paint Tool");
        _tpTool.ItemSelected += i => { _paintTool = _tpTool.GetItemId((int)i); _paintReplace = _paintTool == 3; SyncTerrainPanels(); };
        _tpChannel = Row("Channel");
        _tpChannel.ItemSelected += i => { if (_paintTool == 3) _replaceSource = _paintLayer; _paintLayer = (int)i; SyncTerrainPanels(); };
        _tpChannel.ItemSelected += i => CustopChannelPicked((int)i);   // CustomTopoNames.cs: unused custom topology bit → name + colour
        _tpLayer.ItemSelected += i => { if (i == 4) CustopChannelPicked(_paintLayer); };
        _tpHelp = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        _tpHelp.AddThemeColorOverride("font_color", new Color(0.8f, 0.82f, 0.86f));
        box.AddChild(_tpHelp);
        _tpCap = new CheckBox { Text = "Cap Opacity", ButtonPressed = _capOpacity, TooltipText = "Paint stops at the opacity value instead of building up to 100 %" };
        _tpCap.Toggled += on => _capOpacity = on;
        box.AddChild(_tpCap);
        box.AddChild(CliffBrushOptions());   // CliffBrush.cs
        box.AddChild(WaterMapOptions());   // WaterMapEditor.cs
        box.AddChild(Header("BRUSH OPTIONS"));
        (_tpSize, _tpSizeBox) = SliderRow(box, "Size", 1, MaxBrushTex, 1, _paintSizeTex, v => { _paintSizeTex = (int)v; ApplyPaintSize(); });
        _tpSize.ExpEdit = true;
        (_tpOpacity, _tpOpacityBox) = SliderRow(box, "Opacity", 1, 100, 1, Mathf.Round(_paintOpacity * 100f), v => _paintOpacity = (float)v / 100f);
        (_tpRot, _tpRotBox) = SliderRow(box, "Rotation", 0, 360, 1, _brushRotation, v => _brushRotation = (float)v);
        _tpClearOtherTopo = new CheckBox { Text = "Clear other topologies", ButtonPressed = _clearOtherTopo, TooltipText = "Painting a topology removes every other topology from the painted area" };
        _tpClearOtherTopo.Toggled += on => _clearOtherTopo = on;
        box.AddChild(_tpClearOtherTopo);
        BrushGrid(box);
        BuildPaintTools2Section(box);   // conditions + whole-layer ops (PainterExtras.cs)
        _tpPanel.AddChild(box);
        _uiLayer.AddChild(_tpPanel);
        MakeFloating(_tpPanel, "Terrain Painter", 340, 520);
        _tpPanel.VisibilityChanged += () => { if (!_tpPanel.Visible && _paintMode) { _paintMode = false; _painting = false; } };
        _tpPanel.Visible = false;
    }

    // Erase: alpha + topology; Blend / Replace: splat + biome; Paint: everything.
    static bool PaintToolAllowed(int tool, int layerType) => layerType == WaterLayer ? tool is 0 or 1 or WaterToolAbove or WaterToolFlatten : tool switch
    {
        WaterToolAbove or WaterToolFlatten => false,
        1 or 5 => layerType == 2 || layerType == 3 || layerType == 4,
        2 or 3 => layerType == 0 || layerType == 1,
        CliffToolId => layerType == 0,   // CliffBrush.cs
        _ => true,
    };

    void SyncTerrainPanels()
    {
        if (_ttPanel != null)
        {
            _ttOp.Selected = Mathf.Clamp(_sculptOp, 0, SculptOpNames.Length - 1);
            _ttHelp.Text = SculptOpHelp[Mathf.Clamp(_sculptOp, 0, SculptOpHelp.Length - 1)];
            SyncTerrainTools3();
        }
        if (_tpPanel != null)
        {
            _tpLayer.Selected = _paintLayerType;
            _tpTool.Clear();
            for (int t = 0; t < PaintToolNames.Length; t++) if (PaintToolAllowed(t, _paintLayerType)) _tpTool.AddItem(t == 0 && _paintLayerType == WaterLayer ? "Paint at Height" : PaintToolNames[t], t);
            if (!PaintToolAllowed(_paintTool, _paintLayerType)) _paintTool = 0;
            _tpTool.Selected = _tpTool.GetItemIndex(_paintTool);
            _paintReplace = _paintTool == 3;
            var names = PaintChannelNames(_paintLayerType);
            _tpChannel.Clear();
            foreach (var n in names) _tpChannel.AddItem(n);
            _paintLayer = Mathf.Clamp(_paintLayer, 0, names.Length - 1);
            _tpChannel.Selected = _paintLayer;
            _tpChannel.GetParent<Control>().Visible = _paintLayerType != 2 && _paintTool != CliffToolId;
            if (_cliffBox != null) _cliffBox.Visible = _paintTool == CliffToolId;
            _tpCap.Visible = (_paintTool == 0 || _paintTool == 4) && (_paintLayerType == 0 || _paintLayerType == 1);
            _tpClearOtherTopo.Visible = _paintLayerType is 3 or 4;
            string ch = names[_paintLayer];
            _tpHelp.Text = (_paintTool, _paintLayerType) switch
            {
                (CliffToolId, _) => "Paint where you want cliffs. The brush paints rock and Cliff topology the way the generator does (rock by slope, Cliff where it is steep or rocky, Cliffside round it); when you let go, the ticked cliff steps place their cliff prefabs on the painted area only, as on a new map. Cliffs need steep ground: steepen it with the Terrain Tool first. Coastal and Jutting cliffs only go near the sea, as in the generator.",
                (4, _) or (5, _) => PainterExtrasHelp(ch),
                (3, _) => $"Replace '{PaintChannelNames(_paintLayerType)[Mathf.Clamp(_replaceSource, 0, names.Length - 1)]}' with '{ch}' (pick the source channel first, then the target).",
                (2, _) => "Blend the layer weights with their surroundings to soften edges.",
                (1, 2) => "Restore terrain that was cut away.",
                (1, _) => $"Remove the '{ch}' topology.",
                (_, 2) => "Cut the terrain away (holes for caves and tunnels).\nHold ALT to restore it.",
                (_, 3) or (_, 4) => $"Paint the '{ch}' topology.\nHold ALT to erase it.",
                _ => $"Paint '{ch}' onto the {PaintLayerTypeNames[_paintLayerType].ToLowerInvariant()} layer.",
            };
            SyncPaintTools2();
            WaterMapSync(_tpHelp);   // WaterMapEditor.cs
        }
    }

    // Keeps the panels in step with the modes (T / G keys, top-bar buttons) every frame.
    void UpdateTerrainPanels()
    {
        if (_uiLayer == null) return;
        if (_ttPanel == null) BuildTerrainToolPanel();
        if (_tpPanel == null) BuildTerrainPainterPanel();
        if (_ttPanel.Visible != _sculptMode) { _ttPanel.Visible = _sculptMode; if (_sculptMode) { ApplySculptSize(); SyncTerrainPanels(); } }
        if (_tpPanel.Visible != _paintMode) { _tpPanel.Visible = _paintMode; if (_paintMode) { ApplyPaintSize(); SyncTerrainPanels(); } }
    }

    // Continuous strokes: re-apply the brush every frame while the button is held.
    void TickTerrainStrokes(float dt)
    {
        _strokeDt = dt;
        _strokeK = Mathf.Clamp(dt * 12f, 0.01f, 1f);
        if (_captured) return;
        var mouse = GetViewport().GetMousePosition();
        if (_sculpting && _sculptMode && _sculptOp != 11 && _sculptOp != 15) SculptAtScreen(mouse);   // Bridge / MeshStamp apply once per click
        if (_painting && _paintMode) PaintAtScreen(mouse);
        FlushLivePaint(!_painting);
    }


    void _paintBrushReset() { _brushShape = 0; _brushRotation = 0f; }

    // Blend: pull each texel's channel weights toward the 3×3 neighbourhood average (splat or biome).
    void PaintBlendAt(float wx, float wz)
    {
        bool biome = _paintLayerType == 1;
        byte[] data = biome ? _biomeMap?.data : _splat;
        if (data == null) return;
        int res = biome ? _biomeRes : _splatRes, chans = biome ? _biomeChannels : 8, plane = res * res;
        float size = biome ? _heightSize : _splatSize, mps = size / res;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + size * 0.5f) / mps), cr = (int)System.Math.Floor((wz + size * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        // every cell reads the weights from before the dab
        int r0 = System.Math.Max(1, cr - r), r1 = System.Math.Min(res - 2, cr + r), c0 = System.Math.Max(1, cc - r), c1 = System.Math.Min(res - 2, cc + r), w = c1 - c0 + 1;
        if (r0 > r1 || c0 > c1) return;
        if (_paintTouched != null) { if (biome) StkCapturePlane(data, res, chans, r0, r1, c0, c1); else StkCaptureSplat(r0, r1, c0, c1); }   // TerrainFast.cs: stroke undo snapshot
        var fall = new float[(r1 - r0 + 1) * w]; var next = new byte[fall.Length * chans];
        System.Threading.Tasks.Parallel.For(r0, r1 + 1, row =>
        {
            int f = (row - r0) * w;
            for (int col = c0; col <= c1; col++) fall[f + col - c0] = BrushFalloff(col - cc, row - cr, rTex) * _paintOpacity * _strokeK;
            for (int j = 0; j < chans; j++)
                for (int col = c0; col <= c1; col++)
                {
                    int idx = j * plane + row * res + col; float k = fall[f + col - c0], cur = data[idx];
                    if (k <= 1e-4f) { next[j * fall.Length + f + col - c0] = data[idx]; continue; }
                    int sum = 0;
                    for (int a = -res; a <= res; a += res) sum += data[idx + a - 1] + data[idx + a] + data[idx + a + 1];
                    next[j * fall.Length + f + col - c0] = (byte)System.Math.Clamp(Mathf.Round(cur + (sum / 9f - cur) * k), 0f, 255f);
                }
        });
        for (int j = 0; j < chans; j++) for (int row = r0; row <= r1; row++) System.Buffer.BlockCopy(next, j * fall.Length + (row - r0) * w, data, j * plane + row * res + c0, w);
    }
}
