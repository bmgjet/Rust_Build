using Godot;
using System;
using System.Linq;
using Vector2 = Godot.Vector2;

namespace RustBuild;

public partial class Main
{
    PanelContainer _mapCropWin;
    SpinBox _cropCenterX, _cropCenterZ, _cropSize;
    OptionButton _cropHRes, _cropARes;
    Label _cropInfo, _cropStatus;
    int _cropForSize;

    void OpenMapCropWindow()
    {
        if (_mapCropWin == null) BuildMapCropWindow();
        _mapCropWin.Visible = true;
        _mapCropWin.MoveToFront();
        RefreshMapCropWindow();
    }

    void BuildMapCropWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _mapCropWin = new PanelContainer { Name = "MapCropWindow", Position = new Vector2(610, 80), CustomMinimumSize = new Vector2(470, 0), Visible = false };
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 7);
        _mapCropWin.AddChild(vb);
        // another map was opened, or this one resized, while the window is open
        var watch = new Godot.Timer { WaitTime = 0.5, Autostart = true };
        watch.Timeout += () => { if (_mapCropWin.Visible && _world != null && _heightRaw != null && _cropForSize != _heightSize) RefreshMapCropWindow(); };
        _mapCropWin.AddChild(watch);

        _cropInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(450, 0), Modulate = new Color(0.88f, 0.94f, 1f) };
        vb.AddChild(_cropInfo);

        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 8);
        grid.AddThemeConstantOverride("v_separation", 5);
        Label GL(string t) => new Label { Text = t, CustomMinimumSize = new Vector2(145, 0) };
        grid.AddChild(GL("Crop centre X"));
        _cropCenterX = new SpinBox { MinValue = -6000, MaxValue = 6000, Step = 1, Suffix = " m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Game-space X of the centre of the new map (0 is the current map's centre)" };
        grid.AddChild(_cropCenterX);
        grid.AddChild(GL("Crop centre Z"));
        _cropCenterZ = new SpinBox { MinValue = -6000, MaxValue = 6000, Step = 1, Suffix = " m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Game-space Z of the centre of the new map (0 is the current map's centre)" };
        grid.AddChild(_cropCenterZ);
        grid.AddChild(GL("New map size"));
        _cropSize = new SpinBox { MinValue = 1000, MaxValue = 6000, Step = 1, Value = 4096, Suffix = " m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "The cropped map's width and depth" };
        grid.AddChild(_cropSize);
        grid.AddChild(GL("Height res"));
        _cropHRes = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var r in ResizeHRes) _cropHRes.AddItem(r.ToString());
        grid.AddChild(_cropHRes);
        grid.AddChild(GL("Alpha res"));
        _cropARes = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var r in ResizeARes) _cropARes.AddItem(r.ToString());
        grid.AddChild(_cropARes);
        vb.AddChild(grid);

        var quick = new HBoxContainer();
        quick.AddThemeConstantOverride("separation", 5);
        var view = new Button { Text = "Use view centre", FocusMode = Control.FocusModeEnum.None, TooltipText = "Put the crop rectangle under the camera" };
        view.Pressed += () =>
        {
            var p = _cam != null ? _cam.GlobalPosition : Vector3.Zero;
            _cropCenterX.Value = Mathf.Round(p.X);
            _cropCenterZ.Value = Mathf.Round(-p.Z);
            RefreshMapCropWindow();
        };
        quick.AddChild(view);
        var mid = new Button { Text = "Map centre", FocusMode = Control.FocusModeEnum.None, TooltipText = "Crop around the current map's centre" };
        mid.Pressed += () => { _cropCenterX.Value = 0; _cropCenterZ.Value = 0; RefreshMapCropWindow(); };
        quick.AddChild(mid);
        var half = new Button { Text = "Half size", FocusMode = Control.FocusModeEnum.None, TooltipText = "Use half the current map size (8K → 4K)" };
        half.Pressed += () => { if (_world != null) { _cropSize.Value = Mathf.Clamp(_heightSize / 2, 1000, 6000); SetCropResForSize((int)_cropSize.Value); } RefreshMapCropWindow(); };
        quick.AddChild(half);
        vb.AddChild(quick);

        _cropStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(450, 0), Modulate = new Color(1f, 0.78f, 0.35f), Text = "Ready." };
        vb.AddChild(_cropStatus);

        var cropBtn = new Button { Text = "CROP MAP", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Crop the terrain, water, textures, topology, prefabs, paths, entities and AI zones to this rectangle and re-centre them" };
        cropBtn.Pressed += CropMapFromPanel;
        vb.AddChild(cropBtn);

        var help = new Label
        {
            Text = "Keeps everything inside the crop rectangle and moves the new centre to 0, 0. Outside prefabs, paths, NPC / vehicle / IO records and AI zones are removed. One undo step; save with F5 afterwards.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(450, 0),
            Modulate = new Color(1f, 1f, 1f, 0.72f),
        };
        help.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(help);

        _uiLayer.AddChild(_mapCropWin);
        MakeFloating(_mapCropWin, "Crop Map", 470, 0);
    }

    void RefreshMapCropWindow()
    {
        if (_cropInfo == null) return;
        if (_world == null || _heightRaw == null)
        {
            _cropInfo.Text = "No map is open. Open a Rust map first.";
            _cropStatus.Text = "Ready.";
            return;
        }
        if (_cropForSize != _heightSize)
        {
            _cropForSize = _heightSize;
            _cropSize.Value = Mathf.Clamp(_heightSize / 2, 1000, 6000);
            SetCropResForSize((int)_cropSize.Value);
        }
        _cropSize.MaxValue = 6000;
        float half = _heightSize * 0.5f;
        float cx = (float)_cropCenterX.Value, cz = (float)_cropCenterZ.Value, n = (float)_cropSize.Value * 0.5f;
        bool fits = Mathf.Abs(cx) + n <= half + 0.01f && Mathf.Abs(cz) + n <= half + 0.01f;
        _cropInfo.Text = $"Current map: {_heightSize} m ({_heightSize / 2} m from the centre). Crop X {cx - n:0} … {cx + n:0}, Z {cz - n:0} … {cz + n:0}.";
        if (!fits && _cropStatus.Text == "Ready.") _cropStatus.Text = "The crop rectangle must stay inside the current map.";
    }

    void SetCropResForSize(int size)
    {
        int ix = size <= 1024 ? 0 : size <= 2048 ? 1 : size <= 4096 ? 2 : 3;
        if (_cropHRes != null) _cropHRes.Selected = ix;
        if (_cropARes != null) _cropARes.Selected = ix;
    }

    void CropMapFromPanel()
    {
        if (_world == null || _heightRaw == null) { _cropStatus.Text = "No map is open."; return; }
        int size = (int)_cropSize.Value;
        float cx = (float)_cropCenterX.Value, cz = (float)_cropCenterZ.Value;
        float half = _heightSize * 0.5f, n = size * 0.5f;
        if (size >= _heightSize) { _cropStatus.Text = "The new size must be smaller than the current map."; return; }
        if (Mathf.Abs(cx) + n > half + 0.01f || Mathf.Abs(cz) + n > half + 0.01f) { _cropStatus.Text = "The crop rectangle is outside the current map."; return; }
        int hi = System.Math.Clamp(_cropHRes.Selected, 0, ResizeHRes.Length - 1);
        int ai = System.Math.Clamp(_cropARes.Selected, 0, ResizeARes.Length - 1);
        int hRes = ResizeHRes[hi], aRes = ResizeARes[ai];
        _cropStatus.Text = "Cropping…";
        SlowOp("Cropping map", () =>
        {
            ResizeMap(size, 2, 0, hRes, aRes, true, cx, cz);
            _cropStatus.Text = $"Cropped to {size} m with its centre at 0, 0. Press F5 to save. Ctrl+Z undoes the whole crop.";
            RefreshMapCropWindow();
        }, $"Crop map to {size} m");
    }
}
